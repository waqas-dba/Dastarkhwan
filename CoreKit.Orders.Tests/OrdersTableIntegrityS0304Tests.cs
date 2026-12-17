using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// S-03 + S-04 (storefront plan, Round 2 review O2): static-QR blast
/// radius and table-session integrity.
///  - join-only validate never reopens after staff close; a fresh
///    scan does;
///  - a location-verification branch opens only at placement, after
///    the verdict — validate alone starts nothing;
///  - new guest sittings are rate-capped per table; staff opening
///    is never capped;
///  - an empty guest sitting auto-expires after an hour, a sitting
///    with orders keeps the normal lifetime;
///  - anti-spam reserves before any sitting opens, so a throttled
///    burst leaves no phantom session;
///  - placement rotates the session version in its transaction, so
///    close/request-bill vs placement has exactly one winner and
///    never a live order on a Closed session;
///  - the public bill enforces the digital-menu leg.
/// Same harness shape as OrdersScanAndOrderTests.
/// </summary>
public sealed class OrdersTableIntegrityS0304Tests : IDisposable
{
    private const string Token = "integrity-table-token";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();
    private readonly FakeOrdersStaffMembershipChecker _membership = new();
    private readonly FakeTableContextResolver _tableContexts = new();
    private readonly Guid _tableId = Guid.NewGuid();

