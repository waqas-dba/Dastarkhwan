using System.Security.Cryptography;
using System.Text;
using CoreKit.Access.Rls;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using CoreKit.PostgresSecurity.Tests.Support;
using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// B1 (P0, owner-authorized 2026-12-11): anonymous public orders always
/// refused 409 orders.price_changed under FORCE RLS. Root cause: the Orders
/// public entry points never entered the RLS system scope, so with no
/// authenticated tenant the ambient session carried no tenant GUC and
/// Catalog's resolver/validator could not see CAT_Menus /
/// CAT_PublishedMenus — order-code resolution failed closed as
/// "menu changed" on every placement (status / receipt / cancel /
/// table-bill could not see their ORD_* rows either).
///
/// These facts drive the REAL OrderService + CatalogResolver +
/// StoreResolver + SubscriptionEntitlementReader over the app role with
/// the real RLS interceptor stack and NO ambient tenant — the anonymous
/// plane exactly as production composes it. The without-scope fact pins
/// the defect; the with-scope facts prove placement (takeaway + guest
/// dine-in), status, receipt, cancel and table-bill all work, while an
/// unpublished store and another tenant's order stay invisible.
/// </summary>
public sealed class AnonymousPublicOrderRlsTests : PgSecurityTestBase
{
    private const string TableToken = "b1-guest-table-token-0000000000000000000001"; // 43 chars

