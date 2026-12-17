using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>Dine-in verification at QR placement + table snapshots
/// (table ordering, 2026-12-16): check/strict/qr_only outcomes
/// snapshotted on the order (never raw coordinates), distinct 403
/// codes only after token + session validate, table/section names
/// frozen as sold, and idempotent replay surviving session close.
/// COMPILE-VERIFIED ONLY in the sandbox (no dotnet); first executed
/// verdict is CI.</summary>
public sealed class OrdersDineInVerificationTests : IDisposable
{
    private const string Token = "table-token-verify";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero) };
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

    public OrdersDineInVerificationTests()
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

    private static BranchDineInVerificationDto Config(string policy) => new(
        Guid.NewGuid(), DineInVerificationAreaModes.Radius, policy,
        31.5204m, 74.3587m, 200, null, 100);

    private async Task<TableSessionDto> OpenAsync(OrdersScenario s, string? policy = null)
    {
        _tableNames.AddTable(s.TenantId, s.BranchId, _tableId, "Window 2");
        var result = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId,
            verification: policy is null ? null : Config(policy),
            tableName: "Window 2", sectionName: "Family Hall");
        return result.Value!;
    }

    private PublicDineInOrderRequest QrOrder(OrdersScenario s, string key,
        DineInLocationDto? location = null, string? locationStatus = null)
        => new(Token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest", CustomerPhone: "03007654321",
            IdempotencyKey: key, ExpectedTotal: 500m,
            Location: location, LocationStatus: locationStatus);

    private async Task<Order> OnlyOrderAsync()
        => await _db.Orders.IgnoreQueryFilters().AsNoTracking().SingleAsync();

    [Fact]
    public async Task Check_verified_inside_snapshots_outcome_and_table_names()
    {
        var s = Build();
        var session = await OpenAsync(s, DineInVerificationPolicies.Check);
        Assert.Equal("Window 2", session.TableName);

        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "verify-dinein-key-1",
            new DineInLocationDto(31.5204m, 74.3587m, 20m), "granted"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var order = await OnlyOrderAsync();
        Assert.Equal(DineInVerificationOutcomes.Verified, order.DineInVerificationOutcome);
        Assert.Equal(DineInVerificationPolicies.Check, order.DineInVerificationPolicy);
        Assert.Equal(20, order.DineInAccuracyMeters);
        Assert.NotNull(order.DineInVerifiedAtUtc);
        Assert.Equal("Window 2", order.TableNameSnapshot);
        Assert.Equal("Family Hall", order.SectionNameSnapshot);

        var detail = await s.Service.GetOrderAsync(order.Id);
        Assert.Equal("Window 2", detail.Value!.TableName);
        Assert.Equal(DineInVerificationOutcomes.Verified, detail.Value.DineInVerificationOutcome);
    }

    [Fact]
    public async Task Check_denied_orders_with_outcome_recorded_outside_is_refused()
    {
        var s = Build();
        await OpenAsync(s, DineInVerificationPolicies.Check);

        var denied = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "verify-dinein-key-2", locationStatus: "denied"));
        Assert.True(denied.IsSuccess, denied.Failure?.Code);
        Assert.Equal(DineInVerificationOutcomes.Denied,
            (await OnlyOrderAsync()).DineInVerificationOutcome);

        var outside = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "verify-dinein-key-3",
            new DineInLocationDto(31.5304m, 74.3587m, 20m), "granted"));
        Assert.False(outside.IsSuccess);
        Assert.Equal(DineInVerificationEvaluator.OutsideAreaCode, outside.Failure!.Code);
        Assert.Equal(403, outside.Failure.HttpStatus);
        Assert.Equal(1, await _db.Orders.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Strict_requires_a_verified_fix_with_distinct_codes()
    {
        var s = Build();
        await OpenAsync(s, DineInVerificationPolicies.Strict);

        var denied = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "verify-dinein-key-4", locationStatus: "denied"));
        Assert.Equal(DineInVerificationEvaluator.LocationRequiredCode, denied.Failure!.Code);
        Assert.Equal(403, denied.Failure.HttpStatus);

        var uncertain = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "verify-dinein-key-5",
            new DineInLocationDto(31.5222m, 74.3587m, 50m), "granted"));
        Assert.Equal(DineInVerificationEvaluator.AccuracyTooLowCode, uncertain.Failure!.Code);

        var verified = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "verify-dinein-key-6",
            new DineInLocationDto(31.5204m, 74.3587m, 20m), "granted"));
        Assert.True(verified.IsSuccess, verified.Failure?.Code);
        Assert.Equal(DineInVerificationOutcomes.Verified,
            (await OnlyOrderAsync()).DineInVerificationOutcome);
    }

    [Fact]
    public async Task Qr_only_and_staff_orders_snapshot_not_required()
    {
        var s = Build();
        var session = await OpenAsync(s); // no verification configured

        var qr = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "verify-dinein-key-7"));
        Assert.True(qr.IsSuccess, qr.Failure?.Code);
        var qrOrder = await OnlyOrderAsync();
        Assert.Equal(DineInVerificationOutcomes.NotRequired, qrOrder.DineInVerificationOutcome);
        Assert.Equal(DineInVerificationPolicies.QrOnly, qrOrder.DineInVerificationPolicy);
        Assert.Null(qrOrder.DineInAccuracyMeters);

        var staff = await s.Service.AddSessionOrderAsync(session.Id, new CreateSessionOrderRequest(
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            IdempotencyKey: "verify-dinein-key-8"));
        Assert.True(staff.IsSuccess, staff.Failure?.Code);
        Assert.Equal("Window 2", staff.Value!.TableName);
        Assert.Equal(DineInVerificationOutcomes.NotRequired, staff.Value.DineInVerificationOutcome);
        Assert.Null(staff.Value.DineInVerificationPolicy); // staff presence, no policy read
    }

    [Fact]
    public async Task Table_rename_never_rewrites_the_snapshot()
    {
        var s = Build();
        await OpenAsync(s, DineInVerificationPolicies.Check);
        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "verify-dinein-key-9",
            new DineInLocationDto(31.5204m, 74.3587m, 20m), "granted"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var order = await OnlyOrderAsync();

        // The table is renamed afterwards in Store.
        _tableNames.AddTable(s.TenantId, s.BranchId, _tableId, "Corner 9");
        var detail = await s.Service.GetOrderAsync(order.Id);
        Assert.Equal("Window 2", detail.Value!.TableName);
    }

    [Fact]
    public async Task Replay_after_session_close_returns_the_existing_order()
    {
        var s = Build();
        var session = await OpenAsync(s, DineInVerificationPolicies.Check);
        var request = QrOrder(s, "verify-dinein-key-10",
            new DineInLocationDto(31.5204m, 74.3587m, 20m), "granted");
        var placed = await s.Service.PlacePublicDineInOrderAsync(request);
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        // Staff close the sitting (direct state move: the close rule
        // itself is covered by the session suite).
        var row = await _db.TableSessions.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == session.Id);
        row.Status = TableSessionStatus.Closed;
        row.ClosedAtUtc = _time.Now.UtcDateTime;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var replay = await s.Service.PlacePublicDineInOrderAsync(request);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(placed.Value!.OrderNumber, replay.Value!.OrderNumber);
        Assert.Equal(1, await _db.Orders.IgnoreQueryFilters().CountAsync());

        // S-05 (L5-05): same key, jittered/moved location is STILL
        // the same order — the guest fix is not a fingerprint
        // detail, so GPS jitter no longer defeats the replay (and
        // the stored digest carries no recoverable coordinates).
        // The exact replay rotates the S-01 access token.
        var moved = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "verify-dinein-key-10",
            new DineInLocationDto(31.5205m, 74.3588m, 35m), "granted"));
        Assert.True(moved.IsSuccess, moved.Failure?.Code);
        Assert.Equal(placed.Value!.OrderNumber, moved.Value!.OrderNumber);
        Assert.NotNull(moved.Value.AccessToken);
        Assert.NotEqual(replay.Value!.AccessToken, moved.Value.AccessToken);
        Assert.Equal(1, await _db.Orders.IgnoreQueryFilters().CountAsync());

        // E-01 scan-and-order: a FRESH order after the sitting closed
        // opens a new sitting (the next party at the same printed QR)
        // instead of the old oracle 404. Waiter-mode branches keep
        // the 404 until staff reopen (OrdersScanAndOrderTests).
        var fresh = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "verify-dinein-key-11",
            new DineInLocationDto(31.5204m, 74.3587m, 20m), "granted"));
        Assert.True(fresh.IsSuccess, fresh.Failure?.Code);
        Assert.NotEqual(placed.Value!.OrderNumber, fresh.Value!.OrderNumber);
        Assert.Equal(2, await _db.Orders.IgnoreQueryFilters().CountAsync());
        Assert.Equal(2, await _db.TableSessions.IgnoreQueryFilters().CountAsync());
    }

    // S-05 (L5-05): precise guest coordinates must not be
    // recoverable from the stored idempotency fingerprint, while
    // dedupe/conflict semantics and S-01 replay rotation hold.

    [Fact]
    public async Task Retry_with_jittered_fix_dedupes_and_rotates_token()
    {
        var s = Build();
        await OpenAsync(s, DineInVerificationPolicies.Check);

        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "s05-retry-jitter-0001",
            new DineInLocationDto(31.5204123m, 74.3587654m, 20.4m), "granted"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        // Same key + same order, jittered fix and accuracy: one
        // order only, and the exact replay rotates the S-01 token.
        var retry = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "s05-retry-jitter-0001",
            new DineInLocationDto(31.5204987m, 74.3587012m, 27.9m), "granted"));
        Assert.True(retry.IsSuccess, retry.Failure?.Code);
        Assert.Equal(placed.Value!.OrderNumber, retry.Value!.OrderNumber);
        Assert.NotNull(retry.Value.AccessToken);
        Assert.NotEqual(placed.Value.AccessToken, retry.Value.AccessToken);
        Assert.Equal(1, await _db.Orders.IgnoreQueryFilters().CountAsync());

        // The snapshot keeps policy + outcome + rounded accuracy only.
        var order = await OnlyOrderAsync();
        Assert.Equal(DineInVerificationPolicies.Check, order.DineInVerificationPolicy);
        Assert.Equal(DineInVerificationOutcomes.Verified, order.DineInVerificationOutcome);
        Assert.Equal(20, order.DineInAccuracyMeters);
    }

    [Fact]
    public async Task Fingerprint_carries_no_coordinate_or_status_information()
    {
        var s = Build();
        await OpenAsync(s, DineInVerificationPolicies.Check);

        // Identical order details under two keys, wildly different
        // precise fixes/accuracies/statuses: if any of those fed
        // the digest the fingerprints would differ, and a database
        // reader could brute-force the fix back out. They must be
        // byte-identical.
        var first = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "s05-fingerprint-a-0002",
            new DineInLocationDto(31.5204123m, 74.3587654m, 20.4m), "granted"));
        Assert.True(first.IsSuccess, first.Failure?.Code);
        var second = await s.Service.PlacePublicDineInOrderAsync(
            QrOrder(s, "s05-fingerprint-b-0003", locationStatus: "denied"));
        Assert.True(second.IsSuccess, second.Failure?.Code);

        var orders = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .OrderBy(x => x.IdempotencyKey).ToListAsync();
        Assert.Equal(2, orders.Count);
        Assert.Equal(64, orders[0].IdempotencyFingerprint.Length);
        Assert.Equal(orders[0].IdempotencyFingerprint, orders[1].IdempotencyFingerprint);
    }

    [Fact]
    public async Task Same_key_materially_different_order_still_conflicts()
    {
        var s = Build();
        await OpenAsync(s, DineInVerificationPolicies.Check);

        var placed = await s.Service.PlacePublicDineInOrderAsync(QrOrder(s, "conflict-test-key-test",
            new DineInLocationDto(31.5204m, 74.3587m, 20m), "granted"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        // Same key + same fix but a different quantity is key
        // reuse, not a replay: conflict, no second order, and the
        // original token is not rotated by the refused attempt.
        var conflict = await s.Service.PlacePublicDineInOrderAsync(new PublicDineInOrderRequest(
            Token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 2) },
            CustomerName: "Guest", CustomerPhone: "03007654321",
            IdempotencyKey: "conflict-test-key-test", ExpectedTotal: 1000m,
            Location: new DineInLocationDto(31.5204m, 74.3587m, 20m),
            LocationStatus: "granted"));
        Assert.False(conflict.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", conflict.Failure!.Code);
        Assert.Equal(409, conflict.Failure.HttpStatus);
        Assert.Equal(1, await _db.Orders.IgnoreQueryFilters().CountAsync());
    }
}
