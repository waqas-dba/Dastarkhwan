using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Media lifecycle over the real HTTP pipeline: upload → public get →
/// usage → library list (purpose/size/used-where) → reference-guarded
/// delete, plus existence+purpose on product/branding writes (a
/// payment proof or a nonexistent own-media URL can never become a
/// public picture) and decode refusal for truncated images.
/// </summary>
public sealed class MediaLifecycleHttpTests
{
    [Fact]
    public async Task Upload_get_usage_list_and_reference_guarded_delete()
    {
        await using var host = await WebHttpHost.StartAsync();
        var ownerToken = await RegisterOwnerAsync(host);
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken);
        var branchId = await SeedBranchAsync(host, tenantId, storeId);
        await SeedEntitlementAsync(host, tenantId);

        // Upload a menu picture (700px wide: 320/640 variants generate).
        var (status, body) = await UploadAsync(host, ownerToken, Png(700, 500), "dish.png", "menu-item");
        Assert.True(status == HttpStatusCode.OK, $"upload returned {(int)status}: {body}");
        string dishUrl;
        long dishUsage;
        using (var doc = JsonDocument.Parse(body))
        {
            dishUrl = doc.RootElement.GetProperty("url").GetString()!;
            Assert.Matches(@"^/media/files/[0-9a-f]{32}/[0-9a-f]{32}\.png$", dishUrl);
            Assert.Equal("image/png", doc.RootElement.GetProperty("contentType").GetString());
            dishUsage = doc.RootElement.GetProperty("usageBytes").GetInt64();
            Assert.True(dishUsage > doc.RootElement.GetProperty("sizeBytes").GetInt64(),
                "usage folds variant bytes in");
        }

        // Public get (anonymous) + variant get.
        using (var anon = await host.Client.GetAsync(dishUrl))
        {
            Assert.Equal(HttpStatusCode.OK, anon.StatusCode);
            Assert.Equal("image/png", anon.Content.Headers.ContentType?.MediaType);
            Assert.NotNull(anon.Headers.ETag);
        }
        var variantUrl = dishUrl[..^4] + "-320.webp";
        using (var anon = await host.Client.GetAsync(variantUrl))
            Assert.Equal(HttpStatusCode.OK, anon.StatusCode);

        // Usage: own tenant numbers; anonymous refused.
        var usage = await GetJsonAsync(host, "/media/usage", ownerToken);
        Assert.Equal(dishUsage, usage.RootElement.GetProperty("usageBytes").GetInt64());
        Assert.True(usage.RootElement.GetProperty("quotaBytes").GetInt64() > 0);
        (status, _) = await SendAsync(host, HttpMethod.Get, "/media/usage", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        // Library: purpose/size/used-where, unused before referencing.
        var item = await ListItemAsync(host, ownerToken, dishUrl);
        Assert.Equal("menu-item", item.GetProperty("purpose").GetString());
        Assert.True(item.GetProperty("sizeBytes").GetInt64() > 0);
        Assert.Equal(0, item.GetProperty("usedWhere").GetArrayLength());

        // Reference it from a food: used-where names the food and
        // delete is refused 409, file still serving.
        (status, body) = await SendAsync(host, HttpMethod.Post, "/catalog/first-food", ownerToken,
            new
            {
                idempotencyKey = "media-lifecycle-zinger", sectionName = "Burgers",
                productName = "Zinger Burger", price = 450m, imageUrl = dishUrl
            });
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.Created,
            $"product create returned {(int)status}: {body}");
        item = await ListItemAsync(host, ownerToken, dishUrl);
        Assert.Contains(item.GetProperty("usedWhere").EnumerateArray(),
            w => w.GetString() == "Food: Zinger Burger");
        (status, body) = await SendAsync(host, HttpMethod.Delete, dishUrl, ownerToken);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("media.in_use", body, StringComparison.Ordinal);
        Assert.Contains("Food: Zinger Burger", body, StringComparison.Ordinal);
        using (var anon = await host.Client.GetAsync(dishUrl))
            Assert.Equal(HttpStatusCode.OK, anon.StatusCode);

        // Payment proof: private get, listed for the owner, and never
        // acceptable as a product/branding picture.
        (status, body) = await UploadAsync(host, ownerToken, Png(120, 90), "receipt.png", "payment-proof");
        Assert.True(status == HttpStatusCode.OK, $"proof upload returned {(int)status}: {body}");
        string proofUrl;
        using (var doc = JsonDocument.Parse(body))
            proofUrl = doc.RootElement.GetProperty("url").GetString()!;
        using (var anon = await host.Client.GetAsync(proofUrl))
            Assert.Equal(HttpStatusCode.NotFound, anon.StatusCode);
        (status, _) = await SendAsync(host, HttpMethod.Get, proofUrl, ownerToken);
        Assert.Equal(HttpStatusCode.OK, status);
        item = await ListItemAsync(host, ownerToken, proofUrl);
        Assert.Equal("payment-proof", item.GetProperty("purpose").GetString());