    private static readonly DateTimeOffset FixedNow =
        new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero); // 17:00 Asia/Karachi

    [Fact]
    public async Task AnonymousPlacement_WithoutSystemScope_RefusesPriceChanged_TheB1Defect()
    {
        if (!Available) return;
        await AugmentSeedAsync();

        // OrderService constructed WITHOUT the scope (the pre-B1 shape):
        // Store/Catalog public reads still wrap themselves, but the
        // placement funnel's resolver/validator/ORD writes run with no
        // tenant GUC and no system flag, so the published menu is
        // invisible and placement refuses orders.price_changed.
        var service = BuildService(withSystemScope: false, out var contexts);
        await using var _ = contexts;
        var result = await service.PlacePublicOrderAsync("store-a", "main", TakeawayRequest("b1-noscope"));

        Assert.False(result.IsSuccess);
        // Without scope the store/menu cannot be resolved and placement
        // still fails closed. E-09 surfaces that eligibility/composition
        // refusal truthfully as channel_not_eligible without naming a leg.
        Assert.Equal("orders.channel_not_eligible", result.Failure!.Code);
    }

    [Fact]
    public async Task AnonymousPlacement_WithSystemScope_PlacesAndStatusReceiptCancelWork()
    {
        if (!Available) return;
        await AugmentSeedAsync();

        var service = BuildService(withSystemScope: true, out var contexts);
        await using var _ = contexts;

        var placed = await service.PlacePublicOrderAsync("store-a", "main", TakeawayRequest("b1-place"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var orderNumber = placed.Value!.OrderNumber;

        var status = await service.GetPublicOrderStatusAsync("store-a", orderNumber, "03001234567",
            placed.Value.AccessToken);
        Assert.True(status.IsSuccess, status.Failure?.Code);
        Assert.Equal(900m, status.Value!.Total); // 2 x branch-override 450

        var receipt = await service.GetPublicReceiptAsync("store-a", orderNumber, "03001234567",
            placed.Value.AccessToken);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal(900m, receipt.Value!.Total);
        Assert.Single(receipt.Value.Items);

        var cancelled = await service.CancelPublicOrderAsync("store-a", orderNumber,
            new PublicOrderCancelRequest("03001234567", "Changed my mind", placed.Value.AccessToken));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Value!.Status);
    }

    [Fact]
    public async Task AnonymousPlacement_UnpublishedStoreAndOtherTenantStayInvisible()
    {
        if (!Available) return;
        await AugmentSeedAsync();

        var service = BuildService(withSystemScope: true, out var contexts);
        await using var _ = contexts;

        // Tenant B never published: its draft menu must not become
        // orderable through the system scope.
        var unpublished = await service.PlacePublicOrderAsync("store-b", "main", TakeawayRequest("b1-unpub"));
        Assert.False(unpublished.IsSuccess);
        Assert.Equal("orders.price_changed", unpublished.Failure!.Code);

        // Tenant B's seeded order (same number shape, its own phone) is
        // not findable through tenant A's storefront.
        var crossTenant = await service.GetPublicOrderStatusAsync(
            "store-a", "DK-main-20261201-0001", "03007654321", null);
        Assert.False(crossTenant.IsSuccess);
        Assert.Equal("orders.not_found", crossTenant.Failure!.Code);

        // A Guid-addressed line naming tenant B's item at tenant A's
        // store prices against A's published snapshot only: refused.
        var foreignItem = await service.PlacePublicOrderAsync("store-a", "main",
            new PublicOrderRequest(
                Lines: new[] { new OrderLineRequest(SeedData.MenuItemB, null, Array.Empty<Guid>(), 1) },
                CustomerName: "Guest", CustomerPhone: "03001234567",
                OrderType: OrderType.Takeaway, IdempotencyKey: "foreign-test-key-test"));
        Assert.False(foreignItem.IsSuccess);
    }

    [Fact]
    public async Task GuestDineInPlacementAndTableBill_WorkUnderSystemScope()
    {
        if (!Available) return;
        await AugmentSeedAsync();

        var service = BuildService(withSystemScope: true, out var contexts);
        await using var _ = contexts;

        var placed = await service.PlacePublicDineInOrderAsync(new PublicDineInOrderRequest(
            Token: TableToken,
            Lines: new[] { new OrderLineRequest(Guid.Empty, null, Array.Empty<Guid>(), 1, OrderCode: "1-0.0") },
            CustomerName: "Guest", CustomerPhone: "03001234567",
            IdempotencyKey: "dinein-test-key-test", ExpectedTotal: 450m));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var bill = await service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(TableToken));
        Assert.True(bill.IsSuccess, bill.Failure?.Code);
        Assert.Equal(450m, bill.Value!.Total);
        Assert.Single(bill.Value.Orders);
    }

    private static PublicOrderRequest TakeawayRequest(string key) => new(
        Lines: new[] { new OrderLineRequest(Guid.Empty, null, Array.Empty<Guid>(), 2, OrderCode: "1-0.0") },
        CustomerName: "Guest Customer", CustomerPhone: "03001234567",
        OrderType: OrderType.Takeaway, IdempotencyKey: key.PadRight(16, '-'), ExpectedTotal: 900m);

    /// <summary>Composes the anonymous plane the way the host does: real
    /// resolvers/reader/service over app-role contexts carrying the RLS
    /// interceptors, no ambient tenant, no authenticated actor. Only the
    /// permission/membership/tenant-status bridges are faked (they are
    /// Integration composition, not the surface under test).</summary>
    private OrderService BuildService(bool withSystemScope, out ContextBag contexts)
    {
        var rls = new RlsContext();
        var time = new FixedTime(FixedNow);
        var bag = new ContextBag();
        contexts = bag;

        TContext Context<TContext>(Func<DbContextOptions<TContext>, TContext> factory)
            where TContext : DbContext
        {
            var options = new DbContextOptionsBuilder<TContext>()
                .UseNpgsql(Db!.AppConnectionString)
                .AddInterceptors(
                    new RlsConnectionInterceptor(rls),
                    new RlsCommandInterceptor(rls),
                    new RlsTransactionInterceptor(rls))
                .Options;
            var context = factory(options);
            bag.Add(context);
            return context;
        }

        var tenantStatus = new AlwaysActiveTenant();
        var entitlements = new SubscriptionEntitlementReader(
            Context<SubscriptionDbContext>(o => new SubscriptionDbContext(o)), time);
        var storeResolver = new StoreResolver(
            Context<StoreDbContext>(o => new StoreDbContext(o)),
            tenantStatus, new StoreEntitlementGate(entitlements), rls);
        var catalogResolver = new CatalogResolver(
            Context<CatalogDbContext>(o => new CatalogDbContext(o)),
            storeResolver, entitlements, storeResolver, rls);

        return new OrderService(
            Context<OrdersDbContext>(o => new OrdersDbContext(o)),
            new NoTenant(), new HttpContextAccessor(), time,
            permissions: new NoPermissions(), tenantStatus: tenantStatus,
            stores: storeResolver, branches: storeResolver,
            availability: storeResolver, publicLookup: storeResolver,
            validator: catalogResolver, menuReader: catalogResolver,
            orderingSettings: storeResolver,
            orderingTerms: storeResolver,
            membership: new NoMembership(), tableContexts: storeResolver,
            publicResolver: catalogResolver,
            rls: withSystemScope ? rls : null);
    }

    /// <summary>Turns the two-tenant RLS fixture into a servable public
    /// storefront for tenant A (real published snapshot content, channel
    /// entitlements, open hours, a live subscription period, an open table
    /// session with a known QR token) — owner-side, before any scenario
    /// runs as the app role. Tenant B stays unpublished.</summary>
    private async Task AugmentSeedAsync()
    {
        var content = CatalogPublishedContentSerializer.Serialize(new CatalogPublishedContent(
            SourceDraftVersion: 1,
            Sections: Array.Empty<CatalogPublishedSection>(),
            UnsectionedItems: new[]
            {
                new CatalogPublishedItem(SeedData.MenuItemA, SeedData.ProductA, "Burger A", null, null, ItemPrice: 500m, ProductBasePrice: 500m, Currency: "PKR", IsAvailable: true, DineIn: true, Takeaway: true, WhatsAppOrdering: false, Delivery: false, Variants: Array.Empty<CatalogPublishedVariant>(), ModifierGroups: Array.Empty<CatalogPublishedModifierGroup>(), BranchOverrides: new[]
                    {
                        new CatalogPublishedBranchOverride(SeedData.BranchA, 450m, true)
                    })
            },
            BranchIds: Array.Empty<Guid>()));
        var tokenHash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(TableToken)));

        await using var connection = await Db!.OpenOwnerAsync();
        await using var command = new NpgsqlCommand($"""
            UPDATE catalog."CAT_PublishedMenus" SET "Content" = @content::jsonb
              WHERE "Id" = '{SeedData.PublishedMenuA}';
            INSERT INTO subscription."SUB_Features" ("Key","Name","Type","Unit","Active","PubliclyDisplayed","UnlimitedAllowed","CreatedAtUtc") VALUES
              ('ordering.takeaway','Takeaway ordering','Boolean',NULL,true,true,false,TIMESTAMPTZ '2026-12-01 00:00:00+00'),
              ('ordering.dine_in','Dine-in ordering','Boolean',NULL,true,true,false,TIMESTAMPTZ '2026-12-01 00:00:00+00'),
              ('store.digital_menu','Digital menu','Boolean',NULL,true,true,false,TIMESTAMPTZ '2026-12-01 00:00:00+00');
            INSERT INTO subscription."SUB_PlanEntitlements" ("PlanVersionId","FeatureKey","BooleanValue","NumericValue","Unlimited") VALUES
              ('{SeedData.PlanVersion}','ordering.takeaway',true,NULL,false),
              ('{SeedData.PlanVersion}','ordering.dine_in',true,NULL,false),
              ('{SeedData.PlanVersion}','store.digital_menu',true,NULL,false);
            UPDATE subscription."SUB_Subscriptions"
              SET "CurrentPeriodStartsAtUtc" = TIMESTAMPTZ '2026-12-01 00:00:00+00',
                  "CurrentPeriodEndsAtUtc" = TIMESTAMPTZ '2027-01-01 00:00:00+00';
            UPDATE store."STO_Stores" SET "TaxRatePercent" = 0, "ServiceChargeRatePercent" = 0;
            INSERT INTO store."STO_BranchHours" ("Id","BranchId","DayOfWeek","OpenTime","CloseTime")
              SELECT gen_random_uuid(), '{SeedData.BranchA}', day, TIME '00:00', TIME '23:59'
              FROM unnest(ARRAY['Sunday','Monday','Tuesday','Wednesday','Thursday','Friday','Saturday']) AS day;
            INSERT INTO store."STO_BranchHours" ("Id","BranchId","DayOfWeek","OpenTime","CloseTime")
              SELECT gen_random_uuid(), '{SeedData.BranchB}', day, TIME '00:00', TIME '23:59'
              FROM unnest(ARRAY['Sunday','Monday','Tuesday','Wednesday','Thursday','Friday','Saturday']) AS day;
            UPDATE store."STO_BranchTableQrs" SET "TokenHash" = @tokenHash
              WHERE "Id" = '{SeedData.BranchTableQrA}';
            INSERT INTO orders."ORD_TableSessions"
              ("Id","TenantId","StoreId","BranchId","TableId","Status","OpenedByUserId",
               "CustomerName","CustomerPhone","OpenedAtUtc","ExpiresAtUtc","ConcurrencyStamp","CreatedAtUtc")
            VALUES (gen_random_uuid(),'{SeedData.TenantA}','{SeedData.StoreA}','{SeedData.BranchA}',
              '{SeedData.BranchTableA}','Open','{SeedData.UserA}','Guest','+923001234567',
              TIMESTAMPTZ '2026-12-11 11:00:00+00', TIMESTAMPTZ '2026-12-11 23:00:00+00',
              '00000000-0000-0000-0000-0000000000aa', TIMESTAMPTZ '2026-12-11 11:00:00+00');
            """, connection);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("tokenHash", tokenHash);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ContextBag : IAsyncDisposable
    {
        private readonly List<DbContext> _contexts = new();
        public void Add(DbContext context) => _contexts.Add(context);
        public async ValueTask DisposeAsync()
        {
            foreach (var context in _contexts)
                await context.DisposeAsync();
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class NoTenant : ICurrentTenant
    {
        public bool IsResolved => false;
        public Guid? Id => null;
        public Guid RequiredId => throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId) => throw new NotSupportedException();
    }

    private sealed class NoPermissions : IOrdersPermissionChecker
    {
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    private sealed class AlwaysActiveTenant : IOrdersTenantStatusChecker, IStoreTenantStatusChecker
    {
        public Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private sealed class NoMembership : IOrdersStaffMembershipChecker
    {
        public Task<bool> IsTenantMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
            => Task.FromResult(false);
    }
}
