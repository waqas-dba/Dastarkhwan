using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using CoreKit.Store.Contracts;
using Xunit;

namespace CoreKit.Orders.Tests;

/// <summary>
/// The shared Orders scenario: one tenant with its exactly-one store and one
/// branch, registered consistently across every fake the service composes
/// (Store resolvers, the public lookup, availability), plus the item ids the
/// fake Catalog validator prices. Mirrors CatalogSeed: the scenario is built
/// once per test class and every test drives the real OrderService over it.
/// </summary>
internal sealed record OrdersScenario(
    Guid TenantId, Guid StoreId, Guid BranchId, string BranchCode,
    Guid BurgerItemId, Guid FriesItemId, Guid LargeVariantId, Guid CheeseId, Guid ColaId,
    OrderService Service, FakeDeliveryService Delivery,
    OrdersDbContext Db = null!, Guid Actor = default,
    FakeOrderCodLifecyclePort? Cod = null,
    FakeStorePublishedOrderingTermsReader? OrderingTerms = null);

internal static class OrdersSeed
{
    public const string Slug = "al-noor";
    public const string BranchCode = "main";

    /// <summary>
    /// The ONE construction site for the service under test: every dependency
    /// is passed by name, so this factory is the single place to reconcile if
    /// the built OrderService constructor shape ever moves — every test in the
    /// suite goes through it.
    /// </summary>
    public static OrderService Service(
        OrdersDbContext db, TestTenant tenant, TestTime time, Guid actor,
        FakeStoreGateway stores, FakeStorePublicLookup lookup,
        FakeCatalogOrderValidator validator, FakeStoreAvailability availability,
        FakeCatalogPublishedMenuReader menuReader,
        FakeOrdersPermissionChecker permissions, FakeOrdersTenantStatusChecker tenantStatus,
        FakeBranchOrderingSettingsReader? orderingSettings = null,
        FakeOrdersStaffMembershipChecker? membership = null,
        FakeTableContextResolver? tableContexts = null,
        FakeCatalogPublicOrderResolver? publicResolver = null,
        CoreKit.Identity.Contracts.IUserContactReader? contacts = null,
        FakeBranchTableResolver? tableNames = null,
        FakeDeliveryService? delivery = null,
        FakeOrderCodLifecyclePort? cod = null,
        CoreKit.Access.Contracts.IBranchAccessGuard? branchGuard = null,
        bool actorless = false,
        Microsoft.Extensions.Logging.ILogger<OrderService>? logger = null,
        FakeStorePublishedOrderingTermsReader? termsReader = null)
    {
        return new OrderService(db, tenant,
            actorless ? new TestHttpContextAccessor() : new TestHttpContextAccessor(actor), time,
            permissions: permissions, tenantStatus: tenantStatus,
            stores: stores, branches: stores, availability: availability,
            publicLookup: lookup, validator: validator, menuReader: menuReader,
            orderingSettings: orderingSettings ?? new FakeBranchOrderingSettingsReader(),
            orderingTerms: termsReader ?? new FakeStorePublishedOrderingTermsReader(),
            membership: membership ?? new FakeOrdersStaffMembershipChecker(),
            tableContexts: tableContexts ?? new FakeTableContextResolver(),
            publicResolver: publicResolver ?? new FakeCatalogPublicOrderResolver(),
            contacts: contacts,
            tableNames: tableNames ?? new FakeBranchTableResolver(),
            delivery: delivery ?? new FakeDeliveryService(
                orderingSettings ?? new FakeBranchOrderingSettingsReader(),
                membership ?? new FakeOrdersStaffMembershipChecker(), time, actor),
            cod: cod,
            logger: logger,
            branchGuard: branchGuard);
    }

    /// <summary>Registers a tenant, its store and its main branch in every fake,
    /// registers the scenario's sellable items on the fake published-menu read
    /// (a burger with a Large variant and Cheese/Cola modifiers, and fries),
    /// points the tenant context at the tenant, and returns the scenario.</summary>
    public static OrdersScenario Build(
        OrdersDbContext db, TestTenant tenant, TestTime time, Guid actor,
        FakeStoreGateway stores, FakeStorePublicLookup lookup,
        FakeCatalogOrderValidator validator, FakeStoreAvailability availability,
        FakeCatalogPublishedMenuReader menuReader,
        FakeOrdersPermissionChecker permissions, FakeOrdersTenantStatusChecker tenantStatus,
        FakeBranchOrderingSettingsReader? orderingSettings = null,
        FakeOrdersStaffMembershipChecker? membership = null,
        FakeTableContextResolver? tableContexts = null,
        FakeCatalogPublicOrderResolver? publicResolver = null,
        FakeBranchTableResolver? tableNames = null,
        FakeOrderCodLifecyclePort? cod = null,
        Microsoft.Extensions.Logging.ILogger<OrderService>? logger = null)
    {
        var tenantId = Guid.NewGuid();
        tenant.Id = tenantId;
        var store = stores.AddStore(tenantId, slug: Slug);
        lookup.AddStore(tenantId, store.StoreId, Slug, "Al Noor");
        var branch = stores.AddBranch(tenantId, store.StoreId, BranchCode, "Main Branch");
        lookup.AddBranch(Slug, branch.BranchId, BranchCode, "Main Branch");

        orderingSettings ??= new FakeBranchOrderingSettingsReader();
        membership ??= new FakeOrdersStaffMembershipChecker();
        var termsReader = new FakeStorePublishedOrderingTermsReader();
        var delivery = new FakeDeliveryService(orderingSettings, membership, time, actor);
        var service = Service(db, tenant, time, actor, stores, lookup, validator,
            availability, menuReader, permissions, tenantStatus, orderingSettings, membership, tableContexts,
            publicResolver, tableNames: tableNames, delivery: delivery, cod: cod, logger: logger, termsReader: termsReader);

        var burgerItemId = Guid.NewGuid();
        var friesItemId = Guid.NewGuid();
        var largeVariantId = Guid.NewGuid();
        var cheeseId = Guid.NewGuid();
        var colaId = Guid.NewGuid();
        menuReader.AddItem(burgerItemId, "Chicken Burger",
            variants: new[] { new CatalogPublishedVariantReadDto(largeVariantId, "Large") },
            modifiers: new[]
            {
                new CatalogPublishedModifierReadDto(cheeseId, "Extra Cheese", 80m),
                new CatalogPublishedModifierReadDto(colaId, "Cola", 60m)
            });
        menuReader.AddItem(friesItemId, "Fries");

        return new OrdersScenario(tenantId, store.StoreId, branch.BranchId, BranchCode,
            burgerItemId, friesItemId, largeVariantId, cheeseId, colaId, service, delivery, db, actor, cod, termsReader);
    }

