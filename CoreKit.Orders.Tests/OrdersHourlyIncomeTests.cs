using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Tests.Support;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Hourly income (Today dashboard): the summary's measures in 24
/// zero-filled shop-local hour buckets for one day. Bucketing and day
/// boundaries are the reporting timezone's (Asia/Karachi, UTC+5, in
/// this harness), sales are Completed-only and collected is
/// AmountPaid − AmountRefunded over live orders — the summary's exact
/// definitions, so the buckets reconcile with GetOrderSummaryAsync
/// over the same shop-local day. Driven through the real creation /
/// transition / payment surfaces with the scenario clock moved between
/// hours — never seeded rows.
/// </summary>
public sealed class OrdersHourlyIncomeTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero) };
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

    private static readonly DateOnly Day = new(2026, 12, 7);

    public OrdersHourlyIncomeTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings, _membership);

    private void SetUtc(int day, int hour, int minute = 0) =>
        _time.Now = new DateTimeOffset(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public async Task Twenty_four_zero_filled_buckets_in_shop_local_hours()
    {
        var s = Build();
        // 2026-12-06 20:30 UTC is 2026-12-07 01:30 in Pakistan: hour 1
        // of the 7th, a pending (live, unpaid) order.
        SetUtc(6, 20, 30);
        await OrdersSeed.CreatePendingAsync(s, "hour-early");
        // 10:00 UTC is 15:00 PKT: a completed, fully paid order.
        SetUtc(7, 10);
        var completed = await OrdersSeed.CreateCompletedAsync(s, "hour-sale");
        var paid = await s.Service.RecordPaymentAsync(completed.Id,
            new RecordOrderPaymentRequest(completed.Total, OrderPaymentMethod.Cash, "hour-sale-pay"));
        Assert.True(paid.IsSuccess, paid.Failure?.Code);
        // 12:00 UTC is 17:00 PKT: a cancelled order counts in totals only.
        SetUtc(7, 12);
        var cancelled = await OrdersSeed.CreatePendingAsync(s, "hour-dead");
        await OrdersSeed.TransitionAsync(s, cancelled, OrderStatus.Cancelled);

        var result = await s.Service.GetHourlyIncomeAsync(Day);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var r = result.Value!;
        Assert.Equal(Day, r.Date);
        Assert.Null(r.BranchId);
        Assert.Equal("Asia/Karachi", r.TimeZoneId);
        Assert.Equal("PKR", r.Currency);
        Assert.Equal(24, r.Hours.Count);
        Assert.Equal(Enumerable.Range(0, 24), r.Hours.Select(h => h.Hour));

        var hour1 = r.Hours[1];
        Assert.Equal(1, hour1.TotalOrders);
        Assert.Equal(0, hour1.CompletedOrders);
        Assert.Equal(0m, hour1.SalesTotal);
        Assert.Equal(0m, hour1.CollectedAmount);
        Assert.Equal(1000m, hour1.OutstandingAmount);

        var hour15 = r.Hours[15];
        Assert.Equal(1, hour15.TotalOrders);
        Assert.Equal(1, hour15.CompletedOrders);
        Assert.Equal(1000m, hour15.SalesTotal);
        Assert.Equal(1000m, hour15.CollectedAmount);
        Assert.Equal(0m, hour15.OutstandingAmount);

        var hour17 = r.Hours[17];
        Assert.Equal(1, hour17.TotalOrders);
        Assert.Equal(0m, hour17.SalesTotal);
        Assert.Equal(0m, hour17.CollectedAmount);
        Assert.Equal(0m, hour17.OutstandingAmount);

        Assert.All(r.Hours.Where(h => h.Hour is not (1 or 15 or 17)),
            h => Assert.Equal(new HourlyIncomeBucketDto(h.Hour, 0, 0, 0m, 0m, 0m), h));

        // Day totals are the buckets' sums.
        Assert.Equal(3, r.TotalOrders);
        Assert.Equal(1, r.CompletedOrders);
        Assert.Equal(1000m, r.SalesTotal);
        Assert.Equal(1000m, r.CollectedAmount);
        Assert.Equal(1000m, r.OutstandingAmount);
    }

    [Fact]
    public async Task Shop_local_midnight_belongs_to_the_new_day_only()
    {
        var s = Build();
        // 19:00 UTC on the 6th is exactly 00:00 PKT on the 7th.
        SetUtc(6, 19);
        await OrdersSeed.CreatePendingAsync(s, "hour-midnight-in");
        // 19:00 UTC on the 7th is exactly 00:00 PKT on the 8th: the
        // 7th must not claim it in hour 23 (no double-count).
        SetUtc(7, 19);
        await OrdersSeed.CreatePendingAsync(s, "hour-midnight-out");

        var seventh = (await s.Service.GetHourlyIncomeAsync(Day)).Value!;
        Assert.Equal(1, seventh.TotalOrders);
        Assert.Equal(1, seventh.Hours[0].TotalOrders);
        Assert.Equal(0, seventh.Hours[23].TotalOrders);

        var eighth = (await s.Service.GetHourlyIncomeAsync(new DateOnly(2026, 12, 8))).Value!;
        Assert.Equal(1, eighth.TotalOrders);
        Assert.Equal(1, eighth.Hours[0].TotalOrders);

        var sixth = (await s.Service.GetHourlyIncomeAsync(new DateOnly(2026, 12, 6))).Value!;
        Assert.Equal(0, sixth.TotalOrders);
    }

    [Fact]
    public async Task The_default_date_is_today_in_the_shop_timezone()
    {
        var s = Build();
        // 20:30 UTC on the 6th is already the 7th in Pakistan.
        SetUtc(6, 20, 30);
        await OrdersSeed.CreatePendingAsync(s, "hour-today");

        var result = await s.Service.GetHourlyIncomeAsync();
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(Day, result.Value!.Date);
        Assert.Equal(1, result.Value.TotalOrders);
        Assert.Equal(1, result.Value.Hours[1].TotalOrders);
    }

    [Fact]
    public async Task An_empty_day_answers_24_zero_buckets_and_pkr()
    {
        var s = Build();

        var result = await s.Service.GetHourlyIncomeAsync(Day, s.BranchId);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var r = result.Value!;
        Assert.Equal(s.BranchId, r.BranchId);
        Assert.Equal("PKR", r.Currency);
        Assert.Equal(0, r.TotalOrders);
        Assert.Equal(0m, r.SalesTotal);
        Assert.Equal(24, r.Hours.Count);
        Assert.All(r.Hours, h => Assert.Equal(0, h.TotalOrders));
    }

    [Fact]
    public async Task The_buckets_reconcile_with_the_summary_over_the_shop_day()
    {
        var s = Build();
        SetUtc(7, 4); // 09:00 PKT
        var completed = await OrdersSeed.CreateCompletedAsync(s, "hour-rec-a");
        var paid = await s.Service.RecordPaymentAsync(completed.Id,
            new RecordOrderPaymentRequest(completed.Total, OrderPaymentMethod.Cash, "hour-rec-a-pay"));
        Assert.True(paid.IsSuccess, paid.Failure?.Code);
        SetUtc(7, 14); // 19:00 PKT
        await OrdersSeed.CreateConfirmedAsync(s, "hour-rec-b");

        var hourly = (await s.Service.GetHourlyIncomeAsync(Day)).Value!;
        // The 7th in Pakistan is [2026-12-06T19:00Z, 2026-12-07T19:00Z).
        var summary = (await s.Service.GetOrderSummaryAsync(
            new DateTime(2026, 12, 6, 19, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 7, 18, 59, 59, DateTimeKind.Utc))).Value!;

        Assert.Equal(summary.TotalOrders, hourly.TotalOrders);
        Assert.Equal(summary.SalesTotal, hourly.SalesTotal);
        Assert.Equal(summary.CollectedAmount, hourly.CollectedAmount);
        Assert.Equal(summary.OutstandingAmount, hourly.OutstandingAmount);
        Assert.Equal(summary.Currency, hourly.Currency);
    }

    [Fact]
    public async Task The_branch_filter_and_branch_only_scope_narrow_the_buckets()
    {
        var s = Build();
        var east = _stores.AddBranch(s.TenantId, s.StoreId, "east", "East Branch");
        SetUtc(7, 10); // 15:00 PKT
        await OrdersSeed.CreateCompletedAsync(s, "hour-main");
        var eastOrder = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "hour-east", quantity: 1) with { BranchId = east.BranchId });
        Assert.True(eastOrder.IsSuccess, eastOrder.Failure?.Code);

        var all = (await s.Service.GetHourlyIncomeAsync(Day)).Value!;
        Assert.Equal(2, all.TotalOrders);

        var mainOnly = (await s.Service.GetHourlyIncomeAsync(Day, s.BranchId)).Value!;
        Assert.Equal(1, mainOnly.TotalOrders);
        Assert.Equal(1000m, mainOnly.SalesTotal);

        var eastOnly = (await s.Service.GetHourlyIncomeAsync(Day, east.BranchId)).Value!;
        Assert.Equal(1, eastOnly.TotalOrders);
        Assert.Equal(0m, eastOnly.SalesTotal);
        Assert.Equal(500m, eastOnly.OutstandingAmount);

        // Branch-only staff (orders.view in the main branch only) see
        // their branch with no filter, and an explicit other-branch
        // filter answers zeros — never the other branch's income.
        var branchOnly = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus,
            orderingSettings: _settings,
            branchGuard: new FakeBranchAccessGuard()
                .GrantBranch(OrdersPermissionNames.View, s.BranchId));
        var scoped = (await branchOnly.GetHourlyIncomeAsync(Day)).Value!;
        Assert.Equal(1, scoped.TotalOrders);
        Assert.Equal(1000m, scoped.SalesTotal);
        var foreign = (await branchOnly.GetHourlyIncomeAsync(Day, east.BranchId)).Value!;
        Assert.Equal(0, foreign.TotalOrders);
        Assert.Equal(0m, foreign.SalesTotal);
    }

    [Fact]
    public async Task Orders_view_alone_does_not_open_hourly_income()
    {
        var s = Build();
        SetUtc(7, 10);
        await OrdersSeed.CreatePendingAsync(s, "hour-perm");

        // Waiter/kitchen shape: orders.view without billing.view or
        // tenants.members.read — the summary's gate, denied.
        var waiter = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader,
            new FakeOrdersPermissionChecker(allowed: OrdersPermissionNames.View),
            _tenantStatus, _settings);
        var denied = await waiter.GetHourlyIncomeAsync(Day);
        Assert.False(denied.IsSuccess);
        Assert.Equal("orders.forbidden", denied.Failure!.Code);
        Assert.Equal(403, denied.Failure.HttpStatus);

        // Cashier shape: orders.view + billing.view — allowed, exactly
        // like the summary.
        var cashier = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader,
            new FakeOrdersPermissionChecker(allowed:
                [OrdersPermissionNames.View, OrdersPermissionNames.BillingView]),
            _tenantStatus, _settings);
        var allowed = await cashier.GetHourlyIncomeAsync(Day);
        Assert.True(allowed.IsSuccess, allowed.Failure?.Code);
        Assert.Equal(1, allowed.Value!.TotalOrders);
    }
}
