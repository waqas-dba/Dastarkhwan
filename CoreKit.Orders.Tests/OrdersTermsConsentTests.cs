using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Ordering Terms consent TOCTOU: placement re-reads the current
/// published terms inside the creation transaction and re-compares the
/// client's stated acceptance/hash, so a publish/unpublish mid-funnel
/// refuses orders.terms_changed and never snapshots superseded,
/// withdrawn or absent consent. The fake reader's per-call script models
/// "early read" vs "in-transaction re-read". Also pins staff-only
/// accepted-terms evidence on the order detail DTO and unchanged
/// idempotent replay after republication.
/// </summary>
public sealed class OrdersTermsConsentTests : IDisposable
{
    private const string Token = "table-token-terms";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero) };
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

    public OrdersTermsConsentTests()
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

    private PublishedCustomerPolicyDto Terms(int version, string hashChar, string content) => new(
        Guid.NewGuid(), CustomerPolicyKind.OrderingTerms, version, content,
        new string(hashChar[0], 64), _time.Now.UtcDateTime);

    private PublicOrderRequest Accepted(OrdersScenario s, string key, string hashChar)
        => OrdersSeed.PublicRequest(s, key) with
        {
            AcceptOrderingTerms = true,
            AcceptedTermsContentSha256 = new string(hashChar[0], 64),
        };

    [Fact]
    public async Task Public_republish_mid_funnel_refuses_terms_changed_and_creates_nothing()
    {
        var s = Build();
        var v1 = Terms(1, "a", "Terms v1.");
        var v2 = Terms(2, "b", "Terms v2.");
        // Early read sees v1 (customer ticked v1); re-read inside the
        // creation transaction sees v2 published mid-funnel.
        s.OrderingTerms!.OrderingTermsScript.Enqueue(v1);
        s.OrderingTerms.OrderingTermsScript.Enqueue(v2);
        s.OrderingTerms.Current = v2;

        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, Accepted(s, "toctou-republish", "a"));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.terms_changed", placed.Failure!.Code);
        Assert.Equal(409, placed.Failure.HttpStatus);
        Assert.Equal(0, await _db.Orders.CountAsync());
    }

    [Fact]
    public async Task Public_first_terms_published_mid_funnel_refuses_instead_of_no_consent_order()
    {
        var s = Build();
        var v1 = Terms(1, "a", "Terms v1.");
        s.OrderingTerms!.OrderingTermsScript.Enqueue(null); // no terms at checkout start
        s.OrderingTerms.OrderingTermsScript.Enqueue(v1);   // first publish mid-funnel
        s.OrderingTerms.Current = v1;

        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, "toctou-first"));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.terms_changed", placed.Failure!.Code);
        Assert.Equal(0, await _db.Orders.CountAsync());
    }

    [Fact]
    public async Task Public_unpublish_mid_funnel_refuses_ticked_consent_for_withdrawn_terms()
    {
        var s = Build();
        var v1 = Terms(1, "a", "Terms v1.");
        s.OrderingTerms!.OrderingTermsScript.Enqueue(v1);
        s.OrderingTerms.OrderingTermsScript.Enqueue(null); // withdrawn mid-funnel
        s.OrderingTerms.Current = null;

        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, Accepted(s, "toctou-unpublish", "a"));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.terms_changed", placed.Failure!.Code);
        Assert.Equal(0, await _db.Orders.CountAsync());
    }

    [Fact]
    public async Task Table_republish_mid_funnel_refuses_terms_changed_not_not_found()
    {
        var s = Build();
        var session = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(session.IsSuccess, session.Failure?.Code);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

        var v1 = Terms(1, "a", "Table terms v1.");
        var v2 = Terms(2, "b", "Table terms v2.");
        s.OrderingTerms!.OrderingTermsScript.Enqueue(v1);
        s.OrderingTerms.OrderingTermsScript.Enqueue(v2);
        s.OrderingTerms.Current = v2;

        var request = new PublicDineInOrderRequest(Token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest", CustomerPhone: "03007654321",
            IdempotencyKey: OrdersSeed.PadKey("toctou-table"), ExpectedTotal: 500m,
            AcceptOrderingTerms: true, AcceptedTermsContentSha256: new string('a', 64));
        var placed = await s.Service.PlacePublicDineInOrderAsync(request);
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.terms_changed", placed.Failure!.Code);
        Assert.Equal(0, await _db.Orders.CountAsync());
    }

    [Fact]
    public async Task Accepted_terms_evidence_is_on_staff_detail_only()
    {
        var s = Build();
        var v1 = Terms(1, "a", "Terms v1. Cash on delivery.");
        s.OrderingTerms!.Current = v1;

        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, Accepted(s, "evidence-1", "a"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var row = await _db.Orders.SingleAsync();
        var detail = await s.Service.GetOrderAsync(row.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        var evidence = detail.Value!.AcceptedOrderingTerms;
        Assert.NotNull(evidence);
        Assert.Equal(1, evidence!.Version);
        Assert.Equal(new string('a', 64), evidence.ContentSha256);
        Assert.Equal("Terms v1. Cash on delivery.", evidence.Content);
        // Placement-time acceptance stamp.
        Assert.Equal(_time.Now.UtcDateTime, evidence.AcceptedAtUtc);

        // Staff-placed order: no consent, evidence null.
        var staff = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "evidence-staff"));
        Assert.True(staff.IsSuccess, staff.Failure?.Code);
        Assert.Null(staff.Value!.AcceptedOrderingTerms);

        // Public/customer DTOs never carry the evidence.
        Assert.Null(typeof(PublicOrderPlacementDto).GetProperty("AcceptedOrderingTerms"));
        Assert.Null(typeof(PublicOrderReceiptDto).GetProperty("AcceptedOrderingTerms"));
        Assert.Null(typeof(PublicOrderStatusDto).GetProperty("AcceptedOrderingTerms"));
    }

    [Fact]
    public async Task Idempotent_replay_after_republish_returns_original_order()
    {
        var s = Build();
        s.OrderingTerms!.Current = Terms(1, "a", "Terms v1.");
        var request = Accepted(s, "replay-terms", "a");
        var first = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, request);
        Assert.True(first.IsSuccess, first.Failure?.Code);

        // Terms republished; exact replay still returns the original
        // order (same snapshot), never terms_changed, never a duplicate.
        s.OrderingTerms.Current = Terms(2, "b", "Terms v2.");
        var replay = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, request);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Value!.OrderNumber, replay.Value!.OrderNumber);
        var row = await _db.Orders.SingleAsync();
        Assert.Equal(1, row.AcceptedOrderingTermsVersion);
    }
}
