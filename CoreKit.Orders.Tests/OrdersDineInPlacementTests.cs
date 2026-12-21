using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Dine-in placement (D-121, F5): the eligibility legs for a dine-in order
/// (single-channel — ordering.dine_in entitlement ∧ branch DineIn flag ∧
/// open, composed by Store's availability verdict, plus Catalog item
/// DineIn applicability) and the customer QR path, which resolves the table
/// through Store's ITableContextResolver and can only ADD to an already
/// staff-opened session in waiter-activation mode (E-01; scan-and-order
/// auto-open is pinned in OrdersScanAndOrderTests). Every QR
/// failure is the identical orders.not_found. WalkIn behaviour is pinned
/// unchanged (the D-115/N-07 regression guard for the comment rewrite).
/// Same harness shape as OrdersTableSessionTests.
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class OrdersDineInPlacementTests : IDisposable
{
    private const string Token = "table-token-1";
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
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();
    private readonly FakeOrdersStaffMembershipChecker _membership = new();
    private readonly FakeTableContextResolver _tableContexts = new();
    private readonly FakeBranchTableResolver _tableNames = new();
    private readonly Guid _tableId = Guid.NewGuid();

    public OrdersDineInPlacementTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings, _membership, _tableContexts,
        tableNames: _tableNames);

    private async Task<TableSessionDto> OpenAsync(OrdersScenario s)
    {
        var result = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    private static CreateSessionOrderRequest SessionOrder(OrdersScenario s, string key)
        => new(
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            IdempotencyKey: OrdersSeed.PadKey(key));

    private PublicDineInOrderRequest QrOrder(OrdersScenario s, string key, string token = Token,
        decimal? expectedTotal = null)
        => new(token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest", CustomerPhone: "03007654321",
            IdempotencyKey: OrdersSeed.PadKey(key), ExpectedTotal: expectedTotal ?? 500m);

    // -- Eligibility legs (staff session-add path surfaces the house code) --

    [Fact]
    public async Task DineInLegs_NotEntitledConfiguredOrOpen_FailChannelNotEligible()
    {
        var s = Build();
        var session = await OpenAsync(s);
        // The fake composes all legs into one verdict; turning it off models
        // any of entitled/configured/open failing — Orders may act only on
        // the AND, which is exactly the leg structure under test.
        _availability.Eligible = false;
        var add = await s.Service.AddSessionOrderAsync(session.Id, SessionOrder(s, "legs-1"));
        Assert.False(add.IsSuccess);
        Assert.Equal("orders.channel_not_in_plan", add.Failure!.Code);
        Assert.Equal(409, add.Failure.HttpStatus);
        Assert.Contains(_availability.EligibilityCalls, c => c.Channel == BranchChannel.DineIn);
    }

    [Fact]
    public async Task DineInLegs_ItemNotDineInApplicable_PassesThroughCatalogFailure()
    {
        var s = Build();
        var session = await OpenAsync(s);
        _validator.FailChannels.Add(CatalogChannel.DineIn);
        var add = await s.Service.AddSessionOrderAsync(session.Id, SessionOrder(s, "legs-2"));
        Assert.False(add.IsSuccess);
        Assert.Equal("catalog.channel_not_offered", add.Failure!.Code);
        Assert.Contains(_validator.Requests, r => r.Channel == CatalogChannel.DineIn);
    }

    // -- Customer QR path ----------------------------------------------------

    [Fact]
    public async Task QrOrder_JoinsTheStaffOpenedSession()
    {
        var s = Build();
        var session = await OpenAsync(s);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var detail = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        var line = Assert.Single(detail.Value!.Bill.Orders);
        var order = await s.Service.GetOrderAsync(line.OrderId);
        Assert.True(order.IsSuccess, order.Failure?.Code);
        Assert.Equal(OrderChannel.Website, order.Value!.Channel);
        Assert.Equal(OrderType.DineIn, order.Value.OrderType);
        Assert.Equal(session.Id, order.Value.TableSessionId);
        Assert.Equal(_tableId, order.Value.TableId);
    }

    [Fact]
    public async Task QrOrder_RequiresCurrentTermsAcceptanceAndSnapshotsIt()
    {
        var s = Build();
        var session = await OpenAsync(s);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);
        const string hash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        s.OrderingTerms!.Current = new PublishedCustomerPolicyDto(Guid.NewGuid(),
            CustomerPolicyKind.OrderingTerms, 1, "Table orders are paid in cash.", hash, _time.Now.UtcDateTime);

        // Consent parity with the public plane: no hash at all means the
        // terms appeared/changed since checkout started
        // (orders.terms_changed); the current hash without acceptance
        // means the guest saw them but did not agree
        // (orders.terms_acceptance_required).
        var unseen = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-terms-unseen"));
        Assert.False(unseen.IsSuccess);
        Assert.Equal("orders.terms_changed", unseen.Failure!.Code);

        var missing = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-terms-no") with
        { AcceptedTermsContentSha256 = hash });
        Assert.False(missing.IsSuccess);
        Assert.Equal("orders.terms_acceptance_required", missing.Failure!.Code);

        // Stale consent: agreed, but to a superseded text (wrong hash)
        // — 409 terms_changed, and still nothing is created.
        var stale = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-terms-stale") with
        { AcceptOrderingTerms = true, AcceptedTermsContentSha256 = new string('d', 64) });
        Assert.False(stale.IsSuccess);
        Assert.Equal("orders.terms_changed", stale.Failure!.Code);
        Assert.Equal(409, stale.Failure.HttpStatus);
        Assert.Empty((await s.Service.GetTableSessionAsync(session.Id)).Value!.Bill.Orders);

        var accepted = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-terms-yes") with
        { AcceptOrderingTerms = true, AcceptedTermsContentSha256 = hash });
        Assert.True(accepted.IsSuccess, accepted.Failure?.Code);
        var row = await _db.Orders.SingleAsync();
        Assert.Equal(s.OrderingTerms.Current.VersionId, row.AcceptedOrderingTermsVersionId);
        Assert.Equal(1, row.AcceptedOrderingTermsVersion);
        Assert.Equal(hash, row.AcceptedOrderingTermsContentSha256);
        Assert.Equal("Table orders are paid in cash.", row.AcceptedOrderingTermsContent);
        Assert.NotNull(row.AcceptedOrderingTermsAtUtc);
    }

    [Fact]
    public async Task QrOrder_NoPublishedTerms_PlacesWithoutConsentAndSnapshotsNothing()
    {
        var s = Build();
        await OpenAsync(s);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);
        // s.OrderingTerms.Current stays null: no published terms, so no
        // consent is demanded and no snapshot is invented.
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-terms-none"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var row = await _db.Orders.SingleAsync();
        Assert.Null(row.AcceptedOrderingTermsVersionId);
        Assert.Null(row.AcceptedOrderingTermsVersion);
        Assert.Null(row.AcceptedOrderingTermsContentSha256);
        Assert.Null(row.AcceptedOrderingTermsContent);
        Assert.Null(row.AcceptedOrderingTermsAtUtc);
    }

    [Fact]
    public async Task StaffWalkInAndSessionOrders_NeverSnapshotCustomerConsent()
    {
        // Sibling sweep (table/QR terms consent): staff-plane placement
        // carries NO customer-consent fields at all — neither the
        // generic staff/walk-in request nor the staff session-add — so
        // even with terms published, staff orders snapshot no fake
        // consent. Consent exists only on the customer planes
        // (PublicOrderRequest / PublicDineInOrderRequest).
        Assert.Null(typeof(CreateStaffOrderRequest).GetProperty("AcceptOrderingTerms"));
        Assert.Null(typeof(CreateStaffOrderRequest).GetProperty("AcceptedTermsContentSha256"));
        Assert.Null(typeof(CreateSessionOrderRequest).GetProperty("AcceptOrderingTerms"));
        Assert.Null(typeof(CreateSessionOrderRequest).GetProperty("AcceptedTermsContentSha256"));

        var s = Build();
        var session = await OpenAsync(s);
        s.OrderingTerms!.Current = new PublishedCustomerPolicyDto(Guid.NewGuid(),
            CustomerPolicyKind.OrderingTerms, 1, "Table orders are paid in cash.",
            new string('c', 64), _time.Now.UtcDateTime);

        var staff = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "staff-terms-1"));
        Assert.True(staff.IsSuccess, staff.Failure?.Code);
        var walkIn = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "staff-terms-2", orderType: OrderType.WalkIn));
        Assert.True(walkIn.IsSuccess, walkIn.Failure?.Code);
        var sessionAdd = await s.Service.AddSessionOrderAsync(session.Id, SessionOrder(s, "staff-terms-3"));
        Assert.True(sessionAdd.IsSuccess, sessionAdd.Failure?.Code);

        var rows = await _db.Orders.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Null(row.AcceptedOrderingTermsVersionId);
            Assert.Null(row.AcceptedOrderingTermsVersion);
            Assert.Null(row.AcceptedOrderingTermsContentSha256);
            Assert.Null(row.AcceptedOrderingTermsContent);
            Assert.Null(row.AcceptedOrderingTermsAtUtc);
        });
    }

    [Fact]
    public async Task QrOrder_NoOpenSession_FailsTableNotOpen()
    {
        var s = Build();
        // Waiter-activation branch (E-01): nobody opened a session, so
        // the guest cannot send yet — S-04 orders.table_not_open (the
        // token resolved; validate already showed the waiting state).
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId,
            verification: new BranchDineInVerificationDto(s.BranchId,
                DineInVerificationAreaModes.Disabled, DineInVerificationPolicies.QrOnly,
                null, null, null, null, 100, DineInActivationModes.WaiterActivation));
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-2"));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.table_not_open", placed.Failure!.Code);
        Assert.Equal(409, placed.Failure.HttpStatus);
    }

    [Fact]
    public async Task QrOrder_BadTokenIsOracleFree_BillRequestedIsTableNotOpen()
    {
        var s = Build();
        var session = await OpenAsync(s);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

        var badToken = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-3a", token: "nope"));
        var unknownTable = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "qr-3b", token: "other-token"));
        // Waiter mode for the other table: no staff-opened session
        // there, so its scan cannot order (scan mode would auto-open).
        _tableContexts.AddTable("other-token", s.TenantId, s.StoreId, s.BranchId, Guid.NewGuid(),
            verification: new BranchDineInVerificationDto(s.BranchId,
                DineInVerificationAreaModes.Disabled, DineInVerificationPolicies.QrOnly,
                null, null, null, null, 100, DineInActivationModes.WaiterActivation));
        unknownTable = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "qr-3c", token: "other-token"));

        var billed = await s.Service.RequestSessionBillAsync(session.Id);
        Assert.True(billed.IsSuccess, billed.Failure?.Code);
        var billRequested = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-3d"));

        // Token failures stay the identical oracle not-found; the
        // resolved-token session-state refusals (waiter table not
        // opened, bill requested) answer S-04 orders.table_not_open.
        foreach (var failure in new[] { badToken })
        {
            Assert.False(failure.IsSuccess);
            Assert.Equal("orders.not_found", failure.Failure!.Code);
            Assert.Equal(404, failure.Failure.HttpStatus);
        }
        foreach (var failure in new[] { unknownTable, billRequested })
        {
            Assert.False(failure.IsSuccess);
            Assert.Equal("orders.table_not_open", failure.Failure!.Code);
            Assert.Equal(409, failure.Failure.HttpStatus);
            Assert.Equal(unknownTable.Failure!.Message, failure.Failure.Message);
        }
    }

    [Fact]
    public async Task QrOrder_SessionFlipsToBillRequestedDuringPlacement_TableNotOpenAndCreatesNoOrder()
    {
        // D-121 review fix-up (L-1): the same race on the QR plane — the
        // session is Open when the QR path pre-checks it, then a request-bill
        // commits mid-placement (validator hook, as in the staff-plane pin).
        // CreateOrderAsync's serialized in-transaction revalidation
        // answers orders.session_not_open, and the QR caller maps it
        // to the plain S-04 orders.table_not_open (the token had
        // resolved; validate already showed the state) — and no
        // order is created.
        var s = Build();
        var session = await OpenAsync(s);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);
        _validator.OnValidate = () =>
        {
            var row = _db.TableSessions.IgnoreQueryFilters().First(x => x.Id == session.Id);
            row.Status = CoreKit.Orders.Contracts.TableSessionStatus.BillRequested;
            _db.SaveChanges();
            _db.ChangeTracker.Clear();
        };
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-race-1"));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.table_not_open", placed.Failure!.Code);
        Assert.Equal(409, placed.Failure.HttpStatus);
        var orders = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TableSessionId == session.Id).ToListAsync();
        Assert.Empty(orders);
    }

    [Fact]
    public async Task QrOrder_ExpectedTotalMismatch_PassesThroughPriceChanged()
    {
        var s = Build();
        await OpenAsync(s);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-4", expectedTotal: 1m));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.price_changed", placed.Failure!.Code);
    }

    [Fact]
    public async Task DineInOrder_CompletesViaHandedOver()
    {
        var s = Build();
        var session = await OpenAsync(s);
        var add = await s.Service.AddSessionOrderAsync(session.Id, SessionOrder(s, "complete-1"));
        Assert.True(add.IsSuccess, add.Failure?.Code);
        var order = add.Value!;
        Assert.Equal(FulfillmentStatus.AwaitingPickup, order.FulfillmentStatus);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Preparing);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Ready);
        var handed = await s.Service.AdvanceFulfillmentAsync(order.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.HandedOver, ExpectedConcurrencyStamp: order.ConcurrencyStamp));
        Assert.True(handed.IsSuccess, handed.Failure?.Code);
        var completed = await OrdersSeed.TransitionAsync(s, handed.Value!, OrderStatus.Completed);
        Assert.Equal(OrderStatus.Completed, completed.Status);
    }

    [Fact]
    public async Task WalkInBehaviour_IsUnchangedByTheDineInAppend()
    {
        // Regression pin (D-115/N-07): WalkIn still maps to the Takeaway
        // legs and the AwaitingPickup → HandedOver shape — the D-121
        // BranchChannelFor rewrite must not have moved it.
        var s = Build();
        var order = await OrdersSeed.CreatePendingAsync(s, "walkin-1");
        Assert.Equal(OrderType.Takeaway, order.OrderType);
        var walkIn = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "walkin-2", orderType: OrderType.WalkIn));
        Assert.True(walkIn.IsSuccess, walkIn.Failure?.Code);
        Assert.Equal(FulfillmentStatus.AwaitingPickup, walkIn.Value!.FulfillmentStatus);
        Assert.Contains(_availability.EligibilityCalls, c => c.Channel == BranchChannel.Takeaway);
        Assert.DoesNotContain(_availability.EligibilityCalls, c => c.Channel == BranchChannel.DineIn);
    }

    // -- Trusted table context on the public receipt (public-ordering
    //    program): the WhatsApp handoff names the table from server
    //    data only, behind the same phone-and-token gate (S-01) as
    //    every public read. --

    [Fact]
    public async Task PublicReceipt_DineInOrder_CarriesTheServerResolvedTableName()
    {
        var s = Build();
        await OpenAsync(s);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);
        _tableNames.AddTable(s.TenantId, s.BranchId, _tableId, "5");

        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-table-name"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        // Snapshot-first (2026-12-16): the QR placement snapshots the
        // table name from the server-resolved token context ("Table 1",
        // the fake's registered name); the live resolver name ("5"
        // above, as if renamed after placement) must NOT rewrite the
        // receipt. Clear the call log so the assertion pins the
        // receipt path: no live resolution happens at all.
        _tableNames.Calls.Clear();
        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.Value!.OrderNumber, "03007654321", placed.Value.AccessToken);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal(OrderType.DineIn, receipt.Value!.OrderType);
        Assert.Equal("Table 1", receipt.Value.TableName);
        Assert.Empty(_tableNames.Calls);
    }

    [Fact]
    public async Task PublicReceipt_DineInOrder_WrongPhone_StillOracleFreeNotFound()
    {
        var s = Build();
        await OpenAsync(s);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);
        _tableNames.AddTable(s.TenantId, s.BranchId, _tableId, "5");

        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "qr-table-oracle"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        // Audit D-01: opening the session legitimately resolved the table;
        // clear the log so the assertion below pins the receipt path only.
        _tableNames.Calls.Clear();

        // Correct token, wrong phone: the phone second check still
        // refuses, oracle-free (S-01).
        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.Value!.OrderNumber, "03009998888", placed.Value.AccessToken);
        Assert.False(receipt.IsSuccess);
        Assert.Equal("orders.not_found", receipt.Failure!.Code);
        Assert.Equal(404, receipt.Failure.HttpStatus);
        // The credential gate answers before any table-name resolution: a
        // wrong-phone probe never even reaches the Store resolver.
        Assert.Empty(_tableNames.Calls);
    }

    [Fact]
    public async Task PublicReceipt_TakeawayOrder_HasNoTableName()
    {
        var s = Build();
        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, "takeaway-no-table"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.Value!.OrderNumber, "03007654321", placed.Value.AccessToken);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal(OrderType.Takeaway, receipt.Value!.OrderType);
        Assert.Null(receipt.Value.TableName);
    }
}
