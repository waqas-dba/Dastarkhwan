using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Idempotency (design §14, the Subscription precedent copied exactly): a
/// duplicate submission with the same key and the same details replays the
/// existing order; the same key carrying DIFFERENT details is
/// orders.idempotency_conflict. Both planes (staff and public) carry the rule.
/// </summary>
public sealed class OrdersIdempotencyTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();

    public OrdersIdempotencyTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus);

    [Fact]
    public async Task A_duplicate_staff_submission_replays_the_existing_order()
    {
        var s = Build();
        var request = OrdersSeed.StaffRequest(s, "dup-1");

        var first = await s.Service.CreateStaffOrderAsync(request);
        var replay = await s.Service.CreateStaffOrderAsync(request);

        Assert.True(first.IsSuccess, first.Failure?.Code);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Value!.Id, replay.Value!.Id);
        Assert.Equal(first.Value.OrderNumber, replay.Value.OrderNumber);
        Assert.Equal(1, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task The_same_key_with_different_details_is_an_idempotency_conflict()
    {
        var s = Build();

        var first = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "conflict-1", quantity: 2));
        Assert.True(first.IsSuccess, first.Failure?.Code);

        var conflict = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "conflict-1", quantity: 3));

        Assert.False(conflict.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", conflict.Failure!.Code);
        Assert.Equal(1, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task A_duplicate_public_submission_replays_the_existing_order()
    {
        var s = Build();
        var request = OrdersSeed.PublicRequest(s, "pub-dup-1");

        var first = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode, request);
        var replay = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode, request);

        Assert.True(first.IsSuccess, first.Failure?.Code);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Value!.OrderNumber, replay.Value!.OrderNumber);
        Assert.Equal(1, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task Published_terms_require_current_hash_acceptance_and_are_snapshotted_on_public_order()
    {
        var s = Build();
        const string content = "Orders are paid in cash on delivery.";
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        s.OrderingTerms!.Current = new PublishedCustomerPolicyDto(Guid.NewGuid(),
            CustomerPolicyKind.OrderingTerms, 3, content, hash, _time.Now.UtcDateTime);

        var refused = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "terms-no-accept") with { AcceptedTermsContentSha256 = hash });
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.terms_acceptance_required", refused.Failure!.Code);
        Assert.Equal(0, await _db.Orders.CountAsync());

        var appearedAfterCheckout = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "terms-appeared"));
        Assert.False(appearedAfterCheckout.IsSuccess);
        Assert.Equal("orders.terms_changed", appearedAfterCheckout.Failure!.Code);

        var stale = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "terms-stale") with { AcceptOrderingTerms = true, AcceptedTermsContentSha256 = new string('b', 64) });
        Assert.False(stale.IsSuccess);
        Assert.Equal("orders.terms_changed", stale.Failure!.Code);

        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "terms-accepted") with { AcceptOrderingTerms = true, AcceptedTermsContentSha256 = hash });
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var order = await _db.Orders.SingleAsync();
        Assert.Equal(s.OrderingTerms.Current.VersionId, order.AcceptedOrderingTermsVersionId);
        Assert.Equal(3, order.AcceptedOrderingTermsVersion);
        Assert.Equal(hash, order.AcceptedOrderingTermsContentSha256);
        Assert.Equal(content, order.AcceptedOrderingTermsContent);
        Assert.NotNull(order.AcceptedOrderingTermsAtUtc);
    }

    [Fact]
    public async Task The_same_public_key_with_different_details_is_an_idempotency_conflict()
    {
        var s = Build();

        var first = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "pub-conflict-1", quantity: 2));
        Assert.True(first.IsSuccess, first.Failure?.Code);

        var conflict = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "pub-conflict-1", quantity: 5));

        Assert.False(conflict.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", conflict.Failure!.Code);
        Assert.Equal(1, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task A_multi_line_delivery_order_stores_a_digest_fingerprint_and_replays_by_it()
    {
        var s = Build();
        // A normal multi-line delivery order: its canonical fingerprint STRING
        // runs well past the 200-char column (ORD-17 F-1) — only the 64-char
        // SHA-256 digest may be stored, or PostgreSQL rejects the insert.
        var request = new CreateStaffOrderRequest(
            BranchId: s.BranchId, Channel: OrderChannel.Staff, OrderType: OrderType.Delivery,
            Lines: new[]
            {
                new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId, s.ColaId }, 2, "Extra spicy"),
                new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1)
            },
            CustomerName: "Delivery Customer", CustomerPhone: "03001234567",
            IdempotencyKey: "digest-1--------",
            DeliveryAddress: "House 12, Street 3, Block C, DHA Phase 5, Lahore, Punjab, Pakistan",
            DeliveryInstructions: "Ring the bell twice and wait at the gate",
            Notes: "Call on arrival");

        var first = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(first.IsSuccess, first.Failure?.Code);
        Assert.Equal(OrderType.Delivery, first.Value!.OrderType);
        Assert.Equal(request.DeliveryAddress, first.Value.DeliveryAddress);

        var stored = await _db.Orders.AsNoTracking().SingleAsync(o => o.Id == first.Value.Id);
        Assert.Equal(64, stored.IdempotencyFingerprint.Length);
        Assert.True(stored.IdempotencyFingerprint.Length <= 64);

        // The digest still carries the §14 semantics: same key + same details
        // replays the existing order; same key + different details conflicts.
        var replay = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Value.Id, replay.Value!.Id);

        var conflict = await s.Service.CreateStaffOrderAsync(
            request with { Lines = new[] { request.Lines[0] with { Quantity = 3 }, request.Lines[1] } });
        Assert.False(conflict.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", conflict.Failure!.Code);
        Assert.Equal(1, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task Different_keys_create_different_orders()
    {
        var s = Build();

        var a = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "key-a"));
        var b = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "key-b"));

        Assert.True(a.IsSuccess, a.Failure?.Code);
        Assert.True(b.IsSuccess, b.Failure?.Code);
        Assert.NotEqual(a.Value!.Id, b.Value!.Id);
        Assert.NotEqual(a.Value.OrderNumber, b.Value.OrderNumber);
        Assert.Equal(2, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }
}