        (status, body) = await SendAsync(host, HttpMethod.Post, "/catalog/products", ownerToken,
            new { name = "Proof Burger", basePrice = 100m, imageUrl = proofUrl });
        Assert.True(status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity,
            $"product with proof image returned {(int)status}: {body}");
        Assert.Contains("saved photos", body, StringComparison.Ordinal);

        var missingUrl = $"/media/files/{tenantId:N}/{Guid.NewGuid():N}.png";
        (status, body) = await SendAsync(host, HttpMethod.Put, "/store/branding", ownerToken,
            new { logoUrl = missingUrl, coverUrl = (string?)null, showCover = true });
        Assert.True(status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity,
            $"branding with missing image returned {(int)status}: {body}");
        (status, body) = await SendAsync(host, HttpMethod.Put, "/store/branding", ownerToken,
            new { logoUrl = proofUrl, coverUrl = (string?)null, showCover = true });
        Assert.True(status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity,
            $"branding with proof image returned {(int)status}: {body}");

        // Branding with the real dish picture works and lists as used.
        (status, body) = await SendAsync(host, HttpMethod.Put, "/store/branding", ownerToken,
            new { logoUrl = dishUrl, coverUrl = (string?)null, showCover = true });
        Assert.True(status == HttpStatusCode.OK, $"branding returned {(int)status}: {body}");
        item = await ListItemAsync(host, ownerToken, dishUrl);
        Assert.Contains(item.GetProperty("usedWhere").EnumerateArray(),
            w => w.GetString() == "Shop logo");
        (status, _) = await SendAsync(host, HttpMethod.Put, "/store/branding", ownerToken,
            new { logoUrl = (string?)null, coverUrl = (string?)null, showCover = true });
        Assert.Equal(HttpStatusCode.OK, status);

        // Unused proof deletes; then it is gone for the owner too.
        (status, _) = await SendAsync(host, HttpMethod.Delete, proofUrl, ownerToken);
        Assert.Equal(HttpStatusCode.NoContent, status);
        (status, _) = await SendAsync(host, HttpMethod.Get, proofUrl, ownerToken);
        Assert.Equal(HttpStatusCode.NotFound, status);

        // Unused menu picture deletes and leaves the library.
        (status, body) = await UploadAsync(host, ownerToken, Png(64, 48), "extra.png", "menu-item");
        Assert.Equal(HttpStatusCode.OK, status);
        string extraUrl;
        using (var doc = JsonDocument.Parse(body))
            extraUrl = doc.RootElement.GetProperty("url").GetString()!;
        (status, _) = await SendAsync(host, HttpMethod.Delete, extraUrl, ownerToken);
        Assert.Equal(HttpStatusCode.NoContent, status);
        var list = await GetJsonAsync(host, "/media/list", ownerToken);
        Assert.DoesNotContain(list.RootElement.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("url").GetString() == extraUrl);

        // Foreign scope delete is the identical 404; a cashier with no
        // media permission cannot delete the used dish picture either.
        var foreignUrl = $"/media/files/{Guid.NewGuid():N}/{Guid.NewGuid():N}.png";
        (status, _) = await SendAsync(host, HttpMethod.Delete, foreignUrl, ownerToken);
        Assert.Equal(HttpStatusCode.NotFound, status);

