using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// E-01 + E-02 (storefront plan Round 2): scan-and-order is the branch
/// default — resolving a printed table QR auto-opens the session and
/// the guest orders with no staff action and no name/mobile demanded;
/// waiter_activation keeps the staff-first gate; auto-open never
/// bypasses the composed channel legs (entitled ∧ configured ∧ open,
/// modelled by the availability fake's single verdict); the S-02
/// per-session anti-spam cap still holds on a scan-opened sitting.
/// Same harness shape as OrdersDineInPlacementTests.
/// </summary>
public sealed class OrdersScanAndOrderTests : IDisposable
{
    private const string Token = "scan-table-token";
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

    public OrdersScanAndOrderTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private void RegisterScan(OrdersScenario s)
        => _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

    private void RegisterWaiter(OrdersScenario s)
        => _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId,
            verification: new BranchDineInVerificationDto(s.BranchId,
                DineInVerificationAreaModes.Disabled, DineInVerificationPolicies.QrOnly,
                null, null, null, null, 100, DineInActivationModes.WaiterActivation));

    private PublicDineInOrderRequest QrOrder(OrdersScenario s, string key,
        string? name = null, string? phone = null)
        => new(Token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: name, CustomerPhone: phone,
            IdempotencyKey: OrdersSeed.PadKey(key), ExpectedTotal: 500m);

    private Task<int> SessionCountAsync()
        => _db.TableSessions.IgnoreQueryFilters().AsNoTracking().CountAsync();

    private Task<int> OrderCountAsync()
        => _db.Orders.IgnoreQueryFilters().AsNoTracking().CountAsync();

    [Fact]
    public async Task Fresh_scan_auto_opens_and_guest_orders_with_no_staff_and_no_identity()
    {
        var s = Build();
        RegisterScan(s);

        // Resolve (validate) auto-opens; resolving again joins the
        // same sitting — never a second session.
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token));
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token));
        Assert.Equal(1, await SessionCountAsync());
        var session = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Null(session.OpenedByUserId); // guest-opened (opener kind)
        Assert.Null(session.CustomerName);
        Assert.Null(session.CustomerPhone);

        // First send with NO name and NO mobile succeeds (E-02).
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "scan-anon-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Equal(session.Id, order.TableSessionId);
        Assert.Equal("Table guest", order.CustomerName);
        Assert.Equal(string.Empty, order.CustomerPhone);
        Assert.Null(order.CustomerId);
        // No shared anonymous customer record was created.
        Assert.Equal(0, await _db.Customers.IgnoreQueryFilters().AsNoTracking().CountAsync());

        // Exact anonymous replay answers the same order, creates none.
        var replay = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "scan-anon-1"));
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(placed.Value!.OrderNumber, replay.Value!.OrderNumber);
        Assert.Equal(1, await OrderCountAsync());
    }

    [Fact]
    public async Task Placement_without_prior_resolve_opens_the_sitting_itself()
    {
        var s = Build();
        RegisterScan(s);
        // No validate first (page loaded while closed, branch opened
        // since): the first valid send opens the sitting. Name-only
        // and phone-only identity are both accepted (E-02).
        var nameOnly = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "scan-name-only", name: "Guest One"));
        Assert.True(nameOnly.IsSuccess, nameOnly.Failure?.Code);
        var phoneOnly = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "scan-phone-only", phone: "03007654321"));
        Assert.True(phoneOnly.IsSuccess, phoneOnly.Failure?.Code);
        Assert.Equal(1, await SessionCountAsync());
        Assert.Equal(2, await OrderCountAsync());
        // The phone-only order upserted a customer; the name-only did not.
        Assert.Equal(1, await _db.Customers.IgnoreQueryFilters().AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Supplied_but_invalid_phone_is_refused_and_opens_nothing()
    {
        var s = Build();
        RegisterScan(s);
        var refused = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "scan-bad-phone", phone: "123"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.not_found", refused.Failure!.Code);
        Assert.Equal(0, await OrderCountAsync());
        Assert.Equal(0, await SessionCountAsync());
    }

    [Fact]
    public async Task Waiter_mode_gates_until_staff_open_then_recheck_and_order_work()
    {
        var s = Build();
        RegisterWaiter(s);

        // Waiting-for-staff: resolve opens nothing, send is refused.
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync(Token));
        var early = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "waiter-early-1"));
        Assert.False(early.IsSuccess);
        Assert.Equal("orders.table_not_open", early.Failure!.Code);
        Assert.Equal(0, await SessionCountAsync());
        Assert.Equal(0, await OrderCountAsync());

        // Staff open; the guest's recheck now sees Open and the same
        // anonymous send succeeds (identity optional in both modes).
        var opened = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, _tableId));
        Assert.True(opened.IsSuccess, opened.Failure?.Code);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token));
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "waiter-after-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        Assert.Equal(opened.Value!.Id,
            (await _db.Orders.IgnoreQueryFilters().AsNoTracking().SingleAsync()).TableSessionId);
    }

    [Fact]
    public async Task Closed_or_ineligible_branch_refuses_auto_open()
    {
        var s = Build();
        RegisterScan(s);
        // Any of entitled/configured/open failing composes to this
        // one verdict — auto-open must not bypass it.
        _availability.Eligible = false;
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync(Token));
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "scan-closed-1"));
        Assert.False(placed.IsSuccess);
        // E-09: eligibility refusal passes through table-session placement
        // as channel_not_eligible; table_not_open remains the waiter-mode
        // refusal when the branch itself is eligible.
        Assert.Equal("orders.channel_not_eligible", placed.Failure!.Code);
        Assert.Equal(0, await SessionCountAsync());
        Assert.Equal(0, await OrderCountAsync());
        Assert.Contains(_availability.EligibilityCalls,
            c => c.Channel == BranchChannel.DineIn);

        // Branch opens: the next resolve auto-opens normally.
        _availability.Eligible = true;
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token));
        Assert.Equal(1, await SessionCountAsync());
    }

    [Fact]
    public async Task Bill_requested_sitting_is_not_replaced_by_a_scan()
    {
        var s = Build();
        RegisterScan(s);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token));
        var session = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        var billed = await s.Service.RequestSessionBillAsync(session.Id);
        Assert.True(billed.IsSuccess, billed.Failure?.Code);

        Assert.Equal(TableSessionStatus.BillRequested,
            await s.Service.GetPublicTableSessionStateAsync(Token));
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "scan-billed-1"));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.table_not_open", placed.Failure!.Code);
        Assert.Equal(1, await SessionCountAsync());
        Assert.Equal(0, await OrderCountAsync());
    }

    [Fact]
    public async Task Staff_can_add_a_round_to_an_anonymous_scan_table()
    {
        var s = Build();
        RegisterScan(s);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token));
        var session = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        var added = await s.Service.AddSessionOrderAsync(session.Id,
            new CreateSessionOrderRequest(
                Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
                IdempotencyKey: OrdersSeed.PadKey("scan-staff-add-1")));
        Assert.True(added.IsSuccess, added.Failure?.Code);
        Assert.Equal("Table guest", added.Value!.CustomerName);
    }

    [Fact]
    public void Anonymous_payload_omits_name_and_mobile_and_still_binds()
    {
        // The FE omits both fields for an anonymous send (E-02); the
        // hand-parsed endpoint body must bind them as null, never a
        // JsonException collapsing to the oracle 404.
        var request = JsonSerializer.Deserialize<PublicDineInOrderRequest>(
            "{\"token\":\"t\",\"lines\":[],\"idempotencyKey\":\"key-0123456789abcd\",\"expectedTotal\":500}",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(request);
        Assert.Null(request!.CustomerName);
        Assert.Null(request.CustomerPhone);
    }

    [Fact]
    public async Task Anti_spam_session_cap_still_holds_in_scan_mode()
    {
        var s = Build();
        RegisterScan(s);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token));

        // Anonymous rounds: the phone leg has nothing to bucket, so
        // the per-session cap (10 / 30 min) is the leg under test.
        for (var i = 0; i < 10; i++)
        {
            var ok = await s.Service.PlacePublicDineInOrderAsync(
                QrOrder(s, $"scan-spam-round-{i}"));
            Assert.True(ok.IsSuccess, $"round {i}: {ok.Failure?.Code}");
        }
        var refused = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "scan-spam-over-1"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.too_many_orders", refused.Failure!.Code);
        Assert.Equal(429, refused.Failure.HttpStatus);
        Assert.Equal(10, await OrderCountAsync());
        Assert.Equal(1, await SessionCountAsync());
    }

    [Fact]
    public async Task Paused_table_refuses_new_guest_orders_and_sittings_but_session_bill_and_staff_are_unaffected()
    {
        var s = Build();
        RegisterScan(s);
        // A sitting with a placed order exists before the pause.
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "pause-before-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        Assert.Equal(1, await SessionCountAsync());
        var session = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking().SingleAsync();

        // Staff pause the table (context now carries OrderingPaused).
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId,
            orderingPaused: true);

        // New guest order refused with the plain paused words; nothing
        // created. Exact replay of the already-placed order still
        // returns it (not a new order).
        var refused = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "pause-after-1"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.table_ordering_paused", refused.Failure!.Code);
        Assert.Equal("Ordering is paused at this table. Please ask your waiter.",
            refused.Failure.Message);
        Assert.Equal(409, refused.Failure.HttpStatus);
        Assert.Equal(1, await OrderCountAsync());
        var replay = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "pause-before-1"));
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(placed.Value!.OrderNumber, replay.Value!.OrderNumber);
        Assert.Equal(1, await OrderCountAsync());

        // Existing session + bill unaffected; validate state reports
        // the live sitting and creates no new one.
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token));
        Assert.Equal(1, await SessionCountAsync());
        var bill = await s.Service.GetPublicTableSessionBillAsync(
            new PublicTableBillRequest(Token));
        Assert.True(bill.IsSuccess, bill.Failure?.Code);
        Assert.Single(bill.Value!.Orders);

        // Staff manual order into the session still works while paused.
        var staffOrder = await s.Service.AddSessionOrderAsync(session.Id,
            new CreateSessionOrderRequest(
                new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
                IdempotencyKey: OrdersSeed.PadKey("pause-staff-1")));
        Assert.True(staffOrder.IsSuccess, staffOrder.Failure?.Code);
        Assert.Equal(2, await OrderCountAsync());

        // Resume: guest ordering works again into the same sitting.
        RegisterScan(s);
        var resumed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "pause-resumed-1"));
        Assert.True(resumed.IsSuccess, resumed.Failure?.Code);
        Assert.Equal(1, await SessionCountAsync());
        Assert.Equal(3, await OrderCountAsync());
    }

    [Fact]
    public async Task Paused_table_with_no_sitting_creates_none_on_scan_or_send()
    {
        var s = Build();
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId,
            orderingPaused: true);

        // Fresh scan: no auto-open while paused.
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync(Token));
        Assert.Equal(0, await SessionCountAsync());
        // Send: plain paused refusal, still no sitting/order.
        var refused = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "pause-none-1"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.table_ordering_paused", refused.Failure!.Code);
        Assert.Equal(0, await SessionCountAsync());
        Assert.Equal(0, await OrderCountAsync());
    }
}
