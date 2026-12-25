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
/// BILL-04 commission accrual + exceptions, dark (D-174): enablement
/// intervals and Live preconditions, interval-structural zero
/// backfill both directions, flag-pause deferral + catch-up, shadow
/// accrual, explicit 0%, per-order AwayFromZero rounding, exception
/// precedence (Facts → Currency → NoRate), CurrencyMismatch
/// waive-only, per-exception recovery (re-resolve as-at completion /
/// override / waive, idempotent), episode capture P0-2, sweep
/// cursor/lookback/deferred-hold, final-statement pending states,
/// effective-rate preview chain, and the append-only save guard.
/// SQLite leg: advisory-lock serialization and RLS are PostgreSQL
/// proofs (throwaway PG16 harness + PostgresSecurity inventory);
/// everything asserted here is provider-independent behaviour.
/// </summary>
public sealed class CommissionAccrualTests : IDisposable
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
    private readonly FakeScopeDirectory _directory = new();
    private readonly FakeFlags _flags = new();
    private readonly FakeFactsPort _facts = new();
    // BILL-07: pre-statement drain fails closed without a refund
    // port (facts-port parity); the harness supplies an empty one.
    private readonly EmptyRefundPort _refunds = new();
    private readonly CommissionBillingService _billing;
    private readonly CommissionAccrualProcessor _processor;

    public CommissionAccrualTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant, _time);
        _db.Database.EnsureCreated();
        _directory.Tenants.Add(_tenantId);
        _directory.Tenants.Add(_otherTenantId);
        _directory.Branches[_branchId] = _tenantId;
        _billing = Billing(SubscriptionPermissionNames.PlatformCommissionManage,
            SubscriptionPermissionNames.PlatformManage);
        _processor = new CommissionAccrualProcessor(_db, _time, _flags, _facts,
            refundFacts: _refunds);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CommissionBillingService Billing(params string[] permissions)
        => new(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: permissions),
            _directory, _flags, _facts, refundFacts: _refunds);

    private DateTime Now => _time.Now.UtcDateTime;
    private void Advance(TimeSpan by) => _time.Now += by;

    private (Guid PlanId, Guid VersionId, Guid SubscriptionId) SeedEpisode(
        Guid tenantId, decimal? planRate = null, SubscriptionStatus status = SubscriptionStatus.Active,
        DateTime? startsAt = null, DateTime? cancelledAt = null)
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
            CommissionRatePercent = planRate, Status = PlanStatus.Published,
            CreatedAtUtc = Now.AddDays(-90), PublishedAtUtc = Now.AddDays(-90),
        };
        var episode = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = status, BillingCycle = BillingCycle.Monthly,
            AgreedPrice = 5000, Currency = "PKR", PlanNameSnapshot = "Premium",
            PlanVersionNumber = 1, StartsAtUtc = startsAt ?? Now.AddDays(-30),
            CurrentPeriodStartsAtUtc = startsAt ?? Now.AddDays(-30),
            CancelledAtUtc = cancelledAt,
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return (plan.Id, version.Id, episode.Id);
    }

    private void SeedRate(string scope, Guid? tenantId, Guid? branchId, decimal rate,
        DateTime? from = null, DateTime? to = null)
    {
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(),
            Scope = Enum.Parse<CommissionRateScope>(scope),
            TenantId = tenantId, BranchId = branchId, RatePercent = rate,
            EffectiveFromUtc = from ?? Now.AddDays(-60), EffectiveToUtc = to,
            Reason = "test rate", CreatedBy = _actor, CreatedAtUtc = Now.AddDays(-60),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private CommissionOrderFacts Facts(Guid orderId, Guid? tenantId = null,
        decimal? total = 1000m, string? currency = "PKR", DateTime? completedAt = null,
        Guid? branchId = null, string orderNumber = "DK-1")
        => new(orderId, tenantId ?? _tenantId, Guid.NewGuid(), branchId ?? _branchId,
            orderNumber, "Staff", "Takeaway", total, currency, completedAt ?? Now);

    private async Task EnableLiveAsync(Guid? tenantId = null)
    {
        var result = await _billing.EnableAsync(tenantId ?? _tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.True(result.Value!.Changed);
    }

    private async Task<List<CommissionAccrual>> AccrualsAsync()
        => await _db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .OrderBy(x => x.CompletedAtUtc).ToListAsync();
    private async Task<List<CommissionException>> ExceptionsAsync()
        => await _db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .OrderBy(x => x.FirstSeenAtUtc).ToListAsync();
    private async Task<List<SubscriptionAuditLog>> AuditRowsAsync()
        => await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .OrderBy(x => x.OccurredAtUtc).ToListAsync();

    // ------------------------------------------------------------------
    // Enablement preconditions + idempotence
    // ------------------------------------------------------------------

    [Fact]
    public async Task LiveEnable_PreconditionsInOrder_FlagThenRateThenEpisode()
    {
        // Flag off first, even with no rate and no episode.
        var flagOff = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.False(flagOff.IsSuccess);
        Assert.Equal("subscription.commission_disabled", flagOff.Failure!.Code);
        Assert.Equal(409, flagOff.Failure.HttpStatus);

        _flags.On.Add(_tenantId);
        var noRate = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.Equal("subscription.commission_rate_not_configured", noRate.Failure!.Code);

        SeedRate("Platform", null, null, 3m);
        var noEpisode = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.Equal("subscription.not_found", noEpisode.Failure!.Code);
        Assert.Empty(await _db.CommissionEnablements.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await AuditRowsAsync());

        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        var audit = Assert.Single(await AuditRowsAsync());
        Assert.Equal("commission.enabled", audit.Operation);
        Assert.Equal(_tenantId, audit.TenantId);

        // Same-mode replay: changed=false, no churn, no audit —
        // even after the flag turns off (preconditions not re-checked).
        _flags.On.Remove(_tenantId);
        var replay = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "again"));
        Assert.True(replay.IsSuccess);
        Assert.False(replay.Value!.Changed);
        Assert.Single(await _db.CommissionEnablements.IgnoreQueryFilters().ToListAsync());
        Assert.Single(await AuditRowsAsync());
    }

    [Fact]
    public async Task ShadowEnable_NoPreconditions_Warns_UnknownTenant404_WriteGuard()
    {
        var shadow = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "shadow first"));
        Assert.True(shadow.IsSuccess, shadow.Failure?.Message);
        Assert.Equal(2, shadow.Value!.Warnings.Count); // flag off + no rate

        var unknown = await _billing.EnableAsync(Guid.NewGuid(),
            new EnableCommissionRequest("Shadow", "who"));
        Assert.Equal(404, unknown.Failure!.HttpStatus);
        Assert.Equal("subscription.tenant_not_found", unknown.Failure.Code);

        var subscriptionsOnly = Billing(SubscriptionPermissionNames.PlatformManage);
        var denied = await subscriptionsOnly.EnableAsync(_otherTenantId,
            new EnableCommissionRequest("Shadow", "no key"));
        Assert.Equal(403, denied.Failure!.HttpStatus);
        // Reads accept either platform key.
        var read = await subscriptionsOnly.GetEffectiveRateAsync(_tenantId, null, null, null);
        Assert.True(read.IsSuccess, read.Failure?.Message);

        var badMode = await _billing.EnableAsync(_otherTenantId,
            new EnableCommissionRequest("Paused", "nope"));
        Assert.Equal("subscription.validation", badMode.Failure!.Code);
    }

    [Fact]
    public async Task Disable_IdempotentNoOp_AndAlwaysSucceedsWhileFlagKilled()
    {
        var noop = await _billing.DisableAsync(_tenantId, new DisableCommissionRequest("stop"));
        Assert.True(noop.IsSuccess);
        Assert.False(noop.Value!.Changed);
        Assert.Equal("none", noop.Value.FinalStatement);
        Assert.Empty(await AuditRowsAsync());

        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        _flags.On.Remove(_tenantId); // kill switch engaged
        var disabled = await _billing.DisableAsync(_tenantId, new DisableCommissionRequest("stop now"));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);
        Assert.True(disabled.Value!.Changed);
        Assert.NotNull(disabled.Value.Enablement!.ToUtc);
    }

    // Same-instant close on PostgreSQL: timestamptz resolves to
    // 1µs, so a close 1 tick (100ns) past FromUtc rounds back to
    // FromUtc on store and CK_SUB_CommissionEnablements_Interval
    // (ToUtc > FromUtc) refuses the save — SQLite stores the tick
    // and never catches it. The close floor is FromUtc + 10 ticks
    // (exactly 1µs); both tests keep the clock frozen at the
    // enable instant and re-read the stored rows.
    [Fact]
    public async Task SameInstantEnableDisable_Postgres_StoredToAfterFrom()
    {
        if (!_testDb.IsPostgres) return;
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();

        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("stop same instant"));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);
        Assert.True(disabled.Value!.Changed);

        _db.ChangeTracker.Clear();
        var row = Assert.Single(await _db.CommissionEnablements
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == _tenantId).ToListAsync());
        Assert.Equal(Now, row.FromUtc);
        Assert.NotNull(row.ToUtc);
        Assert.True(row.ToUtc!.Value > row.FromUtc);
        Assert.Equal(row.FromUtc.AddTicks(10), row.ToUtc.Value);
    }

    [Fact]
    public async Task SameInstantLiveToShadow_Postgres_SuccessorHalfOpenNoOverlap()
    {
        if (!_testDb.IsPostgres) return;
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();

        var shadow = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "shadow same instant"));
        Assert.True(shadow.IsSuccess, shadow.Failure?.Message);
        Assert.True(shadow.Value!.Changed);

        _db.ChangeTracker.Clear();
        var rows = await _db.CommissionEnablements
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == _tenantId)
            .OrderBy(x => x.FromUtc).ToListAsync();
        Assert.Equal(2, rows.Count);
        var (live, successor) = (rows[0], rows[1]);
        Assert.Equal("Live", live.Mode);
        Assert.Equal("Shadow", successor.Mode);
        Assert.Equal(Now, live.FromUtc);
        Assert.NotNull(live.ToUtc);
        Assert.True(live.ToUtc!.Value > live.FromUtc);
        Assert.Equal(live.FromUtc.AddTicks(10), live.ToUtc.Value);
        // Successor opens exactly at the close instant: half-open
        // [FromUtc, ToUtc) intervals, no overlap and no gap.
        Assert.Equal(live.ToUtc.Value, successor.FromUtc);
        Assert.Null(successor.ToUtc);
        Assert.False(live.FromUtc < (successor.ToUtc ?? DateTime.MaxValue)
            && successor.FromUtc < live.ToUtc.Value);
    }

    // ------------------------------------------------------------------
    // Accrual correctness
    // ------------------------------------------------------------------

    [Fact]
    public async Task Accrual_LiveInterval_SnapshotRounding_DuplicateHookExactlyOnce()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        var (_, versionId, subscriptionId) = SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromHours(1));

        var orderId = Guid.NewGuid();
        var facts = Facts(orderId, total: 999m);
        _facts.ByOrder[orderId] = facts;
        var first = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("Accrued", first.Outcome);
        // Duplicate hook delivery: same accrual, no second row.
        var duplicate = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("AlreadyAccrued", duplicate.Outcome);
        Assert.Equal(first.AccrualId, duplicate.AccrualId);

        var accrual = Assert.Single(await AccrualsAsync());
        Assert.Equal(29.97m, accrual.CommissionAmount);
        Assert.Equal(999m, accrual.OrderTotal);
        Assert.Equal(3m, accrual.RatePercent);
        Assert.Equal("Platform", accrual.RateSource);
        Assert.NotNull(accrual.RateId);
        Assert.Equal(subscriptionId, accrual.SubscriptionId);
        Assert.Equal(versionId, accrual.PlanVersionId);
        Assert.False(accrual.IsShadow);
        Assert.Null(accrual.StatementId);
        Assert.Empty(await ExceptionsAsync());
    }

    [Fact]
    public async Task Accrual_ExplicitZeroPercent_AndMidpointAwayFromZero()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Tenant", _tenantId, null, 0m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));
        var zero = await _processor.ProcessOrderAsync(_tenantId, Guid.NewGuid(), Now);
        // Facts port has no row: identity attributable, facts missing
        // would exception — register facts instead.
        Assert.Equal("ExceptionOpened", zero.Outcome);

        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 5000m);
        var result = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("Accrued", result.Outcome);
        var accrual = Assert.Single(await AccrualsAsync());
        Assert.Equal(0m, accrual.CommissionAmount); // explicit 0% row, not an exception
        Assert.Equal("Tenant", accrual.RateSource);

        // Midpoint: 1050 x 0.05% = 0.525 -> 0.53 AwayFromZero (D9).
        var other = _otherTenantId;
        _flags.On.Add(other);
        SeedRate("Tenant", other, null, 0.05m);
        SeedEpisode(other);
        await EnableLiveAsync(other);
        var midOrder = Guid.NewGuid();
        _facts.ByOrder[midOrder] = Facts(midOrder, tenantId: other, total: 1050m,
            branchId: Guid.NewGuid());
        await _processor.ProcessOrderAsync(other, midOrder, Now);
        var mid = (await AccrualsAsync()).Single(x => x.TenantId == other);
        Assert.Equal(0.53m, mid.CommissionAmount);
    }

    [Fact]
    public async Task IntervalMembership_HalfOpen_GapExcludedForever_ZeroBackfill()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        var enableAt = Now;
        await EnableLiveAsync();

        // Completed before FromUtc: terminal skip even processed now.
        var before = Guid.NewGuid();
        _facts.ByOrder[before] = Facts(before, completedAt: enableAt.AddMinutes(-1));
        Assert.Equal("OutsideInterval",
            (await _processor.ProcessOrderAsync(_tenantId, before, enableAt.AddMinutes(-1))).Outcome);
        // Exactly at FromUtc: inside.
        var atFrom = Guid.NewGuid();
        _facts.ByOrder[atFrom] = Facts(atFrom, completedAt: enableAt);
        Assert.Equal("Accrued",
            (await _processor.ProcessOrderAsync(_tenantId, atFrom, enableAt)).Outcome);

        Advance(TimeSpan.FromHours(2));
        var disableAt = Now;
        await _billing.DisableAsync(_tenantId, new DisableCommissionRequest("pause"));
        // Exactly at ToUtc: outside (gap).
        var atTo = Guid.NewGuid();
        _facts.ByOrder[atTo] = Facts(atTo, completedAt: disableAt);
        Assert.Equal("OutsideInterval",
            (await _processor.ProcessOrderAsync(_tenantId, atTo, disableAt)).Outcome);

        Advance(TimeSpan.FromHours(1));
        await EnableLiveAsync(); // re-enable; gap stays excluded
        Assert.Equal("OutsideInterval",
            (await _processor.ProcessOrderAsync(_tenantId, atTo, disableAt)).Outcome);
        Assert.Single(await AccrualsAsync());
        Assert.Empty(await ExceptionsAsync());
    }

    [Fact]
    public async Task FlagPause_DefersWithoutRow_CatchUpOnRelease_ShadowNeverLive()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(5));

        _flags.On.Remove(_tenantId); // kill switch pause
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId);
        var deferred = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("FlagOffDeferred", deferred.Outcome);
        Assert.Empty(await AccrualsAsync());
        Assert.Empty(await ExceptionsAsync());

        _flags.On.Add(_tenantId);
        var caughtUp = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("Accrued", caughtUp.Outcome);
        Assert.Single(await AccrualsAsync());

        // Shadow interval accrues shadow rows, platform-only.
        var shadowTenant = _otherTenantId;
        _flags.On.Add(shadowTenant);
        SeedEpisode(shadowTenant);
        var shadowEnable = await _billing.EnableAsync(shadowTenant,
            new EnableCommissionRequest("Shadow", "shadow"));
        Assert.True(shadowEnable.IsSuccess);
        var shadowOrder = Guid.NewGuid();
        _facts.ByOrder[shadowOrder] = Facts(shadowOrder, tenantId: shadowTenant,
            branchId: Guid.NewGuid());
        Assert.Equal("Accrued",
            (await _processor.ProcessOrderAsync(shadowTenant, shadowOrder, Now)).Outcome);
        var shadowAccrual = (await AccrualsAsync()).Single(x => x.TenantId == shadowTenant);
        Assert.True(shadowAccrual.IsShadow);
    }

    [Fact]
    public async Task TrialAndGraceEpisodes_Accrue()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId, status: SubscriptionStatus.Trialing);
        await EnableLiveAsync();
        var trialOrder = Guid.NewGuid();
        _facts.ByOrder[trialOrder] = Facts(trialOrder);
        Assert.Equal("Accrued",
            (await _processor.ProcessOrderAsync(_tenantId, trialOrder, Now)).Outcome);

        _flags.On.Add(_otherTenantId);
        SeedEpisode(_otherTenantId, status: SubscriptionStatus.PastDue);
        await EnableLiveAsync(_otherTenantId);
        var graceOrder = Guid.NewGuid();
        _facts.ByOrder[graceOrder] = Facts(graceOrder, tenantId: _otherTenantId,
            branchId: Guid.NewGuid());
        Assert.Equal("Accrued",
            (await _processor.ProcessOrderAsync(_otherTenantId, graceOrder, Now)).Outcome);
        Assert.Equal(2, (await AccrualsAsync()).Count);
    }

    // ------------------------------------------------------------------
    // Exceptions + recovery
    // ------------------------------------------------------------------

    [Fact]
    public async Task NoRateException_CapturesEpisode_RecoverReResolve_IdempotentReplay()
    {
        _flags.On.Add(_tenantId);
        var (_, versionId, subscriptionId) = SeedEpisode(_tenantId, planRate: null);
        await _billing.EnableAsync(_tenantId, new EnableCommissionRequest("Shadow", "shadow"));
        Advance(TimeSpan.FromMinutes(1));
        var completedAt = Now;
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 2000m, completedAt: completedAt);
        Assert.Equal("ExceptionOpened",
            (await _processor.ProcessOrderAsync(_tenantId, orderId, completedAt)).Outcome);
        var exception = Assert.Single(await ExceptionsAsync());
        Assert.Equal("NoRateConfigured", exception.Reason);
        Assert.Equal(subscriptionId, exception.SubscriptionId);
        Assert.Equal(versionId, exception.PlanVersionId);
        Assert.True(exception.IsShadow);
        // Shadow exceptions alert nobody tenant-side.
        Assert.Empty(await _db.TenantAlerts.IgnoreQueryFilters().ToListAsync());

        // Recover while still missing: 409, no silent current rate.
        var stillMissing = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("k1", "try"));
        Assert.Equal("subscription.commission_rate_still_missing", stillMissing.Failure!.Code);

        // A rate effective at completion appears (scheduled earlier):
        // re-resolve prices it, shadow stamp follows the exception.
        SeedRate("Platform", null, null, 4m, from: completedAt.AddDays(-1));
        var recovered = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("k2", "rate was scheduled"));
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);
        Assert.Equal(80m, recovered.Value!.CommissionAmount);
        Assert.Equal("Platform", recovered.Value.RateSource);
        Assert.True(recovered.Value.IsShadow);

        var replay = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("k2", "rate was scheduled"));
        Assert.True(replay.IsSuccess);
        Assert.Equal(recovered.Value.Id, replay.Value!.Id);
        Assert.Single(await AccrualsAsync());

        var conflict = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("k2", "different", 9m));
        Assert.Equal("subscription.idempotency_conflict", conflict.Failure!.Code);

        var waiveResolved = await _billing.WaiveExceptionAsync(exception.Id,
            new WaiveCommissionExceptionRequest("too late"));
        Assert.Equal("subscription.commission_exception_closed", waiveResolved.Failure!.Code);
        var closed = Assert.Single(await ExceptionsAsync());
        Assert.Equal("Resolved", closed.Status);
        Assert.Equal("EffectiveRate", closed.ResolutionKind);
        Assert.Contains(await AuditRowsAsync(),
            x => x.Operation == "commission.exception_recovered");
    }

    [Fact]
    public async Task CurrencyMismatch_WaiveOnly_LiveAlertOnce_ThenAlreadyWaived()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));

        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, currency: "USD");
        Assert.Equal("ExceptionOpened",
            (await _processor.ProcessOrderAsync(_tenantId, orderId, Now)).Outcome);
        var exception = Assert.Single(await ExceptionsAsync());
        Assert.Equal("CurrencyMismatch", exception.Reason);
        Assert.False(exception.IsShadow);
        var alert = Assert.Single(await _db.TenantAlerts.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(SubscriptionAlertKind.CommissionExceptionWaiting, alert.Kind);

        var recoverOverride = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("k1", "override", 5m));
        Assert.Equal("subscription.commission_currency_mismatch", recoverOverride.Failure!.Code);
        var recoverResolve = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("k2", "resolve"));
        Assert.Equal("subscription.commission_currency_mismatch", recoverResolve.Failure!.Code);

        var waived = await _billing.WaiveExceptionAsync(exception.Id,
            new WaiveCommissionExceptionRequest("not rupees, waived"));
        Assert.True(waived.IsSuccess, waived.Failure?.Message);
        Assert.Equal("Waived", waived.Value!.Status);
        Assert.Equal("AlreadyWaived",
            (await _processor.ProcessOrderAsync(_tenantId, orderId, Now)).Outcome);
        Assert.Empty(await AccrualsAsync());
        Assert.Contains(await AuditRowsAsync(),
            x => x.Operation == "commission.exception_waived");
    }

    [Fact]
    public async Task FactsMissing_SnapshotNulls_RecoverGuards_ReclassifyCurrency()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));

        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: null);
        Assert.Equal("ExceptionOpened",
            (await _processor.ProcessOrderAsync(_tenantId, orderId, Now)).Outcome);
        var exception = Assert.Single(await ExceptionsAsync());
        Assert.Equal("OrderFactsMissing", exception.Reason);
        Assert.Null(exception.OrderTotal);
        Assert.Equal("DK-1", exception.OrderNumber);

        // Override cannot price an unknown total.
        var stillMissing = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("k1", "override", 5m));
        Assert.Equal("subscription.commission_order_facts_missing", stillMissing.Failure!.Code);

        // Facts now complete but non-PKR: reclassified, waive-only.
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, currency: "USD");
        var reclassified = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("k2", "retry"));
        Assert.Equal("subscription.commission_currency_mismatch", reclassified.Failure!.Code);
        Assert.Equal("CurrencyMismatch",
            Assert.Single(await ExceptionsAsync()).Reason);

        // Second order: facts fixed to PKR, override recovery prices it.
        var order2 = Guid.NewGuid();
        _facts.ByOrder[order2] = Facts(order2, total: null, orderNumber: "DK-2");
        await _processor.ProcessOrderAsync(_tenantId, order2, Now);
        var exception2 = (await ExceptionsAsync()).Single(x => x.OrderId == order2);
        _facts.ByOrder[order2] = Facts(order2, total: 1000m, orderNumber: "DK-2");
        var recovered = await _billing.RecoverExceptionAsync(exception2.Id,
            new RecoverCommissionExceptionRequest("k3", "agreed 5 percent", 5m));
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);
        Assert.Equal(50m, recovered.Value!.CommissionAmount);
        Assert.Equal("RecoveryOverride", recovered.Value.RateSource);
        Assert.Null(recovered.Value.RateId);
    }

    [Fact]
    public async Task DelayedProcessingAfterRenewal_PricesCapturedPlanVersion()
    {
        // P0-2: completion under v1 (2%), flag pause, renewal to v2
        // (9%) with v1 episode cancelled after completion; catch-up
        // still prices the captured covering version.
        _flags.On.Add(_tenantId);
        var completedAt = Now.AddHours(1);
        var (_, v1, _) = SeedEpisode(_tenantId, planRate: 2m,
            status: SubscriptionStatus.Cancelled,
            startsAt: Now.AddDays(-30), cancelledAt: completedAt.AddDays(1));
        await EnableLiveAsync();
        _flags.On.Remove(_tenantId);
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, total: 1000m, completedAt: completedAt);
        _time.Now = completedAt;
        Assert.Equal("FlagOffDeferred",
            (await _processor.ProcessOrderAsync(_tenantId, orderId, completedAt)).Outcome);

        SeedEpisode(_tenantId, planRate: 9m, startsAt: completedAt.AddDays(1));
        _time.Now = completedAt.AddDays(2);
        _flags.On.Add(_tenantId);
        Assert.Equal("Accrued",
            (await _processor.ProcessOrderAsync(_tenantId, orderId, completedAt)).Outcome);
        var accrual = Assert.Single(await AccrualsAsync());
        Assert.Equal(20m, accrual.CommissionAmount);
        Assert.Equal("PlanVersion", accrual.RateSource);
        Assert.Equal(v1, accrual.PlanVersionId);
        Assert.Null(accrual.RateId);
    }

    // ------------------------------------------------------------------
    // Sweep
    // ------------------------------------------------------------------

    [Fact]
    public async Task Sweep_AccruesSkipsOutside_IdempotentRescan_CursorRecorded()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        var enableAt = Now;
        await EnableLiveAsync();
        var inside = Guid.NewGuid();
        var outside = Guid.NewGuid();
        _facts.ByOrder[inside] = Facts(inside, completedAt: enableAt.AddMinutes(30));
        Advance(TimeSpan.FromHours(1));
        var paused = await _billing.DisableAsync(
            _tenantId, new DisableCommissionRequest("pause"));
        // BILL-06: disable drains + issues the final, claiming
        // the inside accrual before any sweep runs.
        Assert.Equal("issued", paused.Value!.FinalStatement);
        // Completed after the interval closed: scanned, terminal skip.
        _facts.ByOrder[outside] = Facts(outside, completedAt: enableAt.AddMinutes(90),
            orderNumber: "DK-0");
        Advance(TimeSpan.FromHours(1));

        var sweep = await _processor.SweepAsync();
        // Scanned counts progress + lookback history rows (2 + 2);
        // only the accrual is new work.
        Assert.Equal(4, sweep.Scanned);
        Assert.Equal(0, sweep.Accrued); // already accrued+claimed at disable
        Assert.Equal(0, sweep.NewWork);
        Assert.True(sweep.TerminalSkips >= 1);
        Assert.Equal(0, sweep.Errors);
        Assert.Single(await AccrualsAsync());
        var state = await SyncStateAsync("completed-orders");
        Assert.NotNull(state.LastTimestampUtc);

        var again = await _processor.SweepAsync();
        Assert.Equal(0, again.Accrued); // lookback rescan, exactly-once
        Assert.Equal(0, again.NewWork); // idle for worker cadence
        Assert.Single(await AccrualsAsync());
        Assert.Empty(await ExceptionsAsync());
    }

    [Fact]
    public async Task Sweep_FlagDeferredHoldsCursor_OtherTenantStillAccrues_CatchUp()
    {
        _flags.On.Add(_tenantId);
        _flags.On.Add(_otherTenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        SeedEpisode(_otherTenantId);
        await EnableLiveAsync();
        await EnableLiveAsync(_otherTenantId);
        Advance(TimeSpan.FromHours(1));

        _flags.On.Remove(_tenantId);
        var deferredOrder = Guid.NewGuid();
        var liveOrder = Guid.NewGuid();
        _facts.ByOrder[deferredOrder] = Facts(deferredOrder, completedAt: Now);
        _facts.ByOrder[liveOrder] = Facts(liveOrder, tenantId: _otherTenantId,
            completedAt: Now.AddMinutes(1), branchId: Guid.NewGuid(), orderNumber: "DK-2");

        var sweep = await _processor.SweepAsync();
        Assert.Equal(1, sweep.DeferredFlagOff);
        Assert.Equal(1, sweep.Accrued);
        var state = await SyncStateAsync("completed-orders");
        // Cursor held at/before the deferred order, not past it.
        Assert.True(state.LastTimestampUtc <= Now);

        _flags.On.Add(_tenantId);
        var catchUp = await _processor.SweepAsync();
        Assert.Equal(1, catchUp.Accrued);
        Assert.Equal(2, (await AccrualsAsync()).Count);
    }

    [Fact]
    public async Task Sweep_RetriesOpenExceptionWhenRateAppears_NeverCurrencyMismatch()
    {
        _flags.On.Add(_tenantId);
        SeedEpisode(_tenantId);
        await _billing.EnableAsync(_tenantId, new EnableCommissionRequest("Shadow", "shadow"));
        Advance(TimeSpan.FromMinutes(1));
        var noRate = Guid.NewGuid();
        var usd = Guid.NewGuid();
        _facts.ByOrder[noRate] = Facts(noRate, completedAt: Now);
        _facts.ByOrder[usd] = Facts(usd, currency: "USD", completedAt: Now,
            orderNumber: "DK-2");
        await _processor.ProcessOrderAsync(_tenantId, noRate, Now);
        await _processor.ProcessOrderAsync(_tenantId, usd, Now);
        Assert.Equal(2, (await ExceptionsAsync()).Count(x => x.Status == "Open"));

        SeedRate("Platform", null, null, 3m, from: Now.AddDays(-1));
        var sweep = await _processor.SweepAsync();
        Assert.True(sweep.Accrued >= 1);
        var exceptions = await ExceptionsAsync();
        Assert.Equal("Resolved", exceptions.Single(x => x.OrderId == noRate).Status);
        Assert.Equal("Open", exceptions.Single(x => x.OrderId == usd).Status);
        Assert.Single(await AccrualsAsync());
    }

    // ------------------------------------------------------------------
    // Final-statement pending states
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisableFinal_PendingExceptions_ForcePending_FlagPending_NoneWhenClean()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));
        var good = Guid.NewGuid();
        var bad = Guid.NewGuid();
        _facts.ByOrder[good] = Facts(good);
        _facts.ByOrder[bad] = Facts(bad, currency: "USD", orderNumber: "DK-2");
        await _processor.ProcessOrderAsync(_tenantId, good, Now);
        await _processor.ProcessOrderAsync(_tenantId, bad, Now);
        Advance(TimeSpan.FromMinutes(1));

        var blocked = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close shop"));
        Assert.Equal("pending_exceptions", blocked.Value!.FinalStatement);
        Assert.Equal("PendingExceptions", blocked.Value.Enablement!.FinalStatementState);

        // Re-enable then force-close: final ready-pending.
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));
        var forced = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close anyway", ForceFinal: true));
        // BILL-06: the second interval owes no final, but the
        // FIRST interval's final is still exception-blocked and
        // derivation reports it — force recorded on the second
        // close never forces the earlier interval's final.
        Assert.Equal("pending_exceptions", forced.Value!.FinalStatement);

        // Flag killed at close with unstatemented accrual: pending_flag.
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));
        var order2 = Guid.NewGuid();
        _facts.ByOrder[order2] = Facts(order2, orderNumber: "DK-3");
        await _processor.ProcessOrderAsync(_tenantId, order2, Now);
        Advance(TimeSpan.FromMinutes(1));
        _flags.On.Remove(_tenantId);
        var killed = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("stop"));
        Assert.Equal("pending_flag", killed.Value!.FinalStatement);
        Assert.Equal("PendingFlag", killed.Value.Enablement!.FinalStatementState);
    }

    [Fact]
    public async Task LiveToShadow_IssuesLiveFinal_ShadowAccrualsStayShadow()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));
        var liveOrder = Guid.NewGuid();
        _facts.ByOrder[liveOrder] = Facts(liveOrder);
        await _processor.ProcessOrderAsync(_tenantId, liveOrder, Now);

        Advance(TimeSpan.FromMinutes(1));
        var toShadow = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "back to shadow"));
        Assert.True(toShadow.Value!.Changed);
        // BILL-06: the Live final issues in the close attempt.
        Assert.Equal("issued", toShadow.Value.FinalStatement);
        Assert.Equal("Shadow", toShadow.Value.Enablement!.Mode);
        var statement = Assert.Single(await _db.CommissionStatements
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal("Final", statement.Kind);
        // BILL-07: close-attempt final also issues its invoice.
        Assert.Equal("Issued", statement.IssuanceState);
        Assert.NotNull(statement.InvoiceId);

        Advance(TimeSpan.FromMinutes(1));
        var shadowOrder = Guid.NewGuid();
        _facts.ByOrder[shadowOrder] = Facts(shadowOrder, orderNumber: "DK-2");
        await _processor.ProcessOrderAsync(_tenantId, shadowOrder, Now);
        var accruals = await AccrualsAsync();
        Assert.False(accruals.Single(x => x.OrderId == liveOrder).IsShadow);
        Assert.True(accruals.Single(x => x.OrderId == shadowOrder).IsShadow);
        Assert.Equal(2, (await _db.CommissionEnablements.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync()).Count);
    }

    // ------------------------------------------------------------------
    // Preview + drill-down + save guard
    // ------------------------------------------------------------------

    [Fact]
    public async Task EffectiveRatePreview_FullChain_Example_ModeAndExceptionCount()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedRate("Tenant", _tenantId, null, 2.5m);
        SeedRate("Branch", _tenantId, _branchId, 2m);
        SeedEpisode(_tenantId, planRate: 2.25m);
        await EnableLiveAsync();

        var preview = await _billing.GetEffectiveRateAsync(_tenantId, _branchId, null, null);
        Assert.True(preview.IsSuccess, preview.Failure?.Message);
        var dto = preview.Value!;
        Assert.Equal(2m, dto.ResolvedRatePercent);
        Assert.Equal("Branch", dto.ResolvedSource);
        Assert.Equal(20m, dto.ExampleCommission);
        Assert.Equal("Live", dto.EnablementMode);
        Assert.Equal("CoveringEpisode", dto.PlanVersionSource);
        Assert.Equal(new[] { "Branch", "Tenant", "PlanVersion", "Platform" },
            dto.Legs.Select(x => x.Level).ToArray());
        Assert.All(dto.Legs, leg => Assert.Equal("Set", leg.State));

        var foreignBranch = await _billing.GetEffectiveRateAsync(
            _tenantId, Guid.NewGuid(), null, null);
        Assert.Equal(404, foreignBranch.Failure!.HttpStatus);
        Assert.Equal("subscription.branch_not_found", foreignBranch.Failure.Code);

        var missing = await _billing.GetEffectiveRateAsync(_otherTenantId, null, null, null);
        Assert.Equal(3m, missing.Value!.ResolvedRatePercent); // platform leg
        Assert.Equal("None", missing.Value.PlanVersionSource);
        Assert.Equal("None", missing.Value.EnablementMode);
    }

    [Fact]
    public async Task AccrualListDetail_ExceptionList_CrossTenant404()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));
        var orderId = Guid.NewGuid();
        var badId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId);
        _facts.ByOrder[badId] = Facts(badId, currency: "USD", orderNumber: "DK-2");
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        await _processor.ProcessOrderAsync(_tenantId, badId, Now);

        var list = await _billing.ListAccrualsAsync(_tenantId, null, null, null, 1, 20);
        var accrual = Assert.Single(list.Value!.Items);
        var detail = await _billing.GetAccrualAsync(_tenantId, accrual.Id);
        Assert.True(detail.IsSuccess);
        var crossTenant = await _billing.GetAccrualAsync(_otherTenantId, accrual.Id);
        Assert.Equal(404, crossTenant.Failure!.HttpStatus);

        var shadowOnly = await _billing.ListAccrualsAsync(_tenantId, null, null, true, 1, 20);
        Assert.Empty(shadowOnly.Value!.Items);

        var exceptions = await _billing.ListExceptionsAsync(null, null, 1, 20);
        Assert.Single(exceptions.Value!.Items);
        Assert.Equal("Open", exceptions.Value.Items[0].Status);
        var badStatus = await _billing.ListExceptionsAsync(null, "Pending", 1, 20);
        Assert.Equal("subscription.validation", badStatus.Failure!.Code);
    }

    [Fact]
    public async Task SaveGuard_AccrualAppendOnly_ClaimStampOnce_EnablementClosesOnce()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);

        var accrual = await _db.CommissionAccruals.IgnoreQueryFilters().SingleAsync();
        accrual.CommissionAmount = 999m;
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();

        // BILL-06 claim FK: the stamp must name a real statement
        // of the same tenant (composite FK), not any Guid.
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
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        accrual = await _db.CommissionAccruals.IgnoreQueryFilters().SingleAsync();
        accrual.StatementId = statement.Id;
        accrual.StatementedAtUtc = Now;
        _db.SaveChanges(); // claim stamp from null, once
        accrual.StatementId = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();

        accrual = await _db.CommissionAccruals.IgnoreQueryFilters().SingleAsync();
        _db.CommissionAccruals.Remove(accrual);
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();

        await _billing.DisableAsync(_tenantId, new DisableCommissionRequest("close"));
        var interval = await _db.CommissionEnablements.IgnoreQueryFilters().SingleAsync();
        interval.Mode = "Shadow";
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
    }

    // ------------------------------------------------------------------
    // BILL-04 fix cycle: sweep livelock/starvation, recover gate,
    // anomaly heal, save-guard tightening, audit reason, attention
    // ------------------------------------------------------------------

    private CommissionAccrual SeedAccrualDirect(Guid orderId, DateTime completedAt,
        bool shadow = false, Guid? tenantId = null)
    {
        var accrual = new CommissionAccrual
        {
            Id = Guid.NewGuid(), TenantId = tenantId ?? _tenantId,
            StoreId = Guid.NewGuid(), BranchId = _branchId, OrderId = orderId,
            OrderNumber = "DK-" + orderId.ToString("N")[..8], Channel = "Staff",
            OrderType = "Takeaway", OrderTotal = 1000m, Currency = "PKR",
            RatePercent = 3m, RateSource = "RecoveryOverride", RateId = null,
            CommissionAmount = 30m, CompletedAtUtc = completedAt,
            AccruedAtUtc = Now, IsShadow = shadow,
        };
        _db.CommissionAccruals.Add(accrual);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return accrual;
    }

    private async Task<CommissionSyncState> SyncStateAsync(string stream)
        => await _db.CommissionSyncStates.AsNoTracking()
            .SingleAsync(x => x.Stream == stream);

    [Fact]
    public async Task Sweep_IdleLookbackOverPageAccrued_NewWorkZero_NoLoop()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        var enableAt = Now;
        await EnableLiveAsync();
        for (var i = 1; i <= 250; i++)
        {
            var orderId = Guid.NewGuid();
            _facts.ByOrder[orderId] = Facts(orderId,
                completedAt: enableAt.AddMinutes(i), orderNumber: $"DK-{i}");
        }
        Advance(TimeSpan.FromHours(6));

        var first = await _processor.SweepAsync();
        Assert.Equal(250, first.Accrued);
        Assert.Equal(250, first.NewWork);

        // >= a page of already-accrued rows sits in the 7-day
        // lookback: the pass is idle for cadence (NewWork 0, no
        // backlog), however often it repeats — no immediate or
        // 1-minute rescan loop, no double accrual.
        for (var pass = 0; pass < 2; pass++)
        {
            var idle = await _processor.SweepAsync();
            Assert.Equal(0, idle.Accrued);
            Assert.Equal(0, idle.NewWork);
            Assert.False(idle.HasBacklog);
            Assert.Equal(0, idle.Errors);
        }
        Assert.Equal(250, (await AccrualsAsync()).Count);
    }

    [Fact]
    public async Task Sweep_ProgressOverPassCap_ReachesNewest_CursorNeverRegresses()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        var enableAt = Now;
        await EnableLiveAsync();
        // 2,100 already-accrued completions in the window: more
        // than the 10-page progress cap. The old conflated cursor
        // restarted at the lookback head every pass and never
        // reached the newest rows.
        const int total = 2100;
        for (var i = 1; i <= total; i++)
        {
            var orderId = Guid.Parse($"00000000-0000-0000-0000-{i:D12}");
            var completedAt = enableAt.AddMinutes(i);
            _facts.ByOrder[orderId] = Facts(orderId, completedAt: completedAt,
                orderNumber: $"DK-{i}");
            _db.CommissionAccruals.Add(new CommissionAccrual
            {
                Id = Guid.NewGuid(), TenantId = _tenantId, StoreId = Guid.NewGuid(),
                BranchId = _branchId, OrderId = orderId, OrderNumber = $"DK-{i}",
                Channel = "Staff", OrderType = "Takeaway", OrderTotal = 1000m,
                Currency = "PKR", RatePercent = 3m, RateSource = "RecoveryOverride",
                CommissionAmount = 30m, CompletedAtUtc = completedAt,
                AccruedAtUtc = Now, IsShadow = false,
            });
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        Advance(TimeSpan.FromDays(2));

        var first = await _processor.SweepAsync();
        Assert.True(first.HasBacklog); // cap hit while advancing
        Assert.Equal(0, first.NewWork);
        var cursor1 = await SyncStateAsync("completed-orders");
        Assert.Equal(enableAt.AddMinutes(2000), cursor1.LastTimestampUtc);

        var second = await _processor.SweepAsync();
        Assert.False(second.HasBacklog);
        var cursor2 = await SyncStateAsync("completed-orders");
        // Newest row reached; cursor only moved forward.
        Assert.Equal(enableAt.AddMinutes(total), cursor2.LastTimestampUtc);
        Assert.True(cursor2.LastTimestampUtc > cursor1.LastTimestampUtc);

        var third = await _processor.SweepAsync();
        Assert.Equal(0, third.NewWork);
        Assert.False(third.HasBacklog);
        var cursor3 = await SyncStateAsync("completed-orders");
        Assert.Equal(cursor2.LastTimestampUtc, cursor3.LastTimestampUtc);
        Assert.Equal(cursor2.LastId, cursor3.LastId);
    }

    [Fact]
    public async Task Sweep_PurgedHeadOverPage_AdvancesPast_AccruesAfter()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        var enableAt = Now;
        await EnableLiveAsync();
        // A full page+ of purged completions at the head: history
        // rows with no order behind them must not stall the cursor.
        for (var i = 1; i <= 250; i++)
            _facts.Purged.Add((Guid.NewGuid(), enableAt.AddMinutes(i)));
        var real = Guid.NewGuid();
        _facts.ByOrder[real] = Facts(real, completedAt: enableAt.AddMinutes(300));
        Advance(TimeSpan.FromHours(6));

        var sweep = await _processor.SweepAsync();
        Assert.Equal(1, sweep.Accrued);
        Assert.Equal(0, sweep.Errors);
        Assert.Single(await AccrualsAsync());
        var cursor = await SyncStateAsync("completed-orders");
        Assert.Equal(enableAt.AddMinutes(300), cursor.LastTimestampUtc);
        Assert.Equal(real, cursor.LastId);

        var again = await _processor.SweepAsync();
        Assert.Equal(0, again.NewWork);
        Assert.False(again.HasBacklog);
    }

    [Fact]
    public async Task Sweep_ExceptionRetryRotates_NewerNotStarved_AttemptsStable()
    {
        _flags.On.Add(_tenantId);
        SeedEpisode(_tenantId);
        await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "shadow"));
        // 250 unresolvable (no rate anywhere for their branch)
        // open exceptions, then one newer exception whose branch
        // rate appears afterwards. The old oldest-200 retry never
        // reached the newer row.
        var older = new List<Guid>();
        for (var i = 0; i < 250; i++)
        {
            Advance(TimeSpan.FromMinutes(1));
            var orderId = Guid.NewGuid();
            older.Add(orderId);
            _facts.ByOrder[orderId] = Facts(orderId, completedAt: Now,
                orderNumber: $"DK-{i}");
            Assert.Equal("ExceptionOpened",
                (await _processor.ProcessOrderAsync(_tenantId, orderId, Now)).Outcome);
        }
        Advance(TimeSpan.FromMinutes(1));
        var newerBranch = Guid.NewGuid();
        var newer = Guid.NewGuid();
        _facts.ByOrder[newer] = Facts(newer, completedAt: Now,
            branchId: newerBranch, orderNumber: "DK-new");
        Assert.Equal("ExceptionOpened",
            (await _processor.ProcessOrderAsync(_tenantId, newer, Now)).Outcome);
        SeedRate("Branch", _tenantId, newerBranch, 4m, from: Now.AddDays(-2));

        var first = await _processor.SweepAsync();
        Assert.Equal(200, first.ExceptionsRetried);
        Assert.Equal(0, first.Accrued);
        Assert.Equal(0, first.NewWork); // unchanged retries are idle

        var second = await _processor.SweepAsync();
        Assert.Equal(1, second.Accrued); // rotation reached the newer row
        var exceptions = await ExceptionsAsync();
        Assert.Equal("Resolved", exceptions.Single(x => x.OrderId == newer).Status);
        Assert.Equal(250, exceptions.Count(x => x.Status == "Open"));
        // Unchanged retries never inflated AttemptCount.
        Assert.All(exceptions.Where(x => x.Status == "Open"),
            x => Assert.Equal(1, x.AttemptCount));
        Assert.Single(await AccrualsAsync());
    }

    [Fact]
    public async Task Recover_FlagOff409Untouched_WaiveExempt_DisabledEnablementFlagOnAllowed()
    {
        _flags.On.Add(_tenantId);
        SeedEpisode(_tenantId);
        await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "shadow"));
        Advance(TimeSpan.FromMinutes(1));
        var waiveOrder = Guid.NewGuid();
        var recoverOrder = Guid.NewGuid();
        _facts.ByOrder[waiveOrder] = Facts(waiveOrder, completedAt: Now);
        _facts.ByOrder[recoverOrder] = Facts(recoverOrder, completedAt: Now,
            orderNumber: "DK-2");
        await _processor.ProcessOrderAsync(_tenantId, waiveOrder, Now);
        await _processor.ProcessOrderAsync(_tenantId, recoverOrder, Now);
        var exceptions = await ExceptionsAsync();
        var waiveException = exceptions.Single(x => x.OrderId == waiveOrder);
        var recoverException = exceptions.Single(x => x.OrderId == recoverOrder);
        var attemptsBefore = recoverException.AttemptCount;

        _flags.On.Remove(_tenantId);
        var refused = await _billing.RecoverExceptionAsync(recoverException.Id,
            new RecoverCommissionExceptionRequest("k-flag", "override while dark", 5m));
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.commission_disabled", refused.Failure!.Code);
        Assert.Equal(409, refused.Failure.HttpStatus);
        var untouched = (await ExceptionsAsync()).Single(x => x.Id == recoverException.Id);
        Assert.Equal("Open", untouched.Status);
        Assert.Equal(attemptsBefore, untouched.AttemptCount);
        Assert.Empty(await AccrualsAsync());

        // Waive stays flag-exempt: stopping charging never waits
        // on the flag.
        var waived = await _billing.WaiveExceptionAsync(waiveException.Id,
            new WaiveCommissionExceptionRequest("waive while dark"));
        Assert.True(waived.IsSuccess, waived.Failure?.Message);
        Assert.Equal("Waived", waived.Value!.Status);

        // Enablement disabled but flag on: recovery still allowed
        // (eligibility was decided by the interval at completion).
        await _billing.DisableAsync(_tenantId, new DisableCommissionRequest("close"));
        _flags.On.Add(_tenantId);
        var recovered = await _billing.RecoverExceptionAsync(recoverException.Id,
            new RecoverCommissionExceptionRequest("k-flag-2", "agreed rate", 5m));
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);
        Assert.Equal("RecoveryOverride", recovered.Value!.RateSource);
        Assert.Single(await AccrualsAsync());
    }

    [Fact]
    public async Task RecoverAndWaive_OpenExceptionWithStandingAccrual_AutoCloseAudited()
    {
        _flags.On.Add(_tenantId);
        SeedEpisode(_tenantId);
        await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "shadow"));
        Advance(TimeSpan.FromMinutes(1));
        var recoverOrder = Guid.NewGuid();
        var waiveOrder = Guid.NewGuid();
        _facts.ByOrder[recoverOrder] = Facts(recoverOrder, completedAt: Now);
        _facts.ByOrder[waiveOrder] = Facts(waiveOrder, completedAt: Now,
            orderNumber: "DK-2");
        await _processor.ProcessOrderAsync(_tenantId, recoverOrder, Now);
        await _processor.ProcessOrderAsync(_tenantId, waiveOrder, Now);
        var exceptions = await ExceptionsAsync();
        // The anomaly: an accrual stands beside each open exception
        // (racing sweep/hook). Neither recover nor waive may 500
        // on UNIQUE(OrderId) or record a contradictory waiver.
        var standing = SeedAccrualDirect(recoverOrder, Now, shadow: true);
        SeedAccrualDirect(waiveOrder, Now, shadow: true);

        var recovered = await _billing.RecoverExceptionAsync(
            exceptions.Single(x => x.OrderId == recoverOrder).Id,
            new RecoverCommissionExceptionRequest("k-anomaly", "operator checked", 9m));
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);
        Assert.Equal(standing.Id, recovered.Value!.Id); // existing, not repriced
        Assert.Equal(3m, recovered.Value.RatePercent);

        var waived = await _billing.WaiveExceptionAsync(
            exceptions.Single(x => x.OrderId == waiveOrder).Id,
            new WaiveCommissionExceptionRequest("please waive"));
        Assert.True(waived.IsSuccess, waived.Failure?.Message);
        Assert.Equal("Resolved", waived.Value!.Status);
        Assert.Equal("ResolvedByAccrual", waived.Value.ResolutionKind);

        Assert.Equal(2, (await AccrualsAsync()).Count); // no second charge
        var audits = (await AuditRowsAsync())
            .Where(x => x.Operation == "commission.exception_auto_closed").ToList();
        Assert.Equal(2, audits.Count);
        Assert.Contains(audits, x => x.Reason!.Contains("operator checked"));
        Assert.Contains(audits, x => x.Reason!.Contains("please waive"));
    }

    [Fact]
    public async Task SaveGuardTightening_ShadowClaim_UnpairedClaim_ClosingFields_CaptureFields()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));
        var orderId = Guid.NewGuid();
        var badOrder = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, completedAt: Now);
        _facts.ByOrder[badOrder] = Facts(badOrder, currency: "USD",
            completedAt: Now, orderNumber: "DK-2");
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        await _processor.ProcessOrderAsync(_tenantId, badOrder, Now);

        // Unpaired claim stamp refused.
        var accrual = await _db.CommissionAccruals.IgnoreQueryFilters().SingleAsync();
        accrual.StatementId = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();

        // Shadow accrual can never be claimed, even paired.
        var shadow = SeedAccrualDirect(Guid.NewGuid(), Now, shadow: true);
        var trackedShadow = await _db.CommissionAccruals.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == shadow.Id);
        trackedShadow.StatementId = Guid.NewGuid();
        trackedShadow.StatementedAtUtc = Now;
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();

        // Closing fields cannot move while the interval stays open.
        var interval = await _db.CommissionEnablements.IgnoreQueryFilters().SingleAsync();
        interval.FinalStatementState = "Pending";
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
        interval = await _db.CommissionEnablements.IgnoreQueryFilters().SingleAsync();
        interval.ClosedBy = _actor;
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();

        // Exception capture fields immutable; resolution fields
        // cannot move while Open; closed is terminal.
        var exception = await _db.CommissionExceptions.IgnoreQueryFilters().SingleAsync();
        exception.PlanVersionId = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
        exception = await _db.CommissionExceptions.IgnoreQueryFilters().SingleAsync();
        exception.ResolutionNote = "sneaky";
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
        var waived = await _billing.WaiveExceptionAsync(exception.Id,
            new WaiveCommissionExceptionRequest("waive it"));
        Assert.True(waived.IsSuccess, waived.Failure?.Message);
        exception = await _db.CommissionExceptions.IgnoreQueryFilters().SingleAsync();
        exception.Reason = "NoRateConfigured";
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
        exception = await _db.CommissionExceptions.IgnoreQueryFilters().SingleAsync();
        _db.CommissionExceptions.Remove(exception);
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task AuditTruncation_PreservesOperatorReason_TruncatesFacts()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));
        var reason = new string('r', 480);
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest(reason));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);
        var audit = (await AuditRowsAsync())
            .Single(x => x.Operation == "commission.disabled");
        Assert.True(audit.Reason!.Length <= 500);
        Assert.EndsWith(reason, audit.Reason); // reason survives verbatim
        Assert.Contains("…", audit.Reason); // facts truncation is explicit
    }

    [Fact]
    public async Task Attention_PendingFinalDerived_LateRowAfterIssuedFinalCounts()
    {
        _flags.On.Add(_tenantId);
        SeedRate("Platform", null, null, 3m);
        SeedEpisode(_tenantId);
        await EnableLiveAsync();
        Advance(TimeSpan.FromMinutes(1));
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, completedAt: Now);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Advance(TimeSpan.FromMinutes(1));
        var closed = await _billing.DisableAsync(
            _tenantId, new DisableCommissionRequest("close"));
        Assert.Equal("issued", closed.Value!.FinalStatement);
        // A late Live accrual completed inside the closed
        // interval makes a supplemental final pending by
        // derivation (stored state says issued/none).
        SeedAccrualDirect(Guid.NewGuid(), Now.AddMinutes(-1));
        // Shadow accruals must not inflate the count.
        SeedAccrualDirect(Guid.NewGuid(), Now, shadow: true);

        var service = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
        var attention = await service.GetPlatformAttentionAsync();
        Assert.True(attention.IsSuccess, attention.Failure?.Message);
        Assert.Equal(1, attention.Value!.PendingCommissionFinalStatements);
        Assert.Equal(0, attention.Value.OpenCommissionExceptions);
    }

    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    private sealed class EmptyRefundPort : ICommissionRefundFactsPort
    {
        public Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CommissionRefundFacts>>(
                Array.Empty<CommissionRefundFacts>());
        public Task<CommissionRefundFactsPage> ListRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc,
            Guid? afterOrderPaymentId, int take, CancellationToken ct = default)
            => Task.FromResult(new CommissionRefundFactsPage(
                Array.Empty<CommissionRefundFacts>(), null, null, 0));
        public Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime? afterRefundedAtUtc,
            Guid? afterOrderPaymentId, int take, CancellationToken ct = default)
            => Task.FromResult(new CommissionRefundFactsPage(
                Array.Empty<CommissionRefundFacts>(), null, null, 0));
    }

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
        /// <summary>Completion history rows whose order was purged:
        /// they occupy keyset positions but yield no facts, exactly
        /// like the real Orders reader page.</summary>
        public List<(Guid OrderId, DateTime CompletedAtUtc)> Purged { get; } = new();

        public Task<CommissionOrderFacts?> GetAsync(Guid orderId, CancellationToken ct = default)
            => Task.FromResult(ByOrder.GetValueOrDefault(orderId));

        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
        {
            var history = ByOrder.Values
                .Where(x => x.CompletedAtUtc is { } c && c >= fromUtc)
                .Select(x => (x.OrderId, CompletedAtUtc: x.CompletedAtUtc!.Value, Facts: (CommissionOrderFacts?)x))
                .Concat(Purged.Where(x => x.CompletedAtUtc >= fromUtc)
                    .Select(x => (x.OrderId, x.CompletedAtUtc, Facts: (CommissionOrderFacts?)null)))
                .Where(x => afterCompletedAtUtc is null || afterOrderId is null
                    || x.CompletedAtUtc > afterCompletedAtUtc.Value
                    || (x.CompletedAtUtc == afterCompletedAtUtc.Value
                        && string.CompareOrdinal(
                            x.OrderId.ToString("N"), afterOrderId.Value.ToString("N")) > 0))
                .OrderBy(x => x.CompletedAtUtc)
                .ThenBy(x => x.OrderId.ToString("N"), StringComparer.Ordinal)
                .Take(take)
                .ToList();
            var rows = history.Where(x => x.Facts is not null)
                .Select(x => x.Facts!).ToList();
            return Task.FromResult(new CommissionOrderFactsPage(rows,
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
