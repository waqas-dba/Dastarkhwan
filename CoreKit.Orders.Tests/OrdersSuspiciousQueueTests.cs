using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// MVP-04 lightweight suspicious-order review queue: reason-coded flags
/// (duplicate / excessive quantity / excessive total) with matched-order
/// link, Needs-check filter + dashboard count, one-tap recorded outcomes
/// that clear the queue without touching order status, and duplicate
/// tuning (cancelled/completed matches and same-session rounds do not
/// false-flag). Flagging never refuses placement.
/// </summary>
public sealed class OrdersSuspiciousQueueTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) };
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

    public OrdersSuspiciousQueueTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    [Fact]
    public async Task Duplicate_FlagsWithMatchedOrder_QueueFilterAndCount_ReviewClearsWithoutStatusChange()
    {
        var s = Build();
        var first = await OrdersSeed.CreatePendingAsync(s, "sq-dup-1");
        Assert.Empty(first.SuspiciousReasons ?? Array.Empty<string>());
        Assert.False(first.NeedsSuspiciousCheck);

        var second = await OrdersSeed.CreatePendingAsync(s, "sq-dup-2");
        Assert.Equal(OrderStatus.PendingConfirmation, second.Status); // placed, never auto-rejected
        Assert.Contains(SuspiciousOrderReasons.Duplicate, second.SuspiciousReasons!);
        Assert.Equal(first.Id, second.SuspiciousMatchedOrderId);
        Assert.Equal(first.OrderNumber, second.SuspiciousMatchedOrderNumber);
        Assert.True(second.NeedsSuspiciousCheck);

        var queue = await s.Service.ListOrdersAsync(new OrderListQuery(NeedsCheck: true));
        var queued = Assert.Single(queue.Items);
        Assert.Equal(second.Id, queued.Id);
        Assert.True(queued.NeedsSuspiciousCheck);
        Assert.Equal(first.OrderNumber, queued.SuspiciousMatchedOrderNumber);

        var counts = await s.Service.GetOrderCountsAsync();
        Assert.True(counts.IsSuccess, counts.Failure?.Code);
        Assert.Equal(1, counts.Value!.NeedsCheck);

        var reviewed = await s.Service.ReviewSuspiciousOrderAsync(second.Id,
            new ReviewSuspiciousOrderRequest(SuspiciousReviewOutcome.Genuine, "Customer confirmed on phone."));
        Assert.True(reviewed.IsSuccess, reviewed.Failure?.Code);
        Assert.Equal(OrderStatus.PendingConfirmation, reviewed.Value!.Status); // status untouched
        Assert.False(reviewed.Value.NeedsSuspiciousCheck);
        var check = Assert.Single(reviewed.Value.SuspiciousReviews!);
        Assert.Equal(SuspiciousReviewOutcome.Genuine, check.Outcome);
        Assert.Equal(_actor, check.ActorUserId);
        Assert.Equal("Customer confirmed on phone.", check.Note);

        Assert.Empty((await s.Service.ListOrdersAsync(new OrderListQuery(NeedsCheck: true))).Items);
        Assert.Equal(0, (await s.Service.GetOrderCountsAsync()).Value!.NeedsCheck);

        // Reviewed flag remains on detail history.
        var detail = await s.Service.GetOrderAsync(second.Id);
        Assert.Contains(SuspiciousOrderReasons.Duplicate, detail.Value!.SuspiciousReasons!);
        Assert.Single(detail.Value.SuspiciousReviews!);
    }

    [Fact]
    public async Task ExcessiveQuantityAndTotal_FlagWithPlainReasonCodes_ButPlaced()
    {
        var s = Build();
        var big = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "sq-big-1", quantity: 50));
        Assert.True(big.IsSuccess, big.Failure?.Code);
        Assert.Contains(SuspiciousOrderReasons.ExcessiveQuantity, big.Value!.SuspiciousReasons!);
        Assert.Contains(SuspiciousOrderReasons.ExcessiveTotal, big.Value.SuspiciousReasons!);
        Assert.True(big.Value.NeedsSuspiciousCheck);
    }

    [Fact]
    public async Task Duplicate_AfterEarlierOrderCancelled_DoesNotFalseFlag()
    {
        var s = Build();
        var first = await OrdersSeed.CreatePendingAsync(s, "sq-cancel-1");
        await OrdersSeed.TransitionAsync(s, first, OrderStatus.Cancelled, "Customer changed mind.");
        var second = await OrdersSeed.CreatePendingAsync(s, "sq-cancel-2");
        Assert.False(second.IsPossibleDuplicate);
        Assert.Empty(second.SuspiciousReasons ?? Array.Empty<string>());
    }

    [Fact]
    public async Task Review_UnflaggedOrder_Refused_AndOutcomesRecorded()
    {
        var s = Build();
        var plain = await OrdersSeed.CreatePendingAsync(s, "sq-plain-1");
        var refused = await s.Service.ReviewSuspiciousOrderAsync(plain.Id,
            new ReviewSuspiciousOrderRequest(SuspiciousReviewOutcome.CustomerContacted));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.not_flagged", refused.Failure!.Code);

        var dup = await OrdersSeed.CreatePendingAsync(s, "sq-plain-2");
        var reviewed = await s.Service.ReviewSuspiciousOrderAsync(dup.Id,
            new ReviewSuspiciousOrderRequest(SuspiciousReviewOutcome.CancelledAsDuplicate));
        Assert.True(reviewed.IsSuccess, reviewed.Failure?.Code);
        // Recording the outcome does not itself cancel — normal path does.
        Assert.Equal(OrderStatus.PendingConfirmation, reviewed.Value!.Status);
        var cancelled = await OrdersSeed.TransitionAsync(s, reviewed.Value,
            OrderStatus.Cancelled, "Duplicate order.");
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
        Assert.Single(await _db.SuspiciousReviews.IgnoreQueryFilters().AsNoTracking().ToListAsync());
    }
}
