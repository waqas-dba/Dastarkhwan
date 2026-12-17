using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Dine-in session-order discounts (D-124, B-04): the staff session-add
/// request carries the same optional discount triplet as generic staff
/// placement (D-118) and flows through the SAME discount guard/snapshot
/// code — including the B-03 approval tier — while the customer QR request
/// carries no discount fields at all, so a QR order is never discounted.
/// The discount is per session-order, not per session: the running bill
/// sums each order's own snapshot. Same harness shape as
/// OrdersTableSessionTests. The fake validator prices one scenario line
/// (quantity 1) at a subtotal of exactly 500.
/// </summary>
public sealed class OrdersSessionDiscountTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();
    private readonly FakeOrdersStaffMembershipChecker _membership = new();
    private readonly FakeTableContextResolver _tableContexts = new();
    private readonly Guid _tableId = Guid.NewGuid();
    private const string QrToken = "qr-token-for-table-1";

    public OrdersSessionDiscountTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker? permissions = null) => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        permissions ?? new FakeOrdersPermissionChecker(allowAll: true), _tenantStatus, _settings,
        _membership, _tableContexts);

    private async Task<TableSessionDto> OpenAsync(OrdersScenario s)
    {
        var result = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    private static CreateSessionOrderRequest SessionOrder(OrdersScenario s, string key,
        OrderDiscountType type = OrderDiscountType.None, decimal? value = null, string? reason = null)
        => new(
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            IdempotencyKey: OrdersSeed.PadKey(key),
            DiscountType: type, DiscountValue: value, DiscountReason: reason);

    [Fact]
    public async Task A_staff_session_add_with_a_valid_discount_snapshots_it_and_the_bill_sums_it()
    {
        var s = Build();
        var session = await OpenAsync(s);

        var result = await s.Service.AddSessionOrderAsync(session.Id,
            SessionOrder(s, "sd-1", OrderDiscountType.Percent, 10m, "Family regulars"));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var order = result.Value!;
        Assert.Equal(500m, order.Subtotal);
        Assert.Equal(OrderDiscountType.Percent, order.DiscountType);
        Assert.Equal(50m, order.DiscountAmount);
        Assert.Equal("Family regulars", order.DiscountReason);
        Assert.Equal(450m, order.Total);

        // The running bill sums the order's own snapshot (per-order, not
        // per-session): a second, undiscounted add leaves the discount
        // total at the first order's 50.
        var plain = await s.Service.AddSessionOrderAsync(session.Id, SessionOrder(s, "sd-2"));
        Assert.True(plain.IsSuccess, plain.Failure?.Code);
        var detail = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        Assert.Equal(50m, detail.Value!.Bill.DiscountAmount);
        Assert.Equal(950m, detail.Value.Bill.Total);
    }

    [Fact]
    public async Task A_staff_session_add_with_an_invalid_discount_is_a_validation_failure()
    {
        var s = Build();
        var session = await OpenAsync(s);

        // A discount without its required reason fails the shared D-118
        // shape validation in the creation funnel.
        var noReason = await s.Service.AddSessionOrderAsync(session.Id,
            SessionOrder(s, "sd-bad-1", OrderDiscountType.Percent, 10m, null));
        Assert.False(noReason.IsSuccess);
        Assert.Equal("orders.validation", noReason.Failure!.Code);

        // A percent above 100 fails the same way.
        var over = await s.Service.AddSessionOrderAsync(session.Id,
            SessionOrder(s, "sd-bad-2", OrderDiscountType.Percent, 150m, "Too much"));
        Assert.False(over.IsSuccess);
        Assert.Equal("orders.validation", over.Failure!.Code);

        Assert.Equal(0, await _db.Orders.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task A_staff_session_add_discount_without_orders_discount_is_forbidden()
    {
        // The caller may create and view but holds no orders.discount:
        // the session add fresh-checks it exactly as generic placement.
        var checker = new FakeOrdersPermissionChecker(allowAll: false,
            OrdersPermissionNames.Create, OrdersPermissionNames.View, OrdersPermissionNames.Update);
        var s = Build(checker);
        var session = await OpenAsync(s);

        var result = await s.Service.AddSessionOrderAsync(session.Id,
            SessionOrder(s, "sd-denied", OrderDiscountType.Percent, 10m, "Family regulars"));
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Contains(OrdersPermissionNames.Discount, checker.FreshChecks);
        Assert.Equal(0, await _db.Orders.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task The_approval_tier_applies_to_session_adds_through_the_shared_guard()
    {
        _settings.DiscountApprovalThresholdPercent = 20m;
        // orders.discount held, discounts.approve NOT held.
        var checker = new FakeOrdersPermissionChecker(allowAll: false,
            OrdersPermissionNames.Create, OrdersPermissionNames.View, OrdersPermissionNames.Update,
            OrdersPermissionNames.Discount);
        var s = Build(checker);
        var session = await OpenAsync(s);

        var result = await s.Service.AddSessionOrderAsync(session.Id,
            SessionOrder(s, "sd-tier", OrderDiscountType.Percent, 30m, "Big family discount"));
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.discount_approval_required", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Equal(0, await _db.Orders.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task A_qr_session_add_is_never_discounted()
    {
        var s = Build();
        var session = await OpenAsync(s);
        _tableContexts.AddTable(QrToken, s.TenantId, s.StoreId, s.BranchId, _tableId);

        // The QR request type carries no discount fields at all (the
        // D-118 rule, B-04): a customer placement can only ever produce
        // an undiscounted order.
        var placed = await s.Service.PlacePublicDineInOrderAsync(new PublicDineInOrderRequest(
            QrToken,
            new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            "Guest", "03001234567", "sd-qr-1----------", ExpectedTotal: 500m));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var order = Assert.Single(await _db.Orders.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(session.Id, order.TableSessionId);
        Assert.Equal(OrderDiscountType.None, order.DiscountType);
        Assert.Equal(0m, order.DiscountAmount);
        Assert.False(order.DiscountApprovalExercised);
    }

    /// <summary>Audit F-02 (D-153): the session-add discount guard was
    /// any-branch — orders.create in the session's branch plus
    /// orders.discount only in ANOTHER branch could discount here.
    /// Generic placement requires the discount grant in the order's
    /// exact branch; the session add now mirrors it. A tenant-scope
    /// discount grant still passes.</summary>
    [Fact]
    public async Task A_session_discount_requires_the_grant_in_the_session_branch()
    {
        var s = Build();
        var session = await OpenAsync(s);
        var otherBranchId = Guid.NewGuid();

        // Branch-scoped caller: create in the session branch, discount
        // only in the other branch. The tenant checker grants nothing,
        // so admission is entirely through the branch guard.
        var branchScoped = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, new FakeOrdersPermissionChecker(),
            _tenantStatus, _settings, _membership, _tableContexts,
            branchGuard: new FakeBranchAccessGuard()
                .GrantBranch(OrdersPermissionNames.Create, s.BranchId)
                .GrantBranch(OrdersPermissionNames.Discount, otherBranchId));

        var denied = await branchScoped.AddSessionOrderAsync(session.Id,
            SessionOrder(s, "sd-branch-denied", OrderDiscountType.Percent, 10m, "Family regulars"));
        Assert.False(denied.IsSuccess);
        Assert.Equal("orders.forbidden", denied.Failure!.Code);
        Assert.Equal(403, denied.Failure.HttpStatus);
        Assert.Equal(0, await _db.Orders.IgnoreQueryFilters().CountAsync());

        // The same caller may still add an undiscounted order — only
        // the discount leg is branch-exact.
        var plain = await branchScoped.AddSessionOrderAsync(session.Id,
            SessionOrder(s, "sd-branch-plain"));
        Assert.True(plain.IsSuccess, plain.Failure?.Code);
        Assert.Equal(0m, plain.Value!.DiscountAmount);

        // A tenant-scope discount holder (create still branch-scoped)
        // discounts in the session branch as before.
        var tenantHolder = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, new FakeOrdersPermissionChecker(),
            _tenantStatus, _settings, _membership, _tableContexts,
            branchGuard: new FakeBranchAccessGuard()
                .GrantBranch(OrdersPermissionNames.Create, s.BranchId)
                .GrantTenant(OrdersPermissionNames.Discount));
        var allowed = await tenantHolder.AddSessionOrderAsync(session.Id,
            SessionOrder(s, "sd-tenant-ok", OrderDiscountType.Percent, 10m, "Family regulars"));
        Assert.True(allowed.IsSuccess, allowed.Failure?.Code);
        Assert.Equal(50m, allowed.Value!.DiscountAmount);
    }
}
