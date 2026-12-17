using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// S-02 (L4-02 + L5-04): layered anonymous anti-spam. Guard-level tests pin
/// each leg (IP / phone / branch / table-session) and the shared-NAT
/// allowance; placement-level tests prove a burst through the real public
/// funnels is refused with the one plain orders.too_many_orders (429),
/// creates nothing, and never touches a normal single order, an idempotent
/// replay, or a customer correcting a refused total.
/// </summary>
public sealed class OrdersAnonymousAntiSpamTests : IDisposable
{
    private const string Token = "table-token-antispam";
    private static readonly DateTime T0 = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(T0) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeTableContextResolver _tableContexts = new();
    private readonly Guid _tableId = Guid.NewGuid();

    public OrdersAnonymousAntiSpamTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus,
        tableContexts: _tableContexts);

    private static AnonymousOrderAttempt Attempt(
        string? ip = "203.0.113.7", string? phone = "+923007654321",
        Guid? branchId = null, Guid? sessionId = null, string key = "k",
        Guid? tenantId = null)
        => new(ip, phone, tenantId ?? Guid.Empty, branchId ?? Guid.Empty, sessionId, key);

    private static void ReserveAndCommit(AnonymousOrderAntiSpamGuard guard,
        AnonymousOrderAttempt attempt, DateTime now)
    {
        Assert.True(guard.TryReserve(attempt, now, out var lease));
        lease.Commit();
    }

    // -- Guard legs ----------------------------------------------------------

    [Fact]
    public void Two_customers_behind_one_nat_ip_both_order()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        // Same egress IP, different customers/phones: both fit easily.
        ReserveAndCommit(guard, Attempt(phone: "+923001111111", key: "nat-1"), T0);
        ReserveAndCommit(guard, Attempt(phone: "+923002222222", key: "nat-2"), T0);
    }

    [Fact]
    public void Ip_burst_is_throttled_even_with_rotating_phones()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        for (var i = 0; i < 20; i++)
            ReserveAndCommit(guard, Attempt(phone: $"+9230000000{i:00}", key: $"ip-{i}"), T0);
        Assert.False(guard.TryReserve(
            Attempt(phone: "+923009999999", key: "ip-over"), T0, out _));
        // A different IP (different phone, same branch under its own cap)
        // is unaffected.
        ReserveAndCommit(guard, Attempt(ip: "198.51.100.9",
            phone: "+923009999999", key: "ip-other"), T0);
    }

    [Fact]
    public void Ip_allowance_is_per_tenant_not_shared_across_restaurants()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        // One NAT egress exhausts its IP allowance at restaurant A…
        for (var i = 0; i < 20; i++)
            ReserveAndCommit(guard, Attempt(phone: $"+9230000000{i:00}",
                key: $"ip-a-{i}", tenantId: tenantA), T0);
        Assert.False(guard.TryReserve(Attempt(phone: "+923009999999",
            key: "ip-a-over", tenantId: tenantA), T0, out _));
        // …but the same egress ordering from restaurant B is independent.
        ReserveAndCommit(guard, Attempt(phone: "+923009999999",
            key: "ip-b-first", tenantId: tenantB), T0);
    }

    [Fact]
    public void Phone_burst_is_throttled_and_the_window_slides_open()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        for (var i = 0; i < 5; i++)
            ReserveAndCommit(guard, Attempt(ip: $"203.0.113.{i}", key: $"ph-{i}"), T0);
        // Rotating IPs does not help the same phone.
        Assert.False(guard.TryReserve(Attempt(ip: "203.0.113.99", key: "ph-over"), T0, out _));
        // A refusal records nothing: retrying near the window edge does
        // not extend the wait, and capacity returns as the window slides.
        Assert.False(guard.TryReserve(
            Attempt(ip: "203.0.113.99", key: "ph-over-2"), T0.AddMinutes(14), out _));
        ReserveAndCommit(guard, Attempt(ip: "203.0.113.99", key: "ph-after"),
            T0.AddMinutes(16));
    }

    [Fact]
    public void Branch_velocity_caps_a_distributed_burst()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        var branch = Guid.NewGuid();
        for (var i = 0; i < 30; i++)
            ReserveAndCommit(guard, Attempt(ip: $"198.51.100.{i}",
                phone: $"+9231000000{i:00}", branchId: branch, key: $"br-{i}"), T0);
        Assert.False(guard.TryReserve(Attempt(ip: "198.51.100.200",
            phone: "+923109999999", branchId: branch, key: "br-over"), T0, out _));
        // Another branch is unaffected.
        ReserveAndCommit(guard, Attempt(ip: "198.51.100.200",
            phone: "+923109999999", branchId: Guid.NewGuid(), key: "br-other"), T0);
    }

    [Fact]
    public void Table_session_burst_and_sitting_total_are_capped()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        var session = Guid.NewGuid();
        for (var i = 0; i < 10; i++)
            ReserveAndCommit(guard, Attempt(ip: $"192.0.2.{i}",
                phone: $"+9232000000{i:00}", sessionId: session, key: $"ss-{i}"), T0);
        Assert.False(guard.TryReserve(Attempt(ip: "192.0.2.99",
            phone: "+923209999999", sessionId: session, key: "ss-over"), T0, out _));

        // Sitting total: spaced rounds still stop at 30 for the session.
        var longSession = Guid.NewGuid();
        for (var i = 0; i < 30; i++)
            ReserveAndCommit(guard, Attempt(ip: $"192.0.2.{i}",
                phone: $"+9233000000{i:00}", branchId: Guid.NewGuid(),
                sessionId: longSession, key: $"lt-{i}"), T0.AddMinutes(20 * i));
        Assert.False(guard.TryReserve(Attempt(ip: "192.0.2.99",
            phone: "+923309999999", branchId: Guid.NewGuid(),
            sessionId: longSession, key: "lt-over"), T0.AddMinutes(20 * 30), out _));
    }

    [Fact]
    public void Same_attempt_retry_never_consumes_a_second_slot()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        for (var i = 0; i < 5; i++)
            ReserveAndCommit(guard, Attempt(key: $"dup-{i}"), T0);
        // Phone leg is full, but replaying an already-counted attempt
        // (same key) still passes — network retries are never throttled.
        Assert.True(guard.TryReserve(Attempt(key: "dup-4"), T0, out var lease));
        lease.Release(); // settling a duplicate must not free the original
        Assert.False(guard.TryReserve(Attempt(key: "dup-new"), T0, out _));
    }

    [Fact]
    public void Replay_exemption_expires_with_its_windows()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        ReserveAndCommit(guard, Attempt(key: "dup-old"), T0);
        // 16 minutes later every website leg's window (IP/branch 10,
        // phone 15) has passed: replaying the same key is a FRESH
        // attempt consuming a fresh slot, not a permanent exemption.
        var later = T0.AddMinutes(16);
        ReserveAndCommit(guard, Attempt(key: "dup-old"), later);
        for (var i = 0; i < 4; i++)
            ReserveAndCommit(guard, Attempt(key: $"dup-fresh-{i}"), later);
        // Phone leg is now full (replayed slot + 4): the next is refused.
        // Had the exemption persisted, the replay would have consumed
        // nothing and this attempt would still fit.
        Assert.False(guard.TryReserve(Attempt(key: "dup-over"), later, out _));
    }

    [Fact]
    public void Released_reservation_frees_the_slot()
    {
        var guard = new AnonymousOrderAntiSpamGuard();
        for (var i = 0; i < 4; i++)
            ReserveAndCommit(guard, Attempt(key: $"rel-{i}"), T0);
        Assert.True(guard.TryReserve(Attempt(key: "rel-funnel-refused"), T0, out var lease));
        lease.Release();
        ReserveAndCommit(guard, Attempt(key: "rel-after"), T0);
    }

    [Fact]
    public void Disabled_guard_allows_everything()
    {
        var guard = new AnonymousOrderAntiSpamGuard(
            new AnonymousOrderAntiSpamOptions { Enabled = false });
        for (var i = 0; i < 50; i++)
            ReserveAndCommit(guard, Attempt(key: $"off-{i}"), T0);
    }

    // -- Placement funnels ---------------------------------------------------

    [Fact]
    public async Task Normal_single_public_order_is_unaffected()
    {
        var s = Build();
        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, "spam-normal-order-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
    }

    [Fact]
    public async Task Public_phone_burst_is_refused_plainly_and_creates_nothing_more()
    {
        var s = Build();
        for (var i = 0; i < 5; i++)
        {
            var ok = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
                OrdersSeed.PublicRequest(s, $"spam-burst-{i}-order"));
            Assert.True(ok.IsSuccess, ok.Failure?.Code);
        }
        var refused = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "spam-burst-over-order"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.too_many_orders", refused.Failure!.Code);
        Assert.Equal(429, refused.Failure.HttpStatus);
        Assert.Contains("wait a few minutes", refused.Failure.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(5, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);

        // Idempotent replay of an already-placed order still answers.
        var replay = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "spam-burst-4-order"));
        Assert.True(replay.IsSuccess, replay.Failure?.Code);

        // Another customer (different phone) at the same branch still orders.
        var other = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "spam-other-customer") with { CustomerPhone = "03001112222" });
        Assert.True(other.IsSuccess, other.Failure?.Code);

        // And the throttled customer can order again once the window slides.
        _time.Now = _time.Now.AddMinutes(16);
        var after = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "spam-after-window-1"));
        Assert.True(after.IsSuccess, after.Failure?.Code);
    }

    [Fact]
    public async Task Funnel_refusals_do_not_burn_the_customers_quota()
    {
        var s = Build();
        // Six stale-total attempts: every one answers price_changed, never
        // the anti-spam refusal, and the corrected order then places.
        for (var i = 0; i < 6; i++)
        {
            var stale = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
                OrdersSeed.PublicRequest(s, $"spam-stale-{i}-order", expectedTotal: 1m));
            Assert.Equal("orders.price_changed", stale.Failure!.Code);
        }
        var corrected = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "spam-corrected-order"));
        Assert.True(corrected.IsSuccess, corrected.Failure?.Code);
    }

    [Fact]
    public async Task Qr_session_flood_is_capped_with_the_same_plain_refusal()
    {
        var s = Build();
        var session = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(session.IsSuccess, session.Failure?.Code);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

        PublicDineInOrderRequest Qr(string key, string phone) => new(Token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest", CustomerPhone: phone,
            IdempotencyKey: key, ExpectedTotal: 500m);

        // Rotating phones isolate the session leg: 10 rounds fit, the
        // 11th in the window is refused and creates nothing.
        for (var i = 0; i < 10; i++)
        {
            var ok = await s.Service.PlacePublicDineInOrderAsync(
                Qr($"spam-qr-round-{i}-order", $"030200000{i:00}"));
            Assert.True(ok.IsSuccess, $"round {i}: {ok.Failure?.Code} {ok.Failure?.Message}");
        }
        var refused = await s.Service.PlacePublicDineInOrderAsync(
            Qr("spam-qr-over-round-order", "03029999999"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.too_many_orders", refused.Failure!.Code);
        Assert.Equal(429, refused.Failure.HttpStatus);
        Assert.Equal(10, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task Aborted_placements_release_their_slots_website_plane()
    {
        var s = Build();
        // The funnel is cancelled mid-placement (client abort /
        // RequestAborted): the validator hook cancels the request token
        // and throws, exactly where a real abort surfaces. Six aborts —
        // past the phone limit of 5 — must each throw, never answer the
        // anti-spam refusal: a leaked lease would throttle the 6th.
        CancellationTokenSource? current = null;
        _validator.OnValidate = () =>
        {
            current!.Cancel();
            throw new OperationCanceledException(current.Token);
        };
        for (var i = 0; i < 6; i++)
        {
            using var cts = new CancellationTokenSource();
            current = cts;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
                    OrdersSeed.PublicRequest(s, $"spam-abort-{i}-order"), cts.Token));
        }
        // Zero orders were placed and no slot is held: the next genuine
        // order from the same phone succeeds immediately.
        _validator.OnValidate = null;
        var genuine = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "spam-after-aborts-order"));
        Assert.True(genuine.IsSuccess, genuine.Failure?.Code);
        Assert.Equal(1, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task Throwing_funnel_releases_its_slots_qr_plane()
    {
        var s = Build();
        var session = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(session.IsSuccess, session.Failure?.Code);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

        PublicDineInOrderRequest Qr(string key, string phone) => new(Token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest", CustomerPhone: phone,
            IdempotencyKey: key, ExpectedTotal: 500m);

        // A funnel exception (not a refusal result) on the QR plane:
        // eleven throws — past the session limit of 10, phones rotating
        // to isolate the session leg — must each throw, never answer
        // the anti-spam refusal. A leaked lease would throttle the 11th.
        _validator.OnValidate = () =>
            throw new InvalidOperationException("funnel blew up");
        for (var i = 0; i < 11; i++)
        {
            var attempt = Qr($"spam-qr-throw-{i}-order", $"0303{i:0000000}");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                s.Service.PlacePublicDineInOrderAsync(attempt));
        }
        _validator.OnValidate = null;
        var genuine = await s.Service.PlacePublicDineInOrderAsync(
            Qr("spam-qr-after-throws-order", "03039999999"));
        Assert.True(genuine.IsSuccess, genuine.Failure?.Code);
        Assert.Equal(1, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }
}