    public OrdersTableIntegrityS0304Tests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private void RegisterScan(OrdersScenario s, bool digitalMenuEnabled = true)
        => _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId,
            digitalMenuEnabled: digitalMenuEnabled);

    private void RegisterVerification(OrdersScenario s, string policy)
        => _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId,
            verification: new BranchDineInVerificationDto(s.BranchId,
                DineInVerificationAreaModes.Radius, policy,
                31.5204m, 74.3587m, 200, null, 100,
                DineInActivationModes.ScanAndOrder));

    private PublicDineInOrderRequest QrOrder(OrdersScenario s, string key,
        string? phone = null, DineInLocationDto? location = null, string? locationStatus = null)
        => new(Token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: null, CustomerPhone: phone,
            IdempotencyKey: OrdersSeed.PadKey(key), ExpectedTotal: 500m,
            Location: location, LocationStatus: locationStatus);

    private Task<int> SessionCountAsync()
        => _db.TableSessions.IgnoreQueryFilters().AsNoTracking().CountAsync();

    private async Task<Guid> LiveSessionIdAsync()
        => (await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == TableSessionStatus.Open
                || x.Status == TableSessionStatus.BillRequested)
            .SingleAsync()).Id;

    // ------------------------------------------------------------- S-03

    [Fact]
    public async Task Join_only_poll_never_reopens_after_staff_close_fresh_scan_does()
    {
        var s = Build();
        RegisterScan(s);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));
        var firstId = await LiveSessionIdAsync();

        var closed = await s.Service.CloseTableSessionAsync(firstId, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Code);

        // The guest page's poll (join-only) reports no live sitting
        // and creates nothing, however often it asks.
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: false));
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: false));
        Assert.Equal(1, await SessionCountAsync());

        // A new scan of the printed code starts a new sitting.
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));
        Assert.Equal(2, await SessionCountAsync());
        Assert.NotEqual(firstId, await LiveSessionIdAsync());
    }

    [Fact]
    public async Task Verification_branch_opens_only_at_placement_after_the_verdict()
    {
        var s = Build();
        RegisterVerification(s, DineInVerificationPolicies.Strict);

        // A photographed QR alone starts nothing, fresh scan or not.
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));
        Assert.Equal(0, await SessionCountAsync());

        // A refused verdict also opens nothing.
        var refused = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "strict-denied-1", locationStatus: "denied"));
        Assert.False(refused.IsSuccess);
        Assert.Equal(0, await SessionCountAsync());

        // The verified send opens the sitting and orders into it.
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "strict-inside-1",
            location: new DineInLocationDto(31.5204m, 74.3587m, 20m), locationStatus: "granted"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        Assert.Equal(1, await SessionCountAsync());
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: false));
    }

    [Fact]
    public async Task Guest_auto_open_is_rate_capped_per_table_staff_open_is_not()
    {
        var s = Build();
        RegisterScan(s);

        // Six new guest sittings in the window fit (the cap); each is
        // closed by staff, as a photographed-QR reopen loop would be.
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(TableSessionStatus.Open,
                await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));
            var closed = await s.Service.CloseTableSessionAsync(
                await LiveSessionIdAsync(), new CloseTableSessionRequest());
            Assert.True(closed.IsSuccess, closed.Failure?.Code);
        }

        // The seventh fresh scan creates nothing.
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));
        Assert.Equal(6, await SessionCountAsync());
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "capped-send-1"));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.table_not_open", placed.Failure!.Code);
        Assert.Equal(6, await SessionCountAsync());

        // Staff can always open the table by hand, and the guest
        // joins that sitting.
        var staff = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, _tableId));
        Assert.True(staff.IsSuccess, staff.Failure?.Code);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: false));
    }

    [Fact]
    public void Auto_open_cap_guard_releases_uncreated_sittings()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        var tenantId = Guid.NewGuid();
        var tableId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 6; i++)
        {
            Assert.True(guard.TryReserveTableAutoOpen(tenantId, tableId, now, out var lease));
            if (i == 0) lease.Release(); // lost the open race: slot freed
            else lease.Commit();
        }
        // Five committed + the released one freed: one more fits.
        Assert.True(guard.TryReserveTableAutoOpen(tenantId, tableId, now, out var last));
        last.Commit();
        Assert.False(guard.TryReserveTableAutoOpen(tenantId, tableId, now, out _));
        // Another table is its own bucket; the window slides.
        Assert.True(guard.TryReserveTableAutoOpen(tenantId, Guid.NewGuid(), now, out _));
        Assert.True(guard.TryReserveTableAutoOpen(tenantId, tableId, now.AddMinutes(61), out _));
    }

    [Fact]
    public async Task Empty_guest_sitting_expires_after_an_hour_sitting_with_orders_does_not()
    {
        var s = Build();
        RegisterScan(s);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));

        // 61 minutes with no order: the phantom sitting is gone on
        // the next touch and the table is free.
        _time.Now = _time.Now.AddMinutes(61);
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: false));
        var phantom = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Equal(TableSessionStatus.Cancelled, phantom.Status);
        Assert.Equal("Session expired.", phantom.CancelReason);

        // A sitting that ordered keeps the normal lifetime.
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "phantom-real-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        _time.Now = _time.Now.AddMinutes(61);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: false));
    }

    [Fact]
    public async Task Throttled_placement_opens_no_phantom_sitting()
    {
        var s = Build();
        RegisterScan(s);
        // Exhaust the phone leg on the website plane (5 / 15 min).
        for (var i = 0; i < 5; i++)
        {
            var ok = await s.Service.PlacePublicOrderAsync(
                OrdersSeed.Slug, OrdersSeed.BranchCode,
                OrdersSeed.PublicRequest(s, $"throttle-web-{i}"));
            Assert.True(ok.IsSuccess, ok.Failure?.Code);
        }

        // The same phone at the table is throttled BEFORE any sitting
        // opens — no phantom session is left behind.
        var refused = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "throttle-qr-1", phone: "03007654321"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.too_many_orders", refused.Failure!.Code);
        Assert.Equal(0, await SessionCountAsync());
    }

    // ------------------------------------------------------------- S-04

    [Fact]
    public async Task Placement_rotates_session_version_so_stale_close_loses_then_sees_the_order()
    {
        var s = Build();
        RegisterScan(s);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));
        var sessionId = await LiveSessionIdAsync();
        var stampBefore = (await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == sessionId)).ConcurrencyStamp;

        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "race-place-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        // The placement touched the session version in its own
        // transaction: a close carrying the pre-order stamp loses.
        var stampAfter = (await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == sessionId)).ConcurrencyStamp;
        Assert.NotEqual(stampBefore, stampAfter);
        var staleClose = await s.Service.CloseTableSessionAsync(sessionId,
            new CloseTableSessionRequest(ExpectedConcurrencyStamp: stampBefore));
        Assert.False(staleClose.IsSuccess);
        Assert.Equal("orders.concurrency_conflict", staleClose.Failure!.Code);

        // Reloaded, staff see the live unsettled order: close is
        // refused, never a live order stranded on a Closed session.
        var close = await s.Service.CloseTableSessionAsync(sessionId, new CloseTableSessionRequest());
        Assert.False(close.IsSuccess);
        Assert.Equal("orders.session_not_settled", close.Failure!.Code);
        var row = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == sessionId);
        Assert.Equal(TableSessionStatus.Open, row.Status);
    }

    [Fact]
    public async Task Close_wins_then_staff_add_refused_and_guest_order_lands_on_a_new_sitting()
    {
        var s = Build();
        RegisterScan(s);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));
        var closedId = await LiveSessionIdAsync();
        var closed = await s.Service.CloseTableSessionAsync(closedId, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Code);

        // Staff add to the Closed session is refused outright.
        var add = await s.Service.AddSessionOrderAsync(closedId,
            new CreateSessionOrderRequest(
                Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
                IdempotencyKey: OrdersSeed.PadKey("race-staff-add-1")));
        Assert.False(add.IsSuccess);
        Assert.Equal("orders.session_not_open", add.Failure!.Code);

        // A guest send after close (scan mode) opens a NEW sitting;
        // the Closed session carries no order, ever.
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "race-guest-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.NotEqual(closedId, order.TableSessionId);
        Assert.Equal(0, await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.TableSessionId == closedId));
    }

    [Fact]
    public async Task Request_bill_wins_then_guest_send_is_plain_table_not_open()
    {
        var s = Build();
        RegisterScan(s);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token, allowAutoOpen: true));
        var billed = await s.Service.RequestSessionBillAsync(await LiveSessionIdAsync());
        Assert.True(billed.IsSuccess, billed.Failure?.Code);

        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "race-billed-1"));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.table_not_open", placed.Failure!.Code);
        Assert.Equal(409, placed.Failure.HttpStatus);
        Assert.Equal(0, await _db.Orders.IgnoreQueryFilters().AsNoTracking().CountAsync());
        Assert.Equal(1, await SessionCountAsync());
    }

    [Fact]
    public async Task Public_bill_enforces_the_digital_menu_leg()
    {
        var s = Build();
        RegisterScan(s, digitalMenuEnabled: false);
        var staff = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, _tableId));
        Assert.True(staff.IsSuccess, staff.Failure?.Code);

        // Live session, valid token — but no digital-menu
        // entitlement: the identical oracle not-found, like
        // validate/menu/placement.
        var bill = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(Token));
        Assert.False(bill.IsSuccess);
        Assert.Equal("orders.not_found", bill.Failure!.Code);
        Assert.Equal(404, bill.Failure.HttpStatus);

        // With the entitlement the same bill answers.
        RegisterScan(s, digitalMenuEnabled: true);
        var entitled = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(Token));
        Assert.True(entitled.IsSuccess, entitled.Failure?.Code);
    }
}