    /// <summary>S-06: placement keys need ≥16 chars (entropy floor);
    /// short readable test keys are padded deterministically, so a test
    /// reusing the same literal still replays/conflicts against itself.</summary>
    public static string PadKey(string key)
        => key.Length >= 16 ? key : key.PadRight(16, '-');

    /// <summary>A valid staff-plane order: two burgers on the Takeaway type
    /// through the Staff channel, priced by the fake validator.</summary>
    public static CreateStaffOrderRequest StaffRequest(OrdersScenario s, string idempotencyKey,
        OrderChannel channel = OrderChannel.Staff, OrderType orderType = OrderType.Takeaway, int quantity = 2)
        => new(
            BranchId: s.BranchId,
            Channel: channel,
            OrderType: orderType,
            Lines: new[]
            {
                new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId, s.ColaId }, quantity)
            },
            CustomerName: "Walk-in Customer",
            CustomerPhone: "03001234567",
            IdempotencyKey: PadKey(idempotencyKey));

    /// <summary>A valid public-plane order against the scenario's slug/branch.</summary>
    public static PublicOrderRequest PublicRequest(OrdersScenario s, string idempotencyKey,
        decimal? expectedTotal = null, int quantity = 2)
        // D-09: ExpectedTotal is required on public placement; default to
        // the fake validator total (500/unit) unless a test states its own.
        => new(
            Lines: new[]
            {
                new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId, s.ColaId }, quantity)
            },
            CustomerName: "Guest Customer",
            CustomerPhone: "03007654321",
            OrderType: OrderType.Takeaway,
            IdempotencyKey: PadKey(idempotencyKey),
            ExpectedTotal: expectedTotal ?? 500m * quantity);

    // -- Lifecycle drivers: each drives the real transition surface so the
    // state a test starts from was reached through the rules it tests. -------

    public static async Task<OrderDetailDto> CreatePendingAsync(OrdersScenario s, string key)
    {
        var result = await s.Service.CreateStaffOrderAsync(StaffRequest(s, key));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    /// <summary>D-149: collect COD for a delivery order through the trusted
    /// facts reader (the Payments collect path's ledger leg), then re-read.</summary>
    public static async Task<OrderDetailDto> CollectCodAsync(OrdersScenario s, OrderDetailDto order)
    {
        var reader = new OrderPaymentFactsReader(s.Db);
        var outstanding = order.Total - (order.AmountPaid - order.AmountRefunded);
        var result = await reader.RecordCodCollectionAsync(
            s.TenantId, order.Id, s.Actor, outstanding, $"cod:{order.Id:N}", null);
        Assert.True(result.IsSuccess, result.Code);
        return (await s.Service.GetOrderAsync(order.Id)).Value!;
    }

    public static async Task<OrderDetailDto> TransitionAsync(OrdersScenario s, OrderDetailDto order,
        OrderStatus target, string? reason = null)
    {
        var result = await s.Service.TransitionAsync(order.Id,
            new OrderTransitionRequest(TargetStatus: target, Reason: reason, ExpectedConcurrencyStamp: order.ConcurrencyStamp));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    public static async Task<OrderDetailDto> CreateConfirmedAsync(OrdersScenario s, string key)
        => await TransitionAsync(s, await CreatePendingAsync(s, key), OrderStatus.Confirmed);

    public static async Task<OrderDetailDto> CreatePreparingAsync(OrdersScenario s, string key)
        => await TransitionAsync(s, await CreateConfirmedAsync(s, key), OrderStatus.Preparing);

    public static async Task<OrderDetailDto> CreateReadyAsync(OrdersScenario s, string key)
        => await TransitionAsync(s, await CreatePreparingAsync(s, key), OrderStatus.Ready);

    /// <summary>A Ready order whose takeaway fulfillment has been handed over —
    /// the only Ready state from which Completed is permitted (design §8).</summary>
    public static async Task<OrderDetailDto> CreateHandedOverAsync(OrdersScenario s, string key)
    {
        var ready = await CreateReadyAsync(s, key);
        var result = await s.Service.AdvanceFulfillmentAsync(ready.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.HandedOver, ExpectedConcurrencyStamp: ready.ConcurrencyStamp));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    public static async Task<OrderDetailDto> CreateCompletedAsync(OrdersScenario s, string key)
        => await TransitionAsync(s, await CreateHandedOverAsync(s, key), OrderStatus.Completed);
}
