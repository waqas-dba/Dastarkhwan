using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Delivery.Domain;
using CoreKit.Delivery.Persistence;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Payments.Persistence;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Dastarkhwan.Web.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Phase 2 journey evidence (2026-12-13) over the real HTTP pipeline, each
/// fact on its own host so the shared fixture's empty-order assertions stay
/// true. Seeding follows the EmployeeHttpTests precedent: the owner journey
/// runs over HTTP (register → verify → onboarding → store → profile →
/// activate, employee create → activate → login); rows no HTTP route can
/// create in this harness without a platform plan ceremony (active
/// subscription entitlements, the published-menu snapshot, branch hours,
/// delivery settings, pre-existing orders) are seeded directly, exactly as
/// the fixture seeds tenant A's branch. What is under test — anonymous
/// guest delivery placement and branch-scoped staff refusal — runs through
/// the real anonymous/staff HTTP routes with no test doubles.
/// </summary>
public sealed class JourneyHttpTests
{
    [Fact]
    public async Task Anonymous_guest_delivery_placement_succeeds_and_creates_job_and_cod()
    {
        await using var host = await WebHttpHost.StartAsync();
        var ownerToken = await RegisterOwnerAsync(host, "journey-owner@example.com", "03009990011");
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken, "Journey Foods", "journey-foods");
        await ProfileAndActivateAsync(host, ownerToken, "Journey Foods");
        var branchId = await SeedBranchAsync(host, tenantId, storeId, "Main", "main", isMain: true);
        await SeedEntitlementsAsync(host, tenantId);
        var menuItemId = await SeedPublishedMenuAsync(host, tenantId, storeId, branchId);
        await SeedDeliverySettingsAsync(host, tenantId, branchId);