        var cashierToken = await CreateCashierAsync(host, ownerToken, tenantId, branchId);
        (status, _) = await SendAsync(host, HttpMethod.Delete, dishUrl, cashierToken);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Get, "/media/list", cashierToken);
        Assert.Equal(HttpStatusCode.Forbidden, status);

        // Truncated image (PNG magic, garbage body) is refused at
        // upload, never stored.
        var truncated = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }
            .Concat(new byte[64]).ToArray();
        (status, body) = await UploadAsync(host, ownerToken, truncated, "broken.png", "menu-item");
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.DarkGreen);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private static async Task<(HttpStatusCode Status, string Body)> UploadAsync(
        WebHttpHost host, string token, byte[] content, string fileName, string purpose)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", fileName);
        form.Add(new StringContent(purpose), "purpose");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/media/upload")
        {
            Content = form
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await host.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> ListItemAsync(
        WebHttpHost host, string token, string url)
    {
        var list = await GetJsonAsync(host, "/media/list", token);
        Assert.True(list.RootElement.GetProperty("usageBytes").GetInt64() > 0);
        Assert.True(list.RootElement.GetProperty("quotaBytes").GetInt64() > 0);
        return list.RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("url").GetString() == url).Clone();
    }

    private static async Task<string> CreateCashierAsync(
        WebHttpHost host, string ownerToken, Guid tenantId, Guid branchId)
    {
        var roles = await GetJsonAsync(host, $"/access/branches/{branchId}/roles", ownerToken);
        var cashierRole = roles.RootElement.EnumerateArray()
            .Single(r => r.GetProperty("name").GetString() == "Cashier")
            .GetProperty("id").GetGuid();
        var (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", ownerToken, new
            {
                displayName = "Lifecycle Cashier", email = "lifecycle-cashier@example.com",
                mobile = "03003330002", branchId, roleId = cashierRole
            });
        Assert.Equal(HttpStatusCode.Created, status);
        string activationToken;
        using (var created = JsonDocument.Parse(body))
            activationToken = created.RootElement.GetProperty("activationToken").GetString()!;
        (status, body) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/activate-employee", null,
            new { token = activationToken, newPassword = "CashierPass123!" });
        Assert.True(status == HttpStatusCode.NoContent, $"activate returned {(int)status}: {body}");
        return await LoginAsync(host, "lifecycle-cashier@example.com", "CashierPass123!");
    }

    private static async Task<string> RegisterOwnerAsync(WebHttpHost host)
    {
        const string email = "lifecycle-owner@example.com";
        const string password = "OwnerPass123!";
        var (status, _) = await SendAsync(host, HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "Lifecycle Owner", mobile = "03009990003" });
        Assert.Equal(HttpStatusCode.Accepted, status);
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
        (status, _) = await SendAsync(host, HttpMethod.Post, "/onboarding/business", preTenant,
            new { name = "Lifecycle Foods" });
        Assert.Equal(HttpStatusCode.Created, status);
        return await LoginAsync(host, email, password);
    }

    private static async Task<(Guid TenantId, Guid StoreId)> CreateStoreAsync(
        WebHttpHost host, string token)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/store/", token,
            new { name = "Lifecycle Foods", slug = "lifecycle-foods" });
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.GetProperty("tenantId").GetGuid(),
            doc.RootElement.GetProperty("id").GetGuid());
    }

    private static async Task<Guid> SeedBranchAsync(
        WebHttpHost host, Guid tenantId, Guid storeId)
    {
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
        var branch = new StoreBranch
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeId,
            Name = "Main", Code = "main", IsMain = true,
            Status = StoreBranchStatus.Active, CreatedAtUtc = DateTime.UtcNow
        };
        store.Branches.Add(branch);
        await store.SaveChangesAsync();
        return branch.Id;
    }

    private static async Task SeedEntitlementAsync(WebHttpHost host, Guid tenantId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>();
        var now = DateTime.UtcNow;
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "LCTEST", Name = "Lifecycle Test",
            Visibility = PlanVisibility.Private,
            Status = PlanStatus.Published, CreatedAtUtc = now
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1,
            Name = "Lifecycle Test v1", MonthlyPrice = 0, AnnualPrice = 0,
            Currency = "PKR", Status = PlanStatus.Draft, CreatedAtUtc = now,
            EffectiveAtUtc = now, PublishedAtUtc = now
        };
        db.Features.Add(new SubscriptionFeature
        {
            Key = "store.max_employees_per_branch", Name = "Employees per branch",
            Type = EntitlementType.Numeric, Unit = "employees",
            UnlimitedAllowed = true, Active = true, CreatedAtUtc = now
        });
        db.Features.Add(new SubscriptionFeature
        {
            Key = "store.digital_menu", Name = "Online menu",
            Type = EntitlementType.Boolean,
            UnlimitedAllowed = false, Active = true, CreatedAtUtc = now
        });
        db.Plans.Add(plan);
        db.PlanVersions.Add(version);
        db.PlanEntitlements.Add(new PlanEntitlement
        {
            PlanVersionId = version.Id, FeatureKey = "store.max_employees_per_branch",
            NumericValue = 5
        });
        db.PlanEntitlements.Add(new PlanEntitlement
        {
            PlanVersionId = version.Id, FeatureKey = "store.digital_menu",
            BooleanValue = true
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

    private static async Task<string> LoginAsync(WebHttpHost host, string email, string password)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/identity/auth/login", null,
            new { email, password });
        Assert.True(status == HttpStatusCode.OK, $"login {email} returned {(int)status}: {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static async Task<JsonDocument> GetJsonAsync(WebHttpHost host, string url, string token)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Get, url, token);
        Assert.True(status == HttpStatusCode.OK, $"GET {url} returned {(int)status}: {body}");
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
