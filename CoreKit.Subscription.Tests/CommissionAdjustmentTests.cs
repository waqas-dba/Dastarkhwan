using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// BILL-05 commission adjustments (D-174): cumulative-target
/// refund reversals (worked pin T=999 C=24.98 refunds 333×3 →
/// 8.33/8.32/8.33), full/partial/multiple/out-of-order refunds,
/// zero-total/zero-commission/tiny-refund 0.00 receipts, the
/// §6.2 terminal classification table (shadow, waiting-on-
/// exception → recover/waive, outside interval, never completed
/// → completion drive, refund-before-accrual accrue-first,
/// pre-enablement refund), flag-off deferral + sweep catch-up,
/// sweep waiting-hold + lookback heal + idempotence, manual
/// credit/debit (§6.3 Live rule, idempotency, scope 404s, audit,
/// not flag-gated), pending-final from adjustments alone, and
/// the append-only save guard. SQLite leg: advisory-lock races
/// and RLS are PostgreSQL proofs (CommissionAdjustmentPgTests).
/// </summary>
public sealed class CommissionAdjustmentTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();
    private readonly Guid _branchId = Guid.NewGuid();
    private readonly Guid _otherBranchId = Guid.NewGuid();
    private readonly FakeScopeDirectory _directory = new();
    private readonly FakeFlags _flags = new();
    private readonly FakeFactsPort _facts = new();
    private readonly FakeRefundPort _refunds;
    private readonly CommissionBillingService _billing;
    private readonly CommissionAdjustmentService _adjustments;
    private readonly CommissionAccrualProcessor _processor;

    public CommissionAdjustmentTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant, _time);
        _db.Database.EnsureCreated();
        _directory.Tenants.Add(_tenantId);
        _directory.Tenants.Add(_otherTenantId);
        _directory.Branches[_branchId] = _tenantId;
        _directory.Branches[_otherBranchId] = _otherTenantId;
        _refunds = new FakeRefundPort(_facts);
        _billing = Billing(SubscriptionPermissionNames.PlatformCommissionManage,
            SubscriptionPermissionNames.PlatformManage);
        _adjustments = Adjustments(SubscriptionPermissionNames.PlatformCommissionManage,
            SubscriptionPermissionNames.PlatformManage);
        _processor = new CommissionAccrualProcessor(_db, _time, _flags, _facts,
            refundFacts: _refunds);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CommissionBillingService Billing(params string[] permissions)
        => new(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: permissions),
            _directory, _flags, _facts, refundFacts: _refunds);

    private CommissionAdjustmentService Adjustments(params string[] permissions)
        => new(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: permissions), _directory);

    private DateTime Now => _time.Now.UtcDateTime;
    private void Advance(TimeSpan by) => _time.Now += by;

    private void SeedEpisode(Guid tenantId)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Premium", Status = PlanStatus.Published, CreatedAtUtc = Now.AddDays(-90),
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "v1",
            MonthlyPrice = 5000, AnnualPrice = 50000, Currency = "PKR",
            Status = PlanStatus.Published,
            CreatedAtUtc = Now.AddDays(-90), PublishedAtUtc = Now.AddDays(-90),
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = 5000, Currency = "PKR",
            PlanNameSnapshot = "Premium", PlanVersionNumber = 1,
            StartsAtUtc = Now.AddDays(-30), CurrentPeriodStartsAtUtc = Now.AddDays(-30),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private void SeedPlatformRate(decimal rate)
    {
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Platform,
            RatePercent = rate, EffectiveFromUtc = Now.AddDays(-60),
            Reason = "test rate", CreatedBy = _actor, CreatedAtUtc = Now.AddDays(-60),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private async Task EnableLiveAsync(Guid? tenantId = null)
    {
        var result = await _billing.EnableAsync(tenantId ?? _tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.True(result.IsSuccess, result.Failure?.Message);
    }

    /// <summary>Flag on + platform rate + episode + Live interval,
    /// ready to accrue. Returns nothing; order facts are seeded
    /// per test so completion instants stay explicit.</summary>
    private async Task GoLiveAsync(decimal rate = 3m, Guid? tenantId = null)
    {
        var tenant = tenantId ?? _tenantId;
        _flags.On.Add(tenant);
        SeedPlatformRate(rate);
        SeedEpisode(tenant);
        await EnableLiveAsync(tenant);
    }

    private CommissionOrderFacts Facts(Guid orderId, Guid? tenantId = null,
        decimal? total = 1000m, string? currency = "PKR", DateTime? completedAt = null,
        Guid? branchId = null, bool completed = true)
        => new(orderId, tenantId ?? _tenantId, Guid.NewGuid(), branchId ?? _branchId,
            "DK-1", "Staff", "Takeaway", total, currency,
            completed ? completedAt ?? Now : null);

    private async Task<List<CommissionAdjustment>> AdjustmentRowsAsync()
        => await _db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id).ToListAsync();

    private async Task<List<SubscriptionAuditLog>> AuditRowsAsync()
        => await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .OrderBy(x => x.OccurredAtUtc).ToListAsync();

    // ------------------------------------------------------------------
    // Formula: partial / multiple / full / out-of-order
    // ------------------------------------------------------------------

    [Fact]
    public async Task Reversal_WorkedPin_ThreePartials_FootExactly_DuplicateHookOnce()
    {
        // Spec pin: T=999, rate 2.5% → C=24.98 (24.975 AwayFromZero).
        await GoLiveAsync(rate: 2.5m);
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 999m);
        var accrued = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("Accrued", accrued.Outcome);

        var amounts = new List<decimal>();
        for (var i = 0; i < 3; i++)
        {
            Advance(TimeSpan.FromHours(1));
            var paymentId = _refunds.AddRefund(orderId, 333m, Now);
            var results = await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId);
            var result = Assert.Single(results);
            Assert.Equal("ReversalRecorded", result.Outcome);
            amounts.Add(result.Amount!.Value);
            // Duplicate hook delivery: exactly-once, no second row.
            var duplicate = await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId);
            Assert.Equal("AlreadyRecorded", Assert.Single(duplicate).Outcome);
        }
        Assert.Equal(new[] { 8.33m, 8.32m, 8.33m }, amounts);

        var rows = await AdjustmentRowsAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(24.98m, rows.Sum(x => x.Amount));
        Assert.All(rows, row =>
        {
            Assert.Equal("RefundReversal", row.Kind);
            Assert.Equal(_branchId, row.BranchId);
            Assert.Equal(orderId, row.OrderId);
            Assert.NotNull(row.AccrualId);
            Assert.False(row.IsShadow);
            Assert.Null(row.Reason);
            Assert.Null(row.ActorId);
            Assert.Null(row.StatementId);
        });
        Assert.Equal(999m, rows[^1].CumulativeRefundedAfter);
        Assert.Equal(24.98m, rows[^1].CumulativeReversedAfter);

        // Sweep re-presents every refund row: nothing new.
        var sweep = await _processor.SweepAsync();
        Assert.Equal(0, sweep.RefundsRecorded);
        Assert.Equal(0, sweep.NewWork);
        Assert.Equal(3, (await AdjustmentRowsAsync()).Count);
    }

    [Fact]
    public async Task Reversal_FullRefundExact_PartialCollectedLeavesResidual()
    {
        await GoLiveAsync(); // 3%
        var fullId = Guid.NewGuid();
        _facts.ByOrder[fullId] = Facts(fullId, total: 1000m);
        await _processor.ProcessOrderAsync(_tenantId, fullId, Now);
        Advance(TimeSpan.FromHours(1));
        var fullPayment = _refunds.AddRefund(fullId, 1000m, Now);
        var full = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, fullId, fullPayment));
        Assert.Equal(30m, full.Amount); // exactly C, never more

        // Partly-uncollected order: refunds cap at collected, so
        // refunding all collected (400 of 1000) reverses only the
        // proportional share; residual commission stands (§6.1).
        var partialId = Guid.NewGuid();
        _facts.ByOrder[partialId] = Facts(partialId, total: 1000m);
        await _processor.ProcessOrderAsync(_tenantId, partialId, Now);
        var partialPayment = _refunds.AddRefund(partialId, 400m, Now);
        var partial = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, partialId, partialPayment));
        Assert.Equal(12m, partial.Amount);
    }

    [Fact]
    public async Task Reversal_OutOfOrderProcessing_TotalStillExact_NeverNegative()
    {
        await GoLiveAsync(rate: 2.5m);
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 999m);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        // All three refunds already recorded in Orders before any
        // processing: cumulative reads 999 whichever row is
        // presented first, so the first processed row carries the
        // whole reversal and the rest record 0.00 receipts.
        var p1 = _refunds.AddRefund(orderId, 333m, Now.AddHours(1));
        var p2 = _refunds.AddRefund(orderId, 333m, Now.AddHours(2));
        var p3 = _refunds.AddRefund(orderId, 333m, Now.AddHours(3));
        var second = Assert.Single(await _processor.ProcessRefundsAsync(_tenantId, orderId, p2));
        Assert.Equal(24.98m, second.Amount);
        var first = Assert.Single(await _processor.ProcessRefundsAsync(_tenantId, orderId, p1));
        Assert.Equal(0m, first.Amount);
        var third = Assert.Single(await _processor.ProcessRefundsAsync(_tenantId, orderId, p3));
        Assert.Equal(0m, third.Amount);
        var rows = await AdjustmentRowsAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(24.98m, rows.Sum(x => x.Amount));
        Assert.All(rows, row => Assert.True(row.Amount >= 0m));
    }

    [Fact]
    public async Task Reversal_ZeroTotal_ZeroCommission_TinyRefund_RecordZeroReceipts()
    {
        await GoLiveAsync(rate: 2.5m);
        var zeroTotalId = Guid.NewGuid();
        _facts.ByOrder[zeroTotalId] = Facts(zeroTotalId, total: 0m);
        await _processor.ProcessOrderAsync(_tenantId, zeroTotalId, Now);
        var zeroPayment = _refunds.AddRefund(zeroTotalId, 10m, Now);
        var zero = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, zeroTotalId, zeroPayment));
        Assert.Equal("ReversalRecorded", zero.Outcome);
        Assert.Equal(0m, zero.Amount);

        var tinyId = Guid.NewGuid();
        _facts.ByOrder[tinyId] = Facts(tinyId, total: 999m);
        await _processor.ProcessOrderAsync(_tenantId, tinyId, Now);
        var tinyPayment = _refunds.AddRefund(tinyId, 0.01m, Now);
        var tiny = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, tinyId, tinyPayment));
        Assert.Equal(0m, tiny.Amount); // proof of processing, §6.1
        Assert.Equal(2, (await AdjustmentRowsAsync()).Count);
    }

    [Fact]
    public async Task Reversal_ZeroRateAccrual_RecordsZero()
    {
        await GoLiveAsync(rate: 0m); // explicit 0% is a real rate
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        var paymentId = _refunds.AddRefund(orderId, 1000m, Now);
        var result = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId));
        Assert.Equal("ReversalRecorded", result.Outcome);
        Assert.Equal(0m, result.Amount);
    }

    // ------------------------------------------------------------------
    // §6.2 classification table
    // ------------------------------------------------------------------

    [Fact]
    public async Task Classification_ShadowAccrual_PostsShadowReversal_NeverPending()
    {
        _flags.On.Add(_tenantId);
        SeedPlatformRate(3m);
        SeedEpisode(_tenantId);
        var shadow = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "shadow first"));
        Assert.True(shadow.IsSuccess, shadow.Failure?.Message);
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        var paymentId = _refunds.AddRefund(orderId, 500m, Now);
        var result = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId));
        Assert.Equal(15m, result.Amount);
        var row = Assert.Single(await AdjustmentRowsAsync());
        Assert.True(row.IsShadow);
        var list = await _adjustments.ListAdjustmentsAsync(
            _tenantId, null, null, null, shadow: null, pending: true, 1, 20);
        Assert.Equal(0, list.Value!.TotalCount); // shadow is never pending money
    }

    [Fact]
    public async Task Classification_OpenException_Waits_RecoverDrivesReversal_SweepIdempotent()
    {
        _flags.On.Add(_tenantId);
        SeedEpisode(_tenantId);
        SeedPlatformRate(3m);
        await EnableLiveAsync();
        // Open OrderFactsMissing exception seeded directly
        // (operator queue state, the PG race-test precedent): the
        // waiting leg is what is under test, not how the exception
        // opened (BILL-04). Facts stay missing until recovery so
        // the sweep retry leg cannot auto-accrue it first.
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: null, completedAt: Now);
        var exceptionId = Guid.NewGuid();
        _db.CommissionExceptions.Add(new CommissionException
        {
            Id = exceptionId, TenantId = _tenantId, BranchId = _branchId,
            OrderId = orderId, OrderNumber = "DK-1", Channel = "Staff",
            OrderType = "Takeaway", OrderTotal = null, Currency = "PKR",
            CompletedAtUtc = Now, IsShadow = false, Reason = "OrderFactsMissing",
            Status = "Open", FirstSeenAtUtc = Now, LastSeenAtUtc = Now, AttemptCount = 1,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        Advance(TimeSpan.FromHours(1));
        var paymentId = _refunds.AddRefund(orderId, 1000m, Now);
        var waiting = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId));
        Assert.Equal("WaitingOnException", waiting.Outcome);
        Assert.Empty(await AdjustmentRowsAsync());

        var sweepWaiting = await _processor.SweepAsync();
        Assert.Equal(1, sweepWaiting.RefundsWaiting);
        Assert.Equal(0, sweepWaiting.RefundsRecorded);
        Assert.Empty(await AdjustmentRowsAsync());

        // Facts arrive complete; recovery accrual (override)
        // drives the refund itself (BILL-05 fix cycle P1), so
        // the reversal posts from the cumulative total at
        // recovery — the sweep afterwards records nothing new.
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completedAt: Now.AddHours(-1));
        var recovered = await _billing.RecoverExceptionAsync(exceptionId,
            new RecoverCommissionExceptionRequest("recover-1", "operator priced", 3m));
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);
        var row = Assert.Single(await AdjustmentRowsAsync());
        Assert.Equal(30m, row.Amount);
        var sweep = await _processor.SweepAsync();
        Assert.Equal(0, sweep.RefundsRecorded);
        Assert.Single(await AdjustmentRowsAsync());
        var again = await _processor.SweepAsync();
        Assert.Equal(0, again.RefundsRecorded);
        Assert.Equal(0, again.NewWork);
    }

    [Fact]
    public async Task Classification_CurrencyException_Waits_WaiveClosesTerminal()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, currency: "USD");
        var processed = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("ExceptionOpened", processed.Outcome);
        var paymentId = _refunds.AddRefund(orderId, 1000m, Now);
        var waiting = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId));
        Assert.Equal("WaitingOnException", waiting.Outcome);

        var exception = await _db.CommissionExceptions.IgnoreQueryFilters()
            .SingleAsync(x => x.OrderId == orderId);
        var waived = await _billing.WaiveExceptionAsync(exception.Id,
            new WaiveCommissionExceptionRequest("not rupees"));
        Assert.True(waived.IsSuccess, waived.Failure?.Message);
        var audit = (await AuditRowsAsync())
            .Single(x => x.Operation == "commission.exception_waived");
        Assert.Contains("waiting refund adjustment", audit.Reason);

        var terminal = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId));
        Assert.Equal("TerminalNoOp", terminal.Outcome);
        var sweep = await _processor.SweepAsync();
        Assert.Equal(0, sweep.RefundsWaiting);
        Assert.Empty(await AdjustmentRowsAsync());
    }

    [Fact]
    public async Task Classification_OutsideInterval_AndNeverCompleted_TerminalNoOps()
    {
        await GoLiveAsync();
        // Completed before the Live interval opened.
        var outsideId = Guid.NewGuid();
        _facts.ByOrder[outsideId] = Facts(outsideId, completedAt: Now.AddDays(-1));
        var outsidePayment = _refunds.AddRefund(outsideId, 1000m, Now);
        var outside = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, outsideId, outsidePayment));
        Assert.Equal("TerminalNoOp", outside.Outcome);

        // Never completed (pending/cancelled): refund before
        // completion is terminal for commission.
        var pendingId = Guid.NewGuid();
        _facts.ByOrder[pendingId] = Facts(pendingId, completed: false);
        var pendingPayment = _refunds.AddRefund(pendingId, 1000m, Now);
        var pending = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, pendingId, pendingPayment));
        Assert.Equal("TerminalNoOp", pending.Outcome);

        var sweep = await _processor.SweepAsync();
        Assert.Equal(0, sweep.RefundsWaiting);
        Assert.Equal(0, sweep.RefundsRecorded);
        Assert.Empty(await AdjustmentRowsAsync());
        Assert.Empty(await _db.CommissionAccruals.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Classification_RefundBeforeCompletion_CompletionDriveReverses()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        // Paid + refunded while still in progress, completes after.
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completed: false);
        var paymentId = _refunds.AddRefund(orderId, 250m, Now);
        var before = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId));
        Assert.Equal("TerminalNoOp", before.Outcome);
        Assert.Empty(await AdjustmentRowsAsync());

        Advance(TimeSpan.FromHours(2));
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completedAt: Now);
        var completed = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("Accrued", completed.Outcome);
        // Accrual-processing drive posted the reversal: 3% of the
        // 250 cumulative refund against C=30 on T=1000 → 7.50.
        var row = Assert.Single(await AdjustmentRowsAsync());
        Assert.Equal(7.50m, row.Amount);
        Assert.Equal(paymentId, row.OrderPaymentId);
    }

    [Fact]
    public async Task Classification_RefundBeforeAccrualProcessing_AccruesFirstSamePass()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completedAt: Now);
        // No completion-hook accrual yet; refund hook arrives first.
        var paymentId = _refunds.AddRefund(orderId, 1000m, Now.AddMinutes(5));
        var result = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId));
        Assert.Equal("ReversalRecorded", result.Outcome);
        Assert.Equal(30m, result.Amount);
        Assert.Single(await _db.CommissionAccruals.IgnoreQueryFilters().ToListAsync());
        Assert.Single(await AdjustmentRowsAsync());
    }

    [Fact]
    public async Task Classification_PreEnablementRefund_SweepFromEpochStillReverses()
    {
        // Refund recorded before commission was ever enabled, order
        // completes inside the later Live interval, accrual via
        // sweep (no completion hook): the refund stream scans from
        // the epoch, so the pre-enablement refund row is not lost.
        var orderId = Guid.NewGuid();
        var refundAt = Now.AddDays(-10);
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completed: false);
        _refunds.AddRefund(orderId, 500m, refundAt);
        await GoLiveAsync();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completedAt: Now);
        var sweep = await _processor.SweepAsync();
        Assert.Equal(1, sweep.Accrued);
        Assert.Equal(1, sweep.RefundsRecorded);
        var row = Assert.Single(await AdjustmentRowsAsync());
        Assert.Equal(15m, row.Amount);
    }

    [Fact]
    public async Task FlagOff_DefersReversal_SweepCatchUpOnRelease()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        _flags.On.Remove(_tenantId); // kill switch pause
        var paymentId = _refunds.AddRefund(orderId, 1000m, Now.AddHours(1));
        var deferred = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId));
        Assert.Equal("FlagOffDeferred", deferred.Outcome);
        Assert.Empty(await AdjustmentRowsAsync());
        var sweepOff = await _processor.SweepAsync();
        Assert.Equal(0, sweepOff.RefundsRecorded);
        Assert.Empty(await AdjustmentRowsAsync());

        _flags.On.Add(_tenantId);
        var sweepOn = await _processor.SweepAsync();
        Assert.Equal(1, sweepOn.RefundsRecorded);
        Assert.Equal(30m, Assert.Single(await AdjustmentRowsAsync()).Amount);
    }

    [Fact]
    public async Task Sweep_WaitingRowHoldsCursor_OtherTenantProgresses_LookbackHealsLateRow()
    {
        await GoLiveAsync();
        // Other tenant live too (own rate leg is the platform rate).
        _flags.On.Add(_otherTenantId);
        SeedEpisode(_otherTenantId);
        await EnableLiveAsync(_otherTenantId);

        // Tenant A: open exception + refund → waiting, holds cursor.
        var waitingOrder = Guid.NewGuid();
        _facts.ByOrder[waitingOrder] = Facts(waitingOrder, total: null, completedAt: Now);
        _db.CommissionExceptions.Add(new CommissionException
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, BranchId = _branchId,
            OrderId = waitingOrder, OrderNumber = "DK-1", Channel = "Staff",
            OrderType = "Takeaway", OrderTotal = null, Currency = "PKR",
            CompletedAtUtc = Now, IsShadow = false, Reason = "OrderFactsMissing",
            Status = "Open", FirstSeenAtUtc = Now, LastSeenAtUtc = Now, AttemptCount = 1,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        _refunds.AddRefund(waitingOrder, 1000m, Now.AddMinutes(1));

        // Tenant B: accrued + refund after the waiting row.
        var otherOrder = Guid.NewGuid();
        _facts.ByOrder[otherOrder] = Facts(otherOrder, tenantId: _otherTenantId,
            total: 2000m, completedAt: Now, branchId: _otherBranchId);
        await _processor.ProcessOrderAsync(_otherTenantId, otherOrder, Now);
        _refunds.AddRefund(otherOrder, 2000m, Now.AddMinutes(2));

        var sweep = await _processor.SweepAsync();
        Assert.Equal(1, sweep.RefundsWaiting);
        Assert.Equal(1, sweep.RefundsRecorded); // B not starved by A's wait
        var row = Assert.Single(await AdjustmentRowsAsync());
        Assert.Equal(_otherTenantId, row.TenantId);
        Assert.Equal(60m, row.Amount);

        // Late-committing refund row behind the progress cursor
        // (timestamp before B's row, inside the 7-day lookback):
        // the lookback slice heals it on the next pass. Cumulative
        // for B is now 2000+500; target caps at C=60, prior 60,
        // so the late row records a 0.00 receipt.
        var latePayment = _refunds.AddRefund(otherOrder, 500m, Now.AddMinutes(1).AddSeconds(30));
        var healed = await _processor.SweepAsync();
        Assert.Equal(1, healed.RefundsRecorded);
        var rows = await AdjustmentRowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(0m, rows.Single(x => x.OrderPaymentId == latePayment).Amount);
        Assert.Equal(60m, rows.Sum(x => x.Amount));
    }

    // ------------------------------------------------------------------
    // BILL-05 fix cycle P1: a refund scanned terminal before
    // completion sits behind the refund progress cursor; once it
    // also falls out of the 7-day refund lookback, no refund
    // stream will ever re-present it. Every accrual-creation /
    // heal path must therefore drive ProcessForOrderAsync for
    // that order, or the reversal is lost permanently (§6.2:
    // "cumulative refunded at accrual-processing time then drives
    // reversal normally" — whichever path does the accruing).
    // ------------------------------------------------------------------

    [Fact]
    public async Task PreCompletionRefund_FlagPauseOverLookback_SweepAccrualDrivesReversalOnce()
    {
        await GoLiveAsync(); // 3% on 1000 → C=30
        var orderId = Guid.NewGuid();
        // Refund recorded and scanned while the order is still in
        // progress: terminal no-op, refund cursor moves past it.
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completed: false);
        var paymentId = _refunds.AddRefund(orderId, 1000m, Now);
        var terminal = await _processor.SweepAsync();
        Assert.Equal(0, terminal.RefundsRecorded);
        Assert.Empty(await AdjustmentRowsAsync());

        // Flag pause: the order completes in-interval more than
        // 7 days after the refund, so the refund row is outside
        // the refund lookback when the deferred completion is
        // first swept — no refund cursor holds for it.
        _flags.On.Remove(_tenantId);
        Advance(TimeSpan.FromDays(8));
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completedAt: Now);
        var deferred = await _processor.SweepAsync();
        Assert.Equal(0, deferred.Accrued);
        Assert.True(deferred.DeferredFlagOff >= 1);
        Assert.Empty(await AdjustmentRowsAsync());

        // Release a day later: the held completed-orders cursor
        // accrues via the sweep scan, and that accrual must drive
        // the old refund row itself — the refund streams cannot
        // see it any more.
        Advance(TimeSpan.FromDays(1));
        _flags.On.Add(_tenantId);
        var catchUp = await _processor.SweepAsync();
        Assert.Equal(1, catchUp.Accrued);
        Assert.Equal(1, catchUp.RefundsRecorded);
        var row = Assert.Single(await AdjustmentRowsAsync());
        Assert.Equal(30m, row.Amount);
        Assert.Equal(paymentId, row.OrderPaymentId);

        var again = await _processor.SweepAsync();
        Assert.Equal(0, again.RefundsRecorded);
        Assert.Single(await AdjustmentRowsAsync());
    }

    [Fact]
    public async Task PreCompletionRefund_ExceptionAtCompletion_RetryAccrualDrivesReversal()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completed: false);
        var paymentId = _refunds.AddRefund(orderId, 1000m, Now);
        await _processor.SweepAsync(); // terminal scan, cursor past

        // Completion with missing facts opens an exception; the
        // refund row is already behind both refund cursors'
        // reach once the lookback expires.
        Advance(TimeSpan.FromHours(1));
        var completedAt = Now;
        _facts.ByOrder[orderId] = Facts(orderId, total: null, completedAt: completedAt);
        var opened = await _processor.ProcessOrderAsync(_tenantId, orderId, completedAt);
        Assert.Equal("ExceptionOpened", opened.Outcome);

        // Facts arrive complete >7 days after the refund: the
        // exception-retry leg accrues, and must drive the refund.
        Advance(TimeSpan.FromDays(8));
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completedAt: completedAt);
        var sweep = await _processor.SweepAsync();
        Assert.Equal(1, sweep.Accrued);
        Assert.Equal(1, sweep.RefundsRecorded);
        var row = Assert.Single(await AdjustmentRowsAsync());
        Assert.Equal(30m, row.Amount);
        Assert.Equal(paymentId, row.OrderPaymentId);
        var exception = await _db.CommissionExceptions.IgnoreQueryFilters()
            .SingleAsync(x => x.OrderId == orderId);
        Assert.Equal("Resolved", exception.Status);

        var again = await _processor.SweepAsync();
        Assert.Equal(0, again.RefundsRecorded);
        Assert.Single(await AdjustmentRowsAsync());
    }

    [Fact]
    public async Task PreCompletionRefund_ExceptionAtCompletion_RecoverAfterLookbackDrivesReversal()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completed: false);
        var paymentId = _refunds.AddRefund(orderId, 1000m, Now);
        await _processor.SweepAsync(); // terminal scan, cursor past

        Advance(TimeSpan.FromHours(1));
        var completedAt = Now;
        _facts.ByOrder[orderId] = Facts(orderId, total: null, completedAt: completedAt);
        var opened = await _processor.ProcessOrderAsync(_tenantId, orderId, completedAt);
        Assert.Equal("ExceptionOpened", opened.Outcome);
        var exception = await _db.CommissionExceptions.IgnoreQueryFilters()
            .SingleAsync(x => x.OrderId == orderId);

        // Operator recovery more than 7 days after the refund:
        // the refund row is behind the progress cursor and
        // outside the lookback, and resolving the exception
        // removes the waiting state that held any cursor — so
        // recovery itself must drive the reversal, with no
        // sweep in between.
        Advance(TimeSpan.FromDays(8));
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completedAt: completedAt);
        var recovered = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("recover-late", "operator priced", 3m));
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);
        var row = Assert.Single(await AdjustmentRowsAsync());
        Assert.Equal(30m, row.Amount);
        Assert.Equal(paymentId, row.OrderPaymentId);

        // Idempotent replay drives again: still exactly one
        // reversal; a later sweep records nothing new.
        var replay = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("recover-late", "operator priced", 3m));
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Single(await AdjustmentRowsAsync());
        var sweep = await _processor.SweepAsync();
        Assert.Equal(0, sweep.RefundsRecorded);
        Assert.Single(await AdjustmentRowsAsync());
    }

    [Fact]
    public async Task PreCompletionRefund_DuplicateDrivesAfterSweepAccrual_Idempotent()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completed: false);
        var paymentId = _refunds.AddRefund(orderId, 1000m, Now);
        await _processor.SweepAsync(); // terminal scan, cursor past

        // Completion hook missed; accrual lands via sweep scan
        // after the refund lookback has expired.
        Advance(TimeSpan.FromDays(8));
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completedAt: Now);
        var sweep = await _processor.SweepAsync();
        Assert.Equal(1, sweep.Accrued);
        Assert.Equal(1, sweep.RefundsRecorded);
        Assert.Equal(30m, Assert.Single(await AdjustmentRowsAsync()).Amount);

        // Every duplicate drive — completion re-presentation
        // (AlreadyAccrued), refund hook replay, another sweep —
        // is exactly-once: still one reversal row.
        var duplicateCompletion = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("AlreadyAccrued", duplicateCompletion.Outcome);
        var duplicateRefund = Assert.Single(
            await _processor.ProcessRefundsAsync(_tenantId, orderId, paymentId));
        Assert.Equal("AlreadyRecorded", duplicateRefund.Outcome);
        var duplicateSweep = await _processor.SweepAsync();
        Assert.Equal(0, duplicateSweep.RefundsRecorded);
        var row = Assert.Single(await AdjustmentRowsAsync());
        Assert.Equal(30m, row.Amount);
        Assert.Equal(paymentId, row.OrderPaymentId);
    }

    // ------------------------------------------------------------------
    // Manual adjustments (§6.3)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Manual_CreateReplayConflict_AuditOnce_ListDetailFilters()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        var accrual = await _db.CommissionAccruals.IgnoreQueryFilters().SingleAsync();

        var request = new CreateCommissionAdjustmentRequest(
            "ManualCredit", 10m, "goodwill correction", "manual-1",
            AccrualId: accrual.Id);
        var created = await _adjustments.CreateManualAdjustmentAsync(_tenantId, request);
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Equal("ManualCredit", created.Value!.Kind);
        Assert.Equal(10m, created.Value.Amount);
        Assert.Equal(_branchId, created.Value.BranchId); // from the accrual
        Assert.Equal(orderId, created.Value.OrderId);
        Assert.Equal(_actor, created.Value.ActorId);
        Assert.False(created.Value.IsShadow);
        Assert.Null(created.Value.StatementId);

        var replay = await _adjustments.CreateManualAdjustmentAsync(_tenantId, request);
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Equal(created.Value.Id, replay.Value!.Id);
        Assert.Single(await AdjustmentRowsAsync());
        Assert.Single(await AuditRowsAsync(),
            x => x.Operation == "commission.adjustment_created");

        var conflict = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            request with { Amount = 11m });
        Assert.False(conflict.IsSuccess);
        Assert.Equal("subscription.idempotency_conflict", conflict.Failure!.Code);
        Assert.Equal(409, conflict.Failure.HttpStatus);
        Assert.Single(await AdjustmentRowsAsync());

        var debit = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest(
                "ManualDebit", 2.50m, "undercharged", "manual-2", BranchId: _branchId));
        Assert.True(debit.IsSuccess, debit.Failure?.Message);

        var pending = await _adjustments.ListAdjustmentsAsync(
            _tenantId, null, null, null, null, pending: true, 1, 20);
        Assert.Equal(2, pending.Value!.TotalCount);
        var byAccrual = await _adjustments.ListAdjustmentsAsync(
            _tenantId, null, accrual.Id, null, null, null, 1, 20);
        Assert.Equal(1, byAccrual.Value!.TotalCount);
        var byKind = await _adjustments.ListAdjustmentsAsync(
            _tenantId, "ManualDebit", null, null, null, null, 1, 20);
        Assert.Equal(1, byKind.Value!.TotalCount);
        var badKind = await _adjustments.ListAdjustmentsAsync(
            _tenantId, "Nope", null, null, null, null, 1, 20);
        Assert.Equal("subscription.validation", badKind.Failure!.Code);

        var detail = await _adjustments.GetAdjustmentAsync(_tenantId, created.Value.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Message);
        var crossTenant = await _adjustments.GetAdjustmentAsync(
            _otherTenantId, created.Value.Id);
        Assert.Equal(404, crossTenant.Failure!.HttpStatus);
    }

    [Fact]
    public async Task Manual_LiveRule_ShadowOnlyAndNeverLiveRefuse_PastLiveAllowed_NotFlagGated()
    {
        // Never live.
        var never = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualCredit", 5m, "fix", "k-never"));
        Assert.Equal("subscription.commission_not_live", never.Failure!.Code);
        Assert.Equal(409, never.Failure.HttpStatus);

        // Shadow only.
        var shadow = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "shadow"));
        Assert.True(shadow.IsSuccess, shadow.Failure?.Message);
        var shadowOnly = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualCredit", 5m, "fix", "k-shadow"));
        Assert.Equal("subscription.commission_not_live", shadowOnly.Failure!.Code);
        Assert.Empty(await AdjustmentRowsAsync());

        // Go live, then disable + flag off: past Live still allows
        // the operator correction (supplemental-final money), and
        // the flag does not gate it.
        _flags.On.Add(_tenantId);
        SeedPlatformRate(3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        await _billing.DisableAsync(_tenantId, new DisableCommissionRequest("stop"));
        _flags.On.Remove(_tenantId);
        var pastLive = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualCredit", 5m, "fix", "k-past"));
        Assert.True(pastLive.IsSuccess, pastLive.Failure?.Message);
        Assert.Single(await AdjustmentRowsAsync());
    }

    [Fact]
    public async Task Manual_ScopeAndShapeGuards()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        var accrual = await _db.CommissionAccruals.IgnoreQueryFilters().SingleAsync();

        // Unknown tenant / foreign branch / foreign accrual: 404,
        // no row, no audit.
        var unknownTenant = await _adjustments.CreateManualAdjustmentAsync(Guid.NewGuid(),
            new CreateCommissionAdjustmentRequest("ManualCredit", 5m, "fix", "k1"));
        Assert.Equal(404, unknownTenant.Failure!.HttpStatus);
        var foreignBranch = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest(
                "ManualCredit", 5m, "fix", "k2", BranchId: _otherBranchId));
        Assert.Equal("subscription.branch_not_found", foreignBranch.Failure!.Code);
        var foreignAccrual = await _adjustments.CreateManualAdjustmentAsync(_otherTenantId,
            new CreateCommissionAdjustmentRequest(
                "ManualCredit", 5m, "fix", "k3", AccrualId: accrual.Id));
        Assert.Equal(404, foreignAccrual.Failure!.HttpStatus);

        // Branch/accrual mismatch.
        var otherBranch = Guid.NewGuid();
        _directory.Branches[otherBranch] = _tenantId;
        var mismatch = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest(
                "ManualCredit", 5m, "fix", "k4", BranchId: otherBranch,
                AccrualId: accrual.Id));
        Assert.Equal("subscription.validation", mismatch.Failure!.Code);

        // Shape: reversal kind, zero amount, 3dp, missing reason/key.
        foreach (var bad in new[]
                 {
                     new CreateCommissionAdjustmentRequest("RefundReversal", 5m, "fix", "k5"),
                     new CreateCommissionAdjustmentRequest("ManualCredit", 0m, "fix", "k6"),
                     new CreateCommissionAdjustmentRequest("ManualCredit", 1.234m, "fix", "k7"),
                     new CreateCommissionAdjustmentRequest("ManualCredit", 5m, " ", "k8"),
                     new CreateCommissionAdjustmentRequest("ManualCredit", 5m, "fix", " "),
                 })
        {
            var refused = await _adjustments.CreateManualAdjustmentAsync(_tenantId, bad);
            Assert.Equal("subscription.validation", refused.Failure!.Code);
        }
        Assert.Empty(await AdjustmentRowsAsync());
        Assert.DoesNotContain(await AuditRowsAsync(),
            x => x.Operation == "commission.adjustment_created");

        // Permission: subscriptions key reads, cannot create.
        var subscriptionsOnly = Adjustments(SubscriptionPermissionNames.PlatformManage);
        var denied = await subscriptionsOnly.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualCredit", 5m, "fix", "k9"));
        Assert.Equal(403, denied.Failure!.HttpStatus);
        var read = await subscriptionsOnly.ListAdjustmentsAsync(
            _tenantId, null, null, null, null, null, 1, 20);
        Assert.True(read.IsSuccess, read.Failure?.Message);
    }

    [Fact]
    public async Task Manual_ShadowAccrualLinkRefused_PendingFinalFromAdjustmentAlone()
    {
        await GoLiveAsync();
        // Adjustment alone (no accruals) owes a final on disable,
        // issued in the BILL-06 close attempt.
        var created = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualDebit", 7m, "correction", "k-final"));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Advance(TimeSpan.FromMinutes(1));
        var disabled = await _billing.DisableAsync(
            _tenantId, new DisableCommissionRequest("close"));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);
        Assert.Equal("issued", disabled.Value!.FinalStatement);
        var statement = Assert.Single(await _db.CommissionStatements
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal("Final", statement.Kind);
        Assert.Equal(7m, statement.PreCreditNetAmount);

        // Shadow accrual cannot carry a money correction.
        var shadowTenant = _otherTenantId;
        _flags.On.Add(shadowTenant);
        SeedEpisode(shadowTenant);
        var shadow = await _billing.EnableAsync(shadowTenant,
            new EnableCommissionRequest("Shadow", "shadow"));
        Assert.True(shadow.IsSuccess, shadow.Failure?.Message);
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, tenantId: shadowTenant,
            total: 1000m, branchId: _otherBranchId);
        await _processor.ProcessOrderAsync(shadowTenant, orderId, Now);
        var shadowAccrual = await _db.CommissionAccruals.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == shadowTenant);
        Assert.True(shadowAccrual.IsShadow);
        // Tenant has no Live interval either; the Live rule fires
        // first — either way 409 commission_not_live, no row.
        var refused = await _adjustments.CreateManualAdjustmentAsync(shadowTenant,
            new CreateCommissionAdjustmentRequest(
                "ManualCredit", 5m, "fix", "k-shadow-link", AccrualId: shadowAccrual.Id));
        Assert.Equal("subscription.commission_not_live", refused.Failure!.Code);
    }

    // ------------------------------------------------------------------
    // Save guard
    // ------------------------------------------------------------------

    [Fact]
    public async Task SaveGuard_AppendOnly_ClaimStampRules()
    {
        await GoLiveAsync();
        var created = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualCredit", 5m, "fix", "k-guard"));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        var id = created.Value!.Id;

        var tracked = await _db.CommissionAdjustments.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == id);
        tracked.Amount = 999m;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();

        tracked = await _db.CommissionAdjustments.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == id);
        _db.CommissionAdjustments.Remove(tracked);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();

        // Born claimed is refused.
        _db.CommissionAdjustments.Add(new CommissionAdjustment
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Kind = "ManualCredit",
            IdempotencyKey = "k-born-claimed", Amount = 1m, Currency = "PKR",
            Reason = "fix", CreatedAtUtc = Now,
            StatementId = Guid.NewGuid(), StatementedAtUtc = Now,
        });
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();

        // Paired claim stamp once is the one legal mutation;
        // re-claim/unclaim refused. BILL-06 claim FK: the stamp
        // names a real same-tenant statement.
        var statement = new CommissionStatement
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = (await _db.Subscriptions.IgnoreQueryFilters()
                .AsNoTracking().SingleAsync()).Id,
            Kind = "Canonical", OperationKey = "guard-test",
            PeriodStartUtc = Now.AddDays(-30), PeriodEndUtc = Now,
            Currency = "PKR", Status = "Issued",
            IssuanceState = "NotRequired", IssuedAtUtc = Now,
        };
        _db.CommissionStatements.Add(statement);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        tracked = await _db.CommissionAdjustments.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == id);
        tracked.StatementId = statement.Id;
        tracked.StatementedAtUtc = Now;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        tracked = await _db.CommissionAdjustments.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == id);
        tracked.StatementId = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();
    }

    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    private sealed class FakeFlags : IFeatureFlagEvaluator
    {
        public HashSet<Guid> On { get; } = new();
        public Task<bool> IsEnabledAsync(string key, Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(key == KnownFeatureFlags.SubscriptionCommission
                && On.Contains(tenantId));
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId, "Development", 1,
                new Dictionary<string, bool>
                {
                    [KnownFeatureFlags.SubscriptionCommission] = On.Contains(tenantId),
                }));
    }

    private sealed class FakeFactsPort : ICommissionOrderFactsPort
    {
        public Dictionary<Guid, CommissionOrderFacts> ByOrder { get; } = new();

        public Task<CommissionOrderFacts?> GetAsync(Guid orderId, CancellationToken ct = default)
            => Task.FromResult(ByOrder.GetValueOrDefault(orderId));

        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
        {
            var history = ByOrder.Values
                .Where(x => x.CompletedAtUtc is { } c && c >= fromUtc)
                .Select(x => (x.OrderId, CompletedAtUtc: x.CompletedAtUtc!.Value, Facts: x))
                .Where(x => afterCompletedAtUtc is null || afterOrderId is null
                    || x.CompletedAtUtc > afterCompletedAtUtc.Value
                    || (x.CompletedAtUtc == afterCompletedAtUtc.Value
                        && string.CompareOrdinal(
                            x.OrderId.ToString("N"), afterOrderId.Value.ToString("N")) > 0))
                .OrderBy(x => x.CompletedAtUtc)
                .ThenBy(x => x.OrderId.ToString("N"), StringComparer.Ordinal)
                .Take(take)
                .ToList();
            return Task.FromResult(new CommissionOrderFactsPage(
                history.Select(x => x.Facts).ToList(),
                history.Count == 0 ? null : history[^1].CompletedAtUtc,
                history.Count == 0 ? null : history[^1].OrderId,
                history.Count));
        }

        public Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
        {
            var history = ByOrder.Values
                .Where(x => x.TenantId == tenantId
                    && x.CompletedAtUtc is { } c && c >= fromUtc && c < toUtcExclusive)
                .Select(x => (x.OrderId, CompletedAtUtc: x.CompletedAtUtc!.Value, Facts: x))
                .Where(x => afterCompletedAtUtc is null || afterOrderId is null
                    || x.CompletedAtUtc > afterCompletedAtUtc.Value
                    || (x.CompletedAtUtc == afterCompletedAtUtc.Value
                        && string.CompareOrdinal(
                            x.OrderId.ToString("N"), afterOrderId.Value.ToString("N")) > 0))
                .OrderBy(x => x.CompletedAtUtc)
                .ThenBy(x => x.OrderId.ToString("N"), StringComparer.Ordinal)
                .Take(take)
                .ToList();
            return Task.FromResult(new CommissionOrderFactsPage(
                history.Select(x => x.Facts).ToList(),
                history.Count == 0 ? null : history[^1].CompletedAtUtc,
                history.Count == 0 ? null : history[^1].OrderId,
                history.Count));
        }
    }

    /// <summary>Refund rows with Orders semantics: cumulative is
    /// the order's current refunded total at read time (sum of all
    /// rows recorded so far for the order), order legs from the
    /// facts fake. Keyset order is (RefundedAtUtc, payment id
    /// "N" ordinal), the database uuid order.</summary>
    private sealed class FakeRefundPort(FakeFactsPort facts) : ICommissionRefundFactsPort
    {
        private readonly List<(Guid PaymentId, Guid OrderId, decimal Amount, DateTime AtUtc)>
            _rows = new();

        public Guid AddRefund(Guid orderId, decimal amount, DateTime atUtc)
        {
            var paymentId = Guid.NewGuid();
            _rows.Add((paymentId, orderId, amount, atUtc));
            return paymentId;
        }

        private CommissionRefundFacts Map(
            (Guid PaymentId, Guid OrderId, decimal Amount, DateTime AtUtc) row)
        {
            var order = facts.ByOrder.GetValueOrDefault(row.OrderId);
            var cumulative = _rows.Where(x => x.OrderId == row.OrderId).Sum(x => x.Amount);
            return new CommissionRefundFacts(row.PaymentId, row.OrderId,
                order?.TenantId, order?.BranchId, row.Amount, cumulative, row.AtUtc,
                order?.Total, order?.Currency, order?.CompletedAtUtc);
        }

        public Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CommissionRefundFacts>>(_rows
                .Where(x => x.OrderId == orderId)
                .OrderBy(x => x.AtUtc)
                .ThenBy(x => x.PaymentId.ToString("N"), StringComparer.Ordinal)
                .Select(Map).ToList());

        public Task<CommissionRefundFactsPage> ListRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
        {
            var page = _rows
                .Where(x => x.AtUtc >= fromUtc)
                .Where(x => afterRefundedAtUtc is null || afterOrderPaymentId is null
                    || x.AtUtc > afterRefundedAtUtc.Value
                    || (x.AtUtc == afterRefundedAtUtc.Value
                        && string.CompareOrdinal(x.PaymentId.ToString("N"),
                            afterOrderPaymentId.Value.ToString("N")) > 0))
                .OrderBy(x => x.AtUtc)
                .ThenBy(x => x.PaymentId.ToString("N"), StringComparer.Ordinal)
                .Take(take)
                .ToList();
            return Task.FromResult(new CommissionRefundFactsPage(
                page.Select(Map).ToList(),
                page.Count == 0 ? null : page[^1].AtUtc,
                page.Count == 0 ? null : page[^1].PaymentId,
                page.Count));
        }

        public Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc,
            DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
        {
            var page = _rows
                .Where(x => x.AtUtc >= fromUtc
                    && facts.ByOrder.TryGetValue(x.OrderId, out var order)
                    && order.TenantId == tenantId)
                .Where(x => afterRefundedAtUtc is null || afterOrderPaymentId is null
                    || x.AtUtc > afterRefundedAtUtc.Value
                    || (x.AtUtc == afterRefundedAtUtc.Value
                        && string.CompareOrdinal(x.PaymentId.ToString("N"),
                            afterOrderPaymentId.Value.ToString("N")) > 0))
                .OrderBy(x => x.AtUtc)
                .ThenBy(x => x.PaymentId.ToString("N"), StringComparer.Ordinal)
                .Take(take)
                .ToList();
            return Task.FromResult(new CommissionRefundFactsPage(
                page.Select(Map).ToList(),
                page.Count == 0 ? null : page[^1].AtUtc,
                page.Count == 0 ? null : page[^1].PaymentId,
                page.Count));
        }
    }

    private sealed class FakeScopeDirectory : ICommissionScopeDirectory
    {
        public HashSet<Guid> Tenants { get; } = new();
        public Dictionary<Guid, Guid> Branches { get; } = new();

        public Task<bool> TenantExistsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(Tenants.Contains(tenantId));

        public Task<bool> BranchBelongsToTenantAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult(Branches.TryGetValue(branchId, out var owner) && owner == tenantId);
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id;
            Id = tenantId;
            return new Restore(this, previous);
        }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
        { public void Dispose() => tenant.Id = previous; }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