        // Anonymous guest, no token: 2 x 500 item + 150 delivery fee, COD.
        var (status, body) = await SendAsync(host, HttpMethod.Post,
            "/s/journey-foods/branches/main/orders", null, new
            {
                lines = new[]
                {
                    new { menuItemId, variantId = (Guid?)null, modifierIds = Array.Empty<Guid>(), quantity = 2, notes = (string?)null }
                },
                customerName = "Guest Customer",
                customerPhone = "03001234567",
                orderType = 2, // Delivery
                deliveryAddress = "House 1, Main Street",
                // E-04: delivery needs an active area + a pin inside it
                // (the seeded 5 km radius around the branch marker).
                deliveryLatitude = 31.52m,
                deliveryLongitude = 74.36m,
                paymentIntent = 1, // CashOnDelivery
                expectedTotal = 1150m, // required on the public plane (price-changed guard)
                idempotencyKey = "journey-guest-delivery-1",
            });
        Assert.True(status == HttpStatusCode.OK, $"guest delivery placement: {(int)status} {body}");
        string orderNumber;
        string accessToken;
        using (var doc = JsonDocument.Parse(body))
        {
            orderNumber = doc.RootElement.GetProperty("orderNumber").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(orderNumber));
            Assert.Equal(0, doc.RootElement.GetProperty("status").GetInt32()); // PendingConfirmation
            // S-01 (L4-01): placement issues the per-order access token
            // (256-bit, 43 base64url chars) exactly once, in this body.
            accessToken = doc.RootElement.GetProperty("accessToken").GetString()!;
            Assert.Equal(43, accessToken.Length);
        }

        // S-01: order number + phone alone (the old guessable
        // credential) now finds NOTHING — the generic not-found.
        (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/s/journey-foods/orders/{orderNumber}/status", null, new { phone = "03001234567" });
        Assert.True(status == HttpStatusCode.NotFound,
            $"phone-only status must refuse: {(int)status} {body}");
        Assert.Contains("orders.not_found", body);

        // The guest can read the order back with phone + access token
        // in the POST body (never in the URL).
        (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/s/journey-foods/orders/{orderNumber}/status", null,
            new { phone = "03001234567", accessToken });
        Assert.True(status == HttpStatusCode.OK, $"public status: {(int)status} {body}");
        Assert.Contains(orderNumber, body);

        // Staff plane: the owner sees exactly this order, priced by the
        // published snapshot plus the delivery fee, unpaid (COD).
        (status, body) = await SendAsync(host, HttpMethod.Get, "/orders/", ownerToken);
        Assert.True(status == HttpStatusCode.OK, $"owner orders: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("totalCount").GetInt32());
            var item = doc.RootElement.GetProperty("items")[0];
            Assert.Equal(orderNumber, item.GetProperty("orderNumber").GetString());
            Assert.Equal(1150m, item.GetProperty("total").GetDecimal());
            Assert.Equal(2, item.GetProperty("orderType").GetInt32()); // Delivery
            Assert.Equal(0, item.GetProperty("paymentStatus").GetInt32()); // Unpaid
        }

        // The Delivery job and the COD collection row were created with the
        // order (D-148/D-149 bridges), not left for a later repair pass.
        using var scope = host.Services.CreateScope();
        var orders = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        var order = await orders.Orders.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.OrderNumber == orderNumber);
        var delivery = scope.ServiceProvider.GetRequiredService<DeliveryDbContext>();
        Assert.True(await delivery.Jobs.IgnoreQueryFilters()
            .AnyAsync(x => x.OrderId == order.Id && x.BranchId == branchId));
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        Assert.True(await payments.CodPayments.IgnoreQueryFilters()
            .AnyAsync(x => x.OrderId == order.Id));
    }

    [Fact]
    public async Task Branch_cashier_is_refused_other_branch_orders_over_http()
    {
        await using var host = await WebHttpHost.StartAsync();
        var ownerToken = await RegisterOwnerAsync(host, "journey-branch-owner@example.com", "03009990012");
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken, "Branch Foods", "branch-foods");
        var branchA = await SeedBranchAsync(host, tenantId, storeId, "Main", "main", isMain: true);
        var branchB = await SeedBranchAsync(host, tenantId, storeId, "Second", "second", isMain: false);
        await SeedEntitlementsAsync(host, tenantId);

        // Owner creates a Cashier for branch A only; activation + login
        // over the real routes (D-154).
        var roles = await GetJsonAsync(host, $"/access/branches/{branchA}/roles", ownerToken);
        var cashierRole = RoleId(roles, "Cashier");
        var (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", ownerToken, new
            {
                displayName = "Branch Cashier", email = "branch-cashier@example.com",
                mobile = "03001110021", branchId = branchA, roleId = cashierRole
            });
        Assert.True(status == HttpStatusCode.Created, $"create cashier: {(int)status} {body}");
        string activationToken;
        using (var doc = JsonDocument.Parse(body))
            activationToken = doc.RootElement.GetProperty("activationToken").GetString()!;
        (status, _) = await SendAsync(host, HttpMethod.Post, "/identity/auth/activate-employee", null,
            new { token = activationToken, newPassword = "CashierPass123!" });
        Assert.Equal(HttpStatusCode.NoContent, status);
        var cashierToken = await LoginAsync(host, "branch-cashier@example.com", "CashierPass123!");

        var orderA = await SeedOrderAsync(host, tenantId, storeId, branchA, "DK-main-journey-0001");
        var orderB = await SeedOrderAsync(host, tenantId, storeId, branchB, "DK-second-journey-0001");

        // Own branch: list shows it, detail opens.
        (status, body) = await SendAsync(host, HttpMethod.Get, "/orders/", cashierToken);
        Assert.True(status == HttpStatusCode.OK, $"cashier list: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("totalCount").GetInt32());
            Assert.Equal(orderA, doc.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid());
        }
        (status, _) = await SendAsync(host, HttpMethod.Get, $"/orders/{orderA}", cashierToken);
        Assert.Equal(HttpStatusCode.OK, status);

        // Other branch: the detail read is refused (403 orders.forbidden),
        // and a branch-filtered list narrows to nothing — the order is
        // neither readable nor countable by branch-A staff.
        (status, body) = await SendAsync(host, HttpMethod.Get, $"/orders/{orderB}", cashierToken);
        Assert.True(status == HttpStatusCode.Forbidden,
            $"cross-branch detail: {(int)status} {body}");
        Assert.Contains("orders.forbidden", body);
        (status, body) = await SendAsync(host, HttpMethod.Get,
            $"/orders/?branchId={branchB}", cashierToken);
        Assert.True(status == HttpStatusCode.OK, $"cross-branch list: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        // Counts (review R1-05/R3-05): the dashboard grouped counts obey
        // the same branch intersection — cashier counts exclude branch B
        // with no filter, with branch A's filter, and with branch B's
        // filter (zero, never B's volume). Both seeded orders are
        // PendingConfirmation.
        foreach (var (path, expectedPending) in new[]
                 {
                     ("/orders/counts", 1),
                     ($"/orders/counts?branchId={branchA}", 1),
                     ($"/orders/counts?branchId={branchB}", 0),
                 })
        {
            (status, body) = await SendAsync(host, HttpMethod.Get, path, cashierToken);
            Assert.True(status == HttpStatusCode.OK, $"cashier counts {path}: {(int)status} {body}");
            using var counts = JsonDocument.Parse(body);
            Assert.Equal(expectedPending,
                counts.RootElement.GetProperty("pendingConfirmation").GetInt32());
            Assert.Equal(0, counts.RootElement.GetProperty("completed").GetInt32());
        }

        // The owner (tenant scope) still sees both — the refusal is the
        // branch scope, not missing data; owner counts see both orders.
        (status, body) = await SendAsync(host, HttpMethod.Get, "/orders/counts", ownerToken);
        Assert.True(status == HttpStatusCode.OK, $"owner counts: {(int)status} {body}");
        using (var counts = JsonDocument.Parse(body))
            Assert.Equal(2, counts.RootElement.GetProperty("pendingConfirmation").GetInt32());
        (status, body) = await SendAsync(host, HttpMethod.Get, "/orders/", ownerToken);
        Assert.True(status == HttpStatusCode.OK, $"owner list: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(2, doc.RootElement.GetProperty("totalCount").GetInt32());
    }

    // ---- seeding helpers ---------------------------------------------------

    private static async Task<string> RegisterOwnerAsync(WebHttpHost host, string email, string mobile)
    {
        const string password = "OwnerPass123!";
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "Journey Owner", mobile });
        Assert.True(status == HttpStatusCode.Accepted, $"register: {(int)status} {body}");
        var inbox = host.Services.GetRequiredService<DevEmailInbox>();
        string? token = null;
        for (var i = 0; i < 300 && token is null; i++)
        {
            token = inbox.Get(email);
            if (token is null) await Task.Delay(100);
        }
        Assert.NotNull(token);
        (status, _) = await SendAsync(host, HttpMethod.Post, "/identity/auth/verify-email", null,
            new { token });
        Assert.Equal(HttpStatusCode.NoContent, status);
        var preTenant = await LoginAsync(host, email, password);
        (status, body) = await SendAsync(host, HttpMethod.Post, "/onboarding/business", preTenant,
            new { name = "Journey Business" });
        Assert.True(status == HttpStatusCode.Created, $"onboarding: {(int)status} {body}");
        return await LoginAsync(host, email, password);
    }

    private static async Task<(Guid TenantId, Guid StoreId)> CreateStoreAsync(
        WebHttpHost host, string token, string name, string slug)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/store/", token,
            new { name, slug });
        Assert.True(status == HttpStatusCode.OK, $"create store: {(int)status} {body}");
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.GetProperty("tenantId").GetGuid(),
            doc.RootElement.GetProperty("id").GetGuid());
    }

    private static async Task ProfileAndActivateAsync(WebHttpHost host, string token, string name)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Put, "/store/profile", token, new
        {
            name,
            descriptionShort = (string?)null,
            descriptionFull = (string?)null,
            phone = "+92 300 1234567",
            whatsAppNumber = (string?)null,
            email = (string?)null,
            websiteUrl = (string?)null,
            defaultCurrency = "PKR",
            defaultLocale = "en-PK",
            isPublic = true,
            businessType = 0,
        });
        Assert.True(status == HttpStatusCode.OK, $"store profile: {(int)status} {body}");
        (status, body) = await SendAsync(host, HttpMethod.Post, "/store/activate", token);
        Assert.True(status == HttpStatusCode.OK, $"store activate: {(int)status} {body}");
    }

    private static async Task<Guid> SeedBranchAsync(
        WebHttpHost host, Guid tenantId, Guid storeId, string name, string code, bool isMain)
    {
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
        var branch = new StoreBranch
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeId,
            Name = name, Code = code, IsMain = isMain,
            Status = StoreBranchStatus.Active, CreatedAtUtc = DateTime.UtcNow,
            TakeawayEnabled = true,
            // Branch marker: the delivery radius is measured from here.
            Latitude = 31.52m, Longitude = 74.36m,
        };
        store.Branches.Add(branch);
        // Open around the real clock (branch-local Asia/Karachi): the
        // placement eligibility leg evaluates "now", so the seeded window
        // is centred on it instead of assuming a wall-clock hour.
        var karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, karachi);
        var open = TimeOnly.FromDateTime(localNow).AddHours(-2);
        var close = TimeOnly.FromDateTime(localNow).AddHours(2);
        foreach (var day in Enum.GetValues<DayOfWeek>())
            store.BranchHours.Add(new BranchHours
            {
                Id = Guid.NewGuid(), BranchId = branch.Id,
                DayOfWeek = day, OpenTime = open, CloseTime = close,
            });
        await store.SaveChangesAsync();
        return branch.Id;
    }

    /// <summary>Active subscription carrying the real registry keys the
    /// journeys need: digital menu + delivery ordering on, employee seats
    /// for the branch-staff fact.</summary>
    private static async Task SeedEntitlementsAsync(WebHttpHost host, Guid tenantId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>();
        var now = DateTime.UtcNow;
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "JOURNEY", Name = "Journey",
            Visibility = PlanVisibility.Private,
            Status = PlanStatus.Published, CreatedAtUtc = now
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1,
            Name = "Journey v1", MonthlyPrice = 0, AnnualPrice = 0,
            Currency = "PKR", Status = PlanStatus.Draft, CreatedAtUtc = now,
            EffectiveAtUtc = now, PublishedAtUtc = now
        };
        db.Features.AddRange(
            new SubscriptionFeature
            {
                Key = "store.digital_menu", Name = "Online menu",
                Type = EntitlementType.Boolean, Active = true, CreatedAtUtc = now
            },
            new SubscriptionFeature
            {
                Key = "ordering.delivery", Name = "Delivery ordering",
                Type = EntitlementType.Boolean, Active = true, CreatedAtUtc = now
            },
            new SubscriptionFeature
            {
                Key = "store.max_employees_per_branch", Name = "Employees per branch",
                Type = EntitlementType.Numeric, Unit = "employees",
                UnlimitedAllowed = true, Active = true, CreatedAtUtc = now
            });
        db.Plans.Add(plan);
        db.PlanVersions.Add(version);
        db.PlanEntitlements.AddRange(
            new PlanEntitlement
            {
                PlanVersionId = version.Id, FeatureKey = "store.digital_menu",
                BooleanValue = true
            },
            new PlanEntitlement
            {
                PlanVersionId = version.Id, FeatureKey = "ordering.delivery",
                BooleanValue = true
            },
            new PlanEntitlement
            {
                PlanVersionId = version.Id, FeatureKey = "store.max_employees_per_branch",
                NumericValue = 5
            });
        await db.SaveChangesAsync();
        version.Status = PlanStatus.Published;
        db.Subscriptions.Add(new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly, Currency = "PKR",
            PlanNameSnapshot = plan.Name, PlanVersionNumber = 1,
            StartsAtUtc = now.AddDays(-1), CurrentPeriodStartsAtUtc = now.AddDays(-1),
            CurrentPeriodEndsAtUtc = now.AddDays(30)
        });
        await db.SaveChangesAsync();
    }

    /// <summary>The published snapshot exactly as the publisher writes it:
    /// one delivery-applicable item at 500, assigned to the branch. The
    /// product row the snapshot names is seeded too: since permanent
    /// product deletion landed (2026-12-16, a002468) order validation
    /// treats a snapshot item whose product row is missing as deleted
    /// after publish and refuses it catalog.item_unavailable — a
    /// snapshot-only seed with a phantom ProductId no longer sells.</summary>
    private static async Task<Guid> SeedPublishedMenuAsync(
        WebHttpHost host, Guid tenantId, Guid storeId, Guid branchId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var now = DateTime.UtcNow;
        var menuItemId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        db.Products.Add(new CatalogProduct
        {
            Id = productId, TenantId = tenantId, StoreId = storeId,
            Name = "Journey Burger", BasePrice = 500m, Currency = "PKR",
            IsActive = true, CreatedAtUtc = now
        });
        var content = new CatalogPublishedContent(
            SourceDraftVersion: 1,
            Sections: Array.Empty<CatalogPublishedSection>(),
            UnsectionedItems: new[]
            {
                new CatalogPublishedItem(
                    MenuItemId: menuItemId, ProductId: productId,
                    Name: "Journey Burger", Description: null, ImageUrl: null,
                    ItemPrice: 500m, ProductBasePrice: null, Currency: "PKR",
                    IsAvailable: true, DineIn: true, Takeaway: true,
                    WhatsAppOrdering: true, Delivery: true,
                    Variants: Array.Empty<CatalogPublishedVariant>(),
                    ModifierGroups: Array.Empty<CatalogPublishedModifierGroup>(),
                    BranchOverrides: Array.Empty<CatalogPublishedBranchOverride>())
            },
            BranchIds: new[] { branchId });
        var snapshot = new CatalogPublishedMenu
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeId,
            MenuId = Guid.NewGuid(), PublishedVersion = 1, SourceDraftVersion = 1,
            Content = CatalogPublishedContentSerializer.Serialize(content),
            PublishedAtUtc = now
        };
        var menu = new CatalogMenu
        {
            Id = snapshot.MenuId, TenantId = tenantId, StoreId = storeId,
            Name = "Main Menu", IsDefault = true, Status = CatalogMenuStatus.Draft,
            Version = 1, PublishedSnapshotId = snapshot.Id, PublishedVersion = 1,
            PublishedAtUtc = now, CreatedAtUtc = now
        };
        db.Menus.Add(menu);
        db.PublishedMenus.Add(snapshot);
        await db.SaveChangesAsync();
        return menuItemId;
    }

    private static async Task SeedDeliverySettingsAsync(WebHttpHost host, Guid tenantId, Guid branchId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeliveryDbContext>();
        db.BranchSettings.Add(new BranchDeliverySettings
        {
            Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branchId,
            // E-04 (2026-12-17): no delivery area = delivery fails
            // closed (no address-only mode), so the seed carries a
            // real legacy radius area around the branch marker.
            Enabled = true, FeeAmount = 150m, RadiusKm = 5m,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> SeedOrderAsync(
        WebHttpHost host, Guid tenantId, Guid storeId, Guid branchId, string orderNumber)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        var order = new Order
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeId, BranchId = branchId,
            OrderNumber = orderNumber, Channel = OrderChannel.Staff,
            OrderType = OrderType.Takeaway, OrderStatus = OrderStatus.PendingConfirmation,
            PaymentStatus = PaymentStatus.Unpaid, CustomerName = "Seed Customer",
            CustomerPhone = "+923001234567", Subtotal = 500m, Total = 500m,
            Currency = "PKR", IdempotencyKey = "seed-" + orderNumber,
            IdempotencyFingerprint = new string('a', 64),
            CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    private static Guid RoleId(JsonDocument roles, string name)
    {
        foreach (var role in roles.RootElement.EnumerateArray())
            if (role.GetProperty("name").GetString() == name)
                return role.GetProperty("id").GetGuid();
        throw new InvalidOperationException($"Role {name} not found in {roles.RootElement}");
    }

    private static async Task<string> LoginAsync(WebHttpHost host, string email, string password)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/identity/auth/login", null,
            new { email, password });
        Assert.True(status == HttpStatusCode.OK, $"login {email}: {(int)status} {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static async Task<JsonDocument> GetJsonAsync(WebHttpHost host, string url, string token)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Get, url, token);
        Assert.True(status == HttpStatusCode.OK, $"GET {url}: {(int)status} {body}");
        return JsonDocument.Parse(body);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        WebHttpHost host, HttpMethod method, string url, string? bearer, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await host.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
