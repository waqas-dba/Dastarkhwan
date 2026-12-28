using System.Text.Json;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// BILL-03 commission rate configuration (D-174): the BILL-02 §3.3
/// write state machine (T75), plan-rate draft-base SoD + public
/// projection (T70), resolution ladder, scope-port guard and audit
/// assignment. SQLite leg: advisory-lock serialization and RLS are
/// PostgreSQL-only and covered by the PostgresSecurity inventory;
/// everything asserted here is provider-independent behaviour.
/// </summary>
public sealed class CommissionRateTests : IDisposable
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
    private readonly CommissionRateService _rates;
    private readonly CommissionRateResolver _resolver;

    public CommissionRateTests()
    {
        _connection.Open();
        // The guard clock is the service clock: ended-vs-current in
        // the save guard must agree with the fake time writes use.
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant, _time);
        _db.Database.EnsureCreated();
        _directory.Tenants.Add(_tenantId);
        _directory.Tenants.Add(_otherTenantId);
        _directory.Branches[_branchId] = _tenantId;
        _rates = RateService(SubscriptionPermissionNames.PlatformCommissionManage,
            SubscriptionPermissionNames.PlatformManage);
        _resolver = new CommissionRateResolver(_db);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CommissionRateService RateService(params string[] permissions)
        => new(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: permissions), _directory);

    private CommissionRateService RateServiceWithBranches(
        ICommissionBranchDirectory? branches, params string[] permissions)
        => new(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: permissions),
            _directory, branches);

    private SubscriptionService PlanService(params string[] permissions)
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowed: permissions));

    private DateTime Now => _time.Now.UtcDateTime;
    private void Advance(TimeSpan by) => _time.Now += by;

    private async Task<int> RateRowCountAsync()
        => await _db.CommissionRates.IgnoreQueryFilters().CountAsync();
    private async Task<List<SubscriptionAuditLog>> AuditRowsAsync()
        => await _db.AuditLogs.IgnoreQueryFilters().OrderBy(x => x.OccurredAtUtc).ToListAsync();

    // ------------------------------------------------------------------
    // §3.3 state machine
    // ------------------------------------------------------------------

    [Fact]
    public async Task SetDefaultRate_Now_BecomesCurrent_AndAuditsWithNullTenant()
    {
        var empty = await _rates.GetDefaultRateAsync();
        Assert.True(empty.IsSuccess);
        Assert.Null(empty.Value!.Current);
        Assert.Null(empty.Value.Scheduled);

        var set = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "standard rate"));
        Assert.True(set.IsSuccess, set.Failure?.Message);
        Assert.True(set.Value!.Changed);
        Assert.Equal(3m, set.Value.Current!.RatePercent);
        Assert.Equal("Current", set.Value.Current.State);
        Assert.Equal(Now, set.Value.Current.EffectiveFromUtc);
        Assert.Null(set.Value.Current.EffectiveToUtc);
        Assert.Equal("Platform", set.Value.Scope);

        var audit = Assert.Single(await AuditRowsAsync());
        Assert.Equal("commission.platform_rate_set", audit.Operation);
        Assert.Null(audit.TenantId);
        Assert.Contains("standard rate", audit.Reason);
    }

    [Fact]
    public async Task SetDefaultRate_ReplaceNow_ClosesPrevious_DedupeSameRateIsNoOp()
    {
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "first"));
        Advance(TimeSpan.FromHours(1));

        var dedupe = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "replay, other reason"));
        Assert.True(dedupe.IsSuccess);
        Assert.False(dedupe.Value!.Changed);
        Assert.Equal(1, await RateRowCountAsync());
        Assert.Single(await AuditRowsAsync());

        var replaced = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(2.5m, null, "lower"));
        Assert.True(replaced.Value!.Changed);
        Assert.Equal(2.5m, replaced.Value.Current!.RatePercent);
        Assert.Equal(2, await RateRowCountAsync());

        var history = await _rates.GetDefaultRateHistoryAsync(1, 20);
        Assert.Equal(2, history.Value!.TotalCount);
        Assert.Equal("Current", history.Value.Items[0].State);
        Assert.Equal("Ended", history.Value.Items[1].State);
        Assert.Equal(Now, history.Value.Items[1].EffectiveToUtc);
    }

    [Fact]
    public async Task SameTickReplace_CancelsInsteadOfZeroLengthInterval()
    {
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "first"));
        // No time advance: closing the first row at its own From would
        // write To <= From, so it is cancelled instead (§3.3).
        var second = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(4m, null, "correction"));
        Assert.True(second.IsSuccess, second.Failure?.Message);
        Assert.Equal(4m, second.Value!.Current!.RatePercent);
        var history = await _rates.GetDefaultRateHistoryAsync(1, 20);
        Assert.Contains(history.Value!.Items, x => x.State == "Cancelled" && x.RatePercent == 3m);
    }

    [Fact]
    public async Task ScheduledRate_SurvivesInterimNowPut_ThenTakesOver()
    {
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "current"));
        Advance(TimeSpan.FromHours(1));
        var scheduledFrom = Now.AddDays(7);
        var scheduled = await _rates.SetDefaultRateAsync(
            new SetCommissionRateRequest(4m, scheduledFrom, "rise next week"));
        Assert.True(scheduled.Value!.Changed);
        Assert.Equal(3m, scheduled.Value.Current!.RatePercent);
        Assert.Equal(scheduledFrom, scheduled.Value.Current.EffectiveToUtc);
        Assert.Equal(4m, scheduled.Value.Scheduled!.RatePercent);
        Assert.Equal("Scheduled", scheduled.Value.Scheduled.State);

        Advance(TimeSpan.FromHours(1));
        var interim = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(2m, null, "interim cut"));
        Assert.True(interim.Value!.Changed);
        Assert.Equal(2m, interim.Value.Current!.RatePercent);
        Assert.Equal(scheduledFrom, interim.Value.Current.EffectiveToUtc);
        // The scheduled decision survives unchanged.
        Assert.Equal(4m, interim.Value.Scheduled!.RatePercent);
        Assert.Equal(scheduledFrom, interim.Value.Scheduled.EffectiveFromUtc);
        var audit = (await AuditRowsAsync()).Last();
        Assert.Contains("scheduled 4%", audit.Reason);
        Assert.Contains("still set", audit.Reason);

        // At the scheduled instant the successor governs (half-open).
        _time.Now = new DateTimeOffset(scheduledFrom, TimeSpan.Zero);
        var state = await _rates.GetDefaultRateAsync();
        Assert.Equal(4m, state.Value!.Current!.RatePercent);
        Assert.Null(state.Value.Scheduled);
    }

    [Fact]
    public async Task FuturePut_ReplacesScheduled_EarlierAndLater_AdjustingPredecessor()
    {
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "current"));
        Advance(TimeSpan.FromHours(1));
        var firstFrom = Now.AddDays(10);
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(4m, firstFrom, "first schedule"));

        // Replace with an earlier From.
        var earlierFrom = Now.AddDays(3);
        var earlier = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(5m, earlierFrom, "bring forward"));
        Assert.True(earlier.Value!.Changed);
        Assert.Equal(earlierFrom, earlier.Value.Current!.EffectiveToUtc);
        Assert.Equal(5m, earlier.Value.Scheduled!.RatePercent);
        Assert.Equal(earlierFrom, earlier.Value.Scheduled.EffectiveFromUtc);

        // Replace with a later From.
        var laterFrom = Now.AddDays(20);
        var later = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(6m, laterFrom, "push back"));
        Assert.True(later.Value!.Changed);
        Assert.Equal(laterFrom, later.Value.Current!.EffectiveToUtc);
        Assert.Equal(6m, later.Value.Scheduled!.RatePercent);

        var history = await _rates.GetDefaultRateHistoryAsync(1, 20);
        Assert.Equal(2, history.Value!.Items.Count(x => x.State == "Cancelled"));
        var audit = (await AuditRowsAsync()).Last();
        Assert.Contains("replaced scheduled 5%", audit.Reason);
    }

    [Fact]
    public async Task FuturePut_DedupeRules()
    {
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "current"));
        Advance(TimeSpan.FromHours(1));

        // (c) future rate == current, no scheduled: no-op.
        var noop = await _rates.SetDefaultRateAsync(
            new SetCommissionRateRequest(3m, Now.AddDays(5), "same as current"));
        Assert.False(noop.Value!.Changed);
        Assert.Equal(1, await RateRowCountAsync());

        var from = Now.AddDays(5);
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(4m, from, "schedule"));

        // (a) identical scheduled replay: no-op, reason discarded.
        var replay = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(4m, from, "replay"));
        Assert.False(replay.Value!.Changed);
        Assert.Equal(2, await RateRowCountAsync());

        // Future rate == current but replacing a different scheduled
        // row is NOT a no-op: it cancels the scheduled change.
        var cancelScheduled = await _rates.SetDefaultRateAsync(
            new SetCommissionRateRequest(3m, Now.AddDays(9), "stay at 3"));
        Assert.True(cancelScheduled.Value!.Changed);
        Assert.Equal(3m, cancelScheduled.Value.Scheduled!.RatePercent);
        var history = await _rates.GetDefaultRateHistoryAsync(1, 20);
        Assert.Contains(history.Value!.Items, x => x.State == "Cancelled" && x.RatePercent == 4m);
    }

    [Fact]
    public async Task Delete_CurrentScheduledBothNeither()
    {
        // Neither: idempotent no-op, no audit; reason still validated.
        var noop = await _rates.ClearDefaultRateAsync(new ClearCommissionRateRequest("nothing set"));
        Assert.True(noop.IsSuccess);
        Assert.False(noop.Value!.Changed);
        Assert.Empty(await AuditRowsAsync());
        var noReason = await _rates.ClearDefaultRateAsync(new ClearCommissionRateRequest(" "));
        Assert.False(noReason.IsSuccess);
        Assert.Equal("subscription.validation", noReason.Failure!.Code);

        // Scheduled only.
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(4m, Now.AddDays(3), "schedule only"));
        Advance(TimeSpan.FromHours(1));
        var clearedScheduled = await _rates.ClearDefaultRateAsync(new ClearCommissionRateRequest("drop schedule"));
        Assert.True(clearedScheduled.Value!.Changed);
        Assert.Null(clearedScheduled.Value.Current);
        Assert.Null(clearedScheduled.Value.Scheduled);

        // Current + scheduled: ends current, cancels successor, one audit.
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "current"));
        Advance(TimeSpan.FromHours(1));
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(5m, Now.AddDays(3), "schedule"));
        Advance(TimeSpan.FromHours(1));
        var auditBefore = (await AuditRowsAsync()).Count;
        var clearedBoth = await _rates.ClearDefaultRateAsync(new ClearCommissionRateRequest("stop commission"));
        Assert.True(clearedBoth.Value!.Changed);
        Assert.Null(clearedBoth.Value.Current);
        Assert.Null(clearedBoth.Value.Scheduled);
        var audits = await AuditRowsAsync();
        Assert.Equal(auditBefore + 1, audits.Count);
        Assert.Equal("commission.platform_rate_cleared", audits.Last().Operation);
        Assert.Contains("current 3%", audits.Last().Reason);
        Assert.Contains("scheduled 5%", audits.Last().Reason);

        // Current only, then repeat delete is a safe no-op.
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(2m, null, "again"));
        Advance(TimeSpan.FromHours(1));
        Assert.True((await _rates.ClearDefaultRateAsync(new ClearCommissionRateRequest("clear"))).Value!.Changed);
        Assert.False((await _rates.ClearDefaultRateAsync(new ClearCommissionRateRequest("clear again"))).Value!.Changed);
    }

    [Fact]
    public async Task BackdatedPut_Refused_WithinSkewToleranceNormalizedToNow()
    {
        var backdated = await _rates.SetDefaultRateAsync(
            new SetCommissionRateRequest(3m, Now.AddHours(-1), "backdate"));
        Assert.False(backdated.IsSuccess);
        Assert.Equal(409, backdated.Failure!.HttpStatus);
        Assert.Equal("subscription.commission_rate_backdated", backdated.Failure.Code);
        Assert.Equal(0, await RateRowCountAsync());
        Assert.Empty(await AuditRowsAsync());

        var skewed = await _rates.SetDefaultRateAsync(
            new SetCommissionRateRequest(3m, Now.AddMinutes(-4), "clock skew"));
        Assert.True(skewed.IsSuccess, skewed.Failure?.Message);
        Assert.Equal(Now, skewed.Value!.Current!.EffectiveFromUtc);
    }

    [Fact]
    public async Task Validation_RangePrecisionReason_ZeroAndHundredAreReal()
    {
        foreach (var bad in new[] { -1m, 100.0001m, 1.12345m })
        {
            var result = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(bad, null, "bad"));
            Assert.False(result.IsSuccess);
            Assert.Equal("subscription.validation", result.Failure!.Code);
        }
        var noReason = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(0m, null, ""));
        Assert.False(noReason.IsSuccess);

        var zero = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(0m, null, "free launch"));
        Assert.True(zero.IsSuccess, zero.Failure?.Message);
        Assert.Equal(0m, zero.Value!.Current!.RatePercent);

        Advance(TimeSpan.FromHours(1));
        var hundred = await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(100m, null, "boundary"));
        Assert.True(hundred.IsSuccess, hundred.Failure?.Message);
        Assert.Equal(100m, hundred.Value!.Current!.RatePercent);
    }

    // ------------------------------------------------------------------
    // Scope guard, permissions, audit assignment
    // ------------------------------------------------------------------

    [Fact]
    public async Task UnknownTenantOrBranch_404_NoRowNoAudit()
    {
        var unknownTenant = Guid.NewGuid();
        var get = await _rates.GetTenantRateAsync(unknownTenant);
        Assert.Equal(404, get.Failure!.HttpStatus);
        Assert.Equal("subscription.tenant_not_found", get.Failure.Code);
        var put = await _rates.SetTenantRateAsync(unknownTenant, new SetCommissionRateRequest(2m, null, "orphan"));
        Assert.Equal("subscription.tenant_not_found", put.Failure!.Code);
        var delete = await _rates.ClearTenantRateAsync(unknownTenant, new ClearCommissionRateRequest("orphan"));
        Assert.Equal("subscription.tenant_not_found", delete.Failure!.Code);

        // Branch of another tenant and unknown branch: identical 404.
        var foreign = await _rates.SetBranchRateAsync(_otherTenantId, _branchId,
            new SetCommissionRateRequest(2m, null, "foreign branch"));
        Assert.Equal(404, foreign.Failure!.HttpStatus);
        Assert.Equal("subscription.branch_not_found", foreign.Failure.Code);
        var unknownBranch = await _rates.GetBranchRateAsync(_tenantId, Guid.NewGuid());
        Assert.Equal("subscription.branch_not_found", unknownBranch.Failure!.Code);

        Assert.Equal(0, await RateRowCountAsync());
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task ScopePortUnavailable_FailsClosed503_PlatformUnaffected()
    {
        var noPort = new CommissionRateService(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: SubscriptionPermissionNames.PlatformCommissionManage),
            scopeDirectory: null);
        var tenantWrite = await noPort.SetTenantRateAsync(_tenantId, new SetCommissionRateRequest(2m, null, "x"));
        Assert.Equal(503, tenantWrite.Failure!.HttpStatus);
        Assert.Equal("subscription.commission_scope_unverifiable", tenantWrite.Failure.Code);
        var platformWrite = await noPort.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "platform ok"));
        Assert.True(platformWrite.IsSuccess, platformWrite.Failure?.Message);

        _directory.Throw = true;
        var throwing = await _rates.SetTenantRateAsync(_tenantId, new SetCommissionRateRequest(2m, null, "x"));
        Assert.Equal(503, throwing.Failure!.HttpStatus);
        Assert.Equal(1, await RateRowCountAsync()); // platform row only
    }

    [Fact]
    public async Task Permissions_ReadEitherKey_WriteCommissionOnly_ActorlessFailsClosed()
    {
        var subscriptionsOnly = RateService(SubscriptionPermissionNames.PlatformManage);
        Assert.True((await subscriptionsOnly.GetDefaultRateAsync()).IsSuccess);
        var deniedWrite = await subscriptionsOnly.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "x"));
        Assert.Equal(403, deniedWrite.Failure!.HttpStatus);
        Assert.Equal(0, await RateRowCountAsync());

        var commissionOnly = RateService(SubscriptionPermissionNames.PlatformCommissionManage);
        Assert.True((await commissionOnly.GetDefaultRateAsync()).IsSuccess);
        Assert.True((await commissionOnly.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "x"))).IsSuccess);

        var neither = RateService();
        Assert.Equal(403, (await neither.GetDefaultRateAsync()).Failure!.HttpStatus);

        var actorless = new CommissionRateService(_db, new TestHttpContextAccessor(), _time,
            new FakeSubscriptionPermissionChecker(allowAll: true), _directory);
        Assert.Equal(403, (await actorless.SetDefaultRateAsync(
            new SetCommissionRateRequest(1m, null, "x"))).Failure!.HttpStatus);
    }

    [Fact]
    public async Task TenantAndBranchRates_AuditCarriesRouteTenant()
    {
        var tenantSet = await _rates.SetTenantRateAsync(_tenantId, new SetCommissionRateRequest(2m, null, "tenant deal"));
        Assert.True(tenantSet.IsSuccess, tenantSet.Failure?.Message);
        Assert.Equal("Tenant", tenantSet.Value!.Scope);
        Assert.Equal(_tenantId, tenantSet.Value.TenantId);

        Advance(TimeSpan.FromHours(1));
        var branchSet = await _rates.SetBranchRateAsync(_tenantId, _branchId,
            new SetCommissionRateRequest(1.5m, null, "branch deal"));
        Assert.True(branchSet.IsSuccess, branchSet.Failure?.Message);
        Assert.Equal("Branch", branchSet.Value!.Scope);
        Assert.Equal(_branchId, branchSet.Value.BranchId);

        var audits = await AuditRowsAsync();
        Assert.Equal("commission.tenant_rate_set", audits[0].Operation);
        Assert.Equal(_tenantId, audits[0].TenantId);
        Assert.Equal("commission.branch_rate_set", audits[1].Operation);
        Assert.Equal(_tenantId, audits[1].TenantId);
        Assert.Contains(_branchId.ToString("N"), audits[1].EntityId);
    }

    [Fact]
    public async Task TenantAuditProjection_NeverCarriesCommissionReason()
    {
        await _rates.SetTenantRateAsync(_tenantId, new SetCommissionRateRequest(2m, null, "internal operator note"));
        _tenant.Id = _tenantId;
        var service = PlanService(SubscriptionPermissionNames.View);
        var page = await service.ListTenantAuditAsync(1, 20);
        var row = Assert.Single(page.Items, x => x.Operation == "commission.tenant_rate_set");
        Assert.Null(row.Reason);
    }

    [Fact]
    public async Task SaveGuard_RateRowsAreAppendOnlyExceptCloseAndCancel()
    {
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "first"));
        var row = await _db.CommissionRates.IgnoreQueryFilters().SingleAsync();
        row.RatePercent = 9m;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();

        row = await _db.CommissionRates.IgnoreQueryFilters().SingleAsync();
        _db.CommissionRates.Remove(row);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();

        row = await _db.CommissionRates.IgnoreQueryFilters().SingleAsync();
        row.EffectiveToUtc = Now.AddDays(1);
        await _db.SaveChangesAsync(); // closing write is whitelisted
    }

    [Fact]
    public async Task SaveGuard_Transitions_CancelSetOnce_NeverReopen_EndedRowImmutable_ToAfterFrom()
    {
        async Task<CommissionRate> ReloadAsync(Guid id)
            => await _db.CommissionRates.IgnoreQueryFilters().SingleAsync(x => x.Id == id);
        async Task AssertRefusedAsync()
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => _db.SaveChangesAsync());
            _db.ChangeTracker.Clear();
        }

        // Ended row: boundary rewrite and retroactive cancel refuse.
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "first"));
        Advance(TimeSpan.FromHours(1));
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(2m, null, "second"));
        var ended = await _db.CommissionRates.IgnoreQueryFilters().SingleAsync(x => x.RatePercent == 3m);
        ended.EffectiveToUtc = Now.AddDays(1);
        await AssertRefusedAsync();
        ended = await ReloadAsync(ended.Id);
        ended.CancelledAtUtc = Now;
        await AssertRefusedAsync();

        // Current row with a scheduled boundary: reopening (To back
        // to null) and a To at/before From refuse.
        Advance(TimeSpan.FromHours(1));
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(4m, Now.AddDays(7), "schedule"));
        var current = await _db.CommissionRates.IgnoreQueryFilters().SingleAsync(x => x.RatePercent == 2m);
        current.EffectiveToUtc = null;
        await AssertRefusedAsync();
        current = await ReloadAsync(current.Id);
        current.EffectiveToUtc = current.EffectiveFromUtc;
        await AssertRefusedAsync();
        current = await ReloadAsync(current.Id);
        current.EffectiveToUtc = current.EffectiveFromUtc.AddHours(-1);
        await AssertRefusedAsync();

        // Cancelled row is terminal: cancel is set-once (no move, no
        // un-cancel) and its interval cannot be touched either.
        Advance(TimeSpan.FromHours(1));
        await _rates.ClearDefaultRateAsync(new ClearCommissionRateRequest("stop"));
        var cancelled = await _db.CommissionRates.IgnoreQueryFilters().SingleAsync(x => x.RatePercent == 4m);
        Assert.NotNull(cancelled.CancelledAtUtc);
        cancelled.CancelledAtUtc = Now.AddHours(1);
        await AssertRefusedAsync();
        cancelled = await ReloadAsync(cancelled.Id);
        cancelled.CancelledAtUtc = null;
        await AssertRefusedAsync();
        cancelled = await ReloadAsync(cancelled.Id);
        cancelled.EffectiveToUtc = Now.AddDays(30);
        await AssertRefusedAsync();

        // A born-invalid interval refuses at insert too, not only at
        // the database check constraint.
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Platform, RatePercent = 1m,
            EffectiveFromUtc = Now, EffectiveToUtc = Now, Reason = "zero length",
            CreatedBy = _actor, CreatedAtUtc = Now,
        });
        await AssertRefusedAsync();
    }

    [Fact]
    public async Task LockedWriteFailure_ClearsChangeTracker_SoRetryInsertsOnce()
    {
        var interceptor = new ThrowOnceSaveInterceptor();
        using var db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).AddInterceptors(interceptor).Options,
            _tenant, _time);
        var rates = new CommissionRateService(db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: SubscriptionPermissionNames.PlatformCommissionManage),
            _directory);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "boom once")));
        // Nothing staged by the failed attempt survives on the context.
        Assert.Empty(db.ChangeTracker.Entries());

        var retry = await rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "boom once"));
        Assert.True(retry.IsSuccess, retry.Failure?.Message);
        Assert.True(retry.Value!.Changed);
        Assert.Equal(1, await RateRowCountAsync());
        Assert.Single(await AuditRowsAsync());
    }

    // ------------------------------------------------------------------
    // Resolution ladder (§3.2)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Resolver_InheritanceLadder_ExplicitZeroStops_MissingIsNull()
    {
        // Missing everywhere = no rate, never silent zero.
        Assert.Null(await _resolver.ResolveAsync(_tenantId, _branchId, null, Now));

        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "platform"));
        var platform = await _resolver.ResolveAsync(_tenantId, _branchId, null, Now);
        Assert.Equal((3m, "Platform"), (platform!.RatePercent, platform.Source));

        // Plan leg beats platform, loses to tenant.
        var planVersionId = await SeedPlanVersionAsync(2.5m);
        var plan = await _resolver.ResolveAsync(_tenantId, _branchId, planVersionId, Now);
        Assert.Equal((2.5m, "PlanVersion"), (plan!.RatePercent, plan.Source));
        Assert.Null(plan.RateId);

        Advance(TimeSpan.FromHours(1));
        await _rates.SetTenantRateAsync(_tenantId, new SetCommissionRateRequest(2m, null, "tenant"));
        var tenant = await _resolver.ResolveAsync(_tenantId, _branchId, planVersionId, Now);
        Assert.Equal((2m, "Tenant"), (tenant!.RatePercent, tenant.Source));

        Advance(TimeSpan.FromHours(1));
        await _rates.SetBranchRateAsync(_tenantId, _branchId, new SetCommissionRateRequest(0m, null, "free branch"));
        var branch = await _resolver.ResolveAsync(_tenantId, _branchId, planVersionId, Now);
        Assert.Equal((0m, "Branch"), (branch!.RatePercent, branch.Source));

        // Another branch of the same tenant inherits the tenant rate;
        // no branch id skips the branch leg.
        var otherBranch = await _resolver.ResolveAsync(_tenantId, Guid.NewGuid(), planVersionId, Now);
        Assert.Equal("Tenant", otherBranch!.Source);
        var noBranch = await _resolver.ResolveAsync(_tenantId, null, planVersionId, Now);
        Assert.Equal("Tenant", noBranch!.Source);

        // As-at instant before any table rate: plan leg only; before
        // the plan existed is irrelevant — the column is timeless.
        var past = await _resolver.ResolveAsync(_tenantId, _branchId, planVersionId, Now.AddDays(-1));
        Assert.Equal("PlanVersion", past!.Source);
        Assert.Null(await _resolver.ResolveAsync(_tenantId, _branchId, null, Now.AddDays(-1)));
    }

    [Fact]
    public async Task Resolver_HalfOpenBoundary_ExactlyAtFromAndTo()
    {
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "first"));
        var from = Now;
        Advance(TimeSpan.FromHours(2));
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(4m, null, "second"));
        var boundary = Now;

        Assert.Equal(3m, (await _resolver.ResolveAsync(_tenantId, null, null, from))!.RatePercent);
        Assert.Equal(3m, (await _resolver.ResolveAsync(_tenantId, null, null, boundary.AddTicks(-1)))!.RatePercent);
        Assert.Equal(4m, (await _resolver.ResolveAsync(_tenantId, null, null, boundary))!.RatePercent);
    }

    [Fact]
    public async Task Resolver_DraftOrUnknownPlanVersion_NoPlanLeg_FallsThroughToPlatform()
    {
        await _rates.SetDefaultRateAsync(new SetCommissionRateRequest(3m, null, "platform"));

        // A draft version's rate is an unpublished intention: no plan
        // leg, platform governs. An unknown id is the same no-leg.
        var draftVersionId = await SeedPlanVersionAsync(1m, PlanStatus.Draft);
        var draft = await _resolver.ResolveAsync(_tenantId, null, draftVersionId, Now);
        Assert.Equal((3m, "Platform"), (draft!.RatePercent, draft.Source));
        var unknown = await _resolver.ResolveAsync(_tenantId, null, Guid.NewGuid(), Now);
        Assert.Equal((3m, "Platform"), (unknown!.RatePercent, unknown.Source));

        // With no platform leg either, draft/unknown is missing —
        // never the draft rate, never silent zero.
        Advance(TimeSpan.FromHours(1));
        await _rates.ClearDefaultRateAsync(new ClearCommissionRateRequest("stop"));
        Assert.Null(await _resolver.ResolveAsync(_tenantId, null, draftVersionId, Now));
        Assert.Null(await _resolver.ResolveAsync(_tenantId, null, Guid.NewGuid(), Now));
    }

    private async Task<Guid> SeedPlanVersionAsync(decimal? rate, PlanStatus status = PlanStatus.Published)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8], Name = "Seeded",
            Visibility = PlanVisibility.Public, Status = PlanStatus.Published, CreatedAtUtc = Now,
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "Seeded",
            MonthlyPrice = 1000, AnnualPrice = 10000, Currency = "PKR",
            Status = status, CreatedAtUtc = Now, EffectiveAtUtc = Now.AddDays(-30),
            CommissionRatePercent = rate,
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return version.Id;
    }

    // ------------------------------------------------------------------
    // Plan rate SoD + public projection (T70)
    // ------------------------------------------------------------------

    private static CreatePlanRequest PlanRequest(decimal? rate) => new(
        null, "Growth", null, PlanVisibility.Public, 1, false, 2999m, 29990m, "PKR", 0, 7,
        Array.Empty<EntitlementInput>(), rate);

    // Passing a rate (including null) states intent explicitly: the
    // implicit conversion marks it present, so DraftRequest(null) is
    // an explicit clear, never an omission.
    private static UpdateDraftPlanRequest DraftRequest(decimal? rate, decimal price = 2999m) => new(
        "Growth", null, PlanVisibility.Public, 1, false, price, 29990m, "PKR", 0, 7,
        Array.Empty<EntitlementInput>(), rate);

    // Omitting the argument is absent: keep the stored draft rate.
    private static UpdateDraftPlanRequest DraftRequestAbsent(decimal price = 2999m) => new(
        "Growth", null, PlanVisibility.Public, 1, false, price, 29990m, "PKR", 0, 7,
        Array.Empty<EntitlementInput>());

    [Fact]
    public async Task PlanRate_CreateWithRateNeedsBothKeys_NullNeedsSubscriptionsOnly()
    {
        var subscriptionsOnly = PlanService(SubscriptionPermissionNames.PlatformManage);
        var denied = await subscriptionsOnly.CreatePlanAsync(PlanRequest(3m));
        Assert.Equal(403, denied.Failure!.HttpStatus);

        var noRate = await subscriptionsOnly.CreatePlanAsync(PlanRequest(null));
        Assert.True(noRate.IsSuccess, noRate.Failure?.Message);
        Assert.Null(noRate.Value!.DraftVersion!.CommissionRatePercent);

        var both = PlanService(SubscriptionPermissionNames.PlatformManage,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var withRate = await both.CreatePlanAsync(PlanRequest(3m) with { Name = "Rated" });
        Assert.True(withRate.IsSuccess, withRate.Failure?.Message);
        Assert.Equal(3m, withRate.Value!.DraftVersion!.CommissionRatePercent);
        // Draft rate never projects as the plan's public rate.
        Assert.Null(withRate.Value.CommissionRatePercent);
    }

    [Fact]
    public async Task PlanRate_DraftBaseSoD_ResaveUnchangedAllowed_ChangeAndClearRefused()
    {
        var both = PlanService(SubscriptionPermissionNames.PlatformManage,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var created = await both.CreatePlanAsync(PlanRequest(3m));
        var planId = created.Value!.Id;
        var subscriptionsOnly = PlanService(SubscriptionPermissionNames.PlatformManage);

        // Whole-form resave round-tripping the stored rate (price edit):
        // subscriptions only is enough — the half-save trap stays closed.
        var resave = await subscriptionsOnly.UpdateDraftAsync(planId, DraftRequest(3m, price: 3499m));
        Assert.True(resave.IsSuccess, resave.Failure?.Message);
        Assert.Equal(3499m, resave.Value!.DraftVersion!.MonthlyPrice);

        var change = await subscriptionsOnly.UpdateDraftAsync(planId, DraftRequest(2m));
        Assert.Equal(403, change.Failure!.HttpStatus);
        var clear = await subscriptionsOnly.UpdateDraftAsync(planId, DraftRequest(null));
        Assert.Equal(403, clear.Failure!.HttpStatus);

        var cleared = await both.UpdateDraftAsync(planId, DraftRequest(null));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.Null(cleared.Value!.DraftVersion!.CommissionRatePercent);
    }

    [Fact]
    public async Task PlanRate_OmittedField_KeepsStoredRate_SubscriptionsOnlySaveSucceeds()
    {
        var both = PlanService(SubscriptionPermissionNames.PlatformManage,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var created = await both.CreatePlanAsync(PlanRequest(3m));
        var planId = created.Value!.Id;
        var subscriptionsOnly = PlanService(SubscriptionPermissionNames.PlatformManage);

        // The existing FE wizard omits the field: a price save must
        // neither clear the stored rate nor 403 for lacking the
        // commission key.
        var saved = await subscriptionsOnly.UpdateDraftAsync(planId, DraftRequestAbsent(price: 3499m));
        Assert.True(saved.IsSuccess, saved.Failure?.Message);
        Assert.Equal(3499m, saved.Value!.DraftVersion!.MonthlyPrice);
        Assert.Equal(3m, saved.Value.DraftVersion.CommissionRatePercent);
        var audit = Assert.Single(await AuditRowsAsync(), x => x.Operation == "plan.draft_updated");
        Assert.Null(audit.Reason);

        // Absent on a no-rate draft likewise stays no-rate.
        var noRate = await subscriptionsOnly.CreatePlanAsync(PlanRequest(null) with { Name = "Plain" });
        var plainSaved = await subscriptionsOnly.UpdateDraftAsync(
            noRate.Value!.Id, DraftRequestAbsent(price: 1999m));
        Assert.True(plainSaved.IsSuccess, plainSaved.Failure?.Message);
        Assert.Null(plainSaved.Value!.DraftVersion!.CommissionRatePercent);
    }

    [Fact]
    public async Task PlanRate_JsonAbsentVsExplicitNullVsValue_BindsAndGates()
    {
        var both = PlanService(SubscriptionPermissionNames.PlatformManage,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var created = await both.CreatePlanAsync(PlanRequest(3m));
        var planId = created.Value!.Id;
        var subscriptionsOnly = PlanService(SubscriptionPermissionNames.PlatformManage);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        static string DraftJson(string commissionField) =>
            "{\"name\":\"Growth\",\"description\":null,\"visibility\":0,\"displayOrder\":1,"
            + "\"recommended\":false,\"monthlyPrice\":3499,\"annualPrice\":29990,\"currency\":\"PKR\","
            + "\"trialDays\":0,\"gracePeriodDays\":7,\"entitlements\":[]" + commissionField + "}";

        // Absent in JSON: not present, keeps the stored rate, and a
        // subscriptions-only save succeeds.
        var absent = JsonSerializer.Deserialize<UpdateDraftPlanRequest>(DraftJson(""), options)!;
        Assert.False(absent.CommissionRatePercent.IsPresent);
        var absentSaved = await subscriptionsOnly.UpdateDraftAsync(planId, absent);
        Assert.True(absentSaved.IsSuccess, absentSaved.Failure?.Message);
        Assert.Equal(3m, absentSaved.Value!.DraftVersion!.CommissionRatePercent);
        Assert.Equal(3499m, absentSaved.Value.DraftVersion.MonthlyPrice);

        // Explicit null in JSON: present clear — 403 subscriptions
        // only, cleared with both keys.
        var explicitNull = JsonSerializer.Deserialize<UpdateDraftPlanRequest>(
            DraftJson(",\"commissionRatePercent\":null"), options)!;
        Assert.True(explicitNull.CommissionRatePercent.IsPresent);
        Assert.Null(explicitNull.CommissionRatePercent.Value);
        Assert.Equal(403, (await subscriptionsOnly.UpdateDraftAsync(planId, explicitNull)).Failure!.HttpStatus);
        var cleared = await both.UpdateDraftAsync(planId, explicitNull);
        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.Null(cleared.Value!.DraftVersion!.CommissionRatePercent);

        // Explicit value in JSON: present set — SoD against the
        // stored (now null) draft value.
        var explicitValue = JsonSerializer.Deserialize<UpdateDraftPlanRequest>(
            DraftJson(",\"commissionRatePercent\":2.5"), options)!;
        Assert.True(explicitValue.CommissionRatePercent.IsPresent);
        Assert.Equal(2.5m, explicitValue.CommissionRatePercent.Value);
        Assert.Equal(403, (await subscriptionsOnly.UpdateDraftAsync(planId, explicitValue)).Failure!.HttpStatus);
        var set = await both.UpdateDraftAsync(planId, explicitValue);
        Assert.True(set.IsSuccess, set.Failure?.Message);
        Assert.Equal(2.5m, set.Value!.DraftVersion!.CommissionRatePercent);

        // Shape validation reads the submitted value, not presence.
        var invalid = JsonSerializer.Deserialize<UpdateDraftPlanRequest>(
            DraftJson(",\"commissionRatePercent\":101"), options)!;
        var refused = await both.UpdateDraftAsync(planId, invalid);
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.validation", refused.Failure!.Code);
    }

    [Fact]
    public async Task PlanRate_DraftRateChange_AuditsBeforeAfter_UnchangedSaveDoesNot()
    {
        var subscriptionsOnly = PlanService(SubscriptionPermissionNames.PlatformManage);
        var both = PlanService(SubscriptionPermissionNames.PlatformManage,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var created = await subscriptionsOnly.CreatePlanAsync(PlanRequest(null));
        var planId = created.Value!.Id;

        Assert.True((await both.UpdateDraftAsync(planId, DraftRequest(3m))).IsSuccess);
        Assert.True((await both.UpdateDraftAsync(planId, DraftRequest(2m))).IsSuccess);
        Assert.True((await both.UpdateDraftAsync(planId, DraftRequest(null))).IsSuccess);
        // Absent-rate price save: no rate change, no reason.
        Assert.True((await subscriptionsOnly.UpdateDraftAsync(planId, DraftRequestAbsent(price: 3499m))).IsSuccess);

        var audits = (await AuditRowsAsync()).Where(x => x.Operation == "plan.draft_updated").ToList();
        Assert.Equal(4, audits.Count);
        Assert.Contains(audits, x => x.Reason is not null && x.Reason.Contains("from no rate to 3%"));
        Assert.Contains(audits, x => x.Reason is not null && x.Reason.Contains("from 3% to 2%"));
        Assert.Contains(audits, x => x.Reason is not null && x.Reason.Contains("from 2% to no rate"));
        Assert.Single(audits, x => x.Reason is null);
    }

    [Fact]
    public async Task PlanRate_PublishSubscriptionsOnly_PublicShowsEffectiveOnly_ScheduledAndDraftHidden()
    {
        var both = PlanService(SubscriptionPermissionNames.PlatformManage,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var subscriptionsOnly = PlanService(SubscriptionPermissionNames.PlatformManage);
        await PlanFixture.EnsureRegistryFeaturesAsync(both);
        var created = await both.CreatePlanAsync(
            PlanRequest(3m) with { Entitlements = PlanFixture.Complete() });
        var planId = created.Value!.Id;

        // Publish with subscriptions key only, even though the draft
        // rate differs from the (absent) published rate.
        var published = await subscriptionsOnly.PublishAsync(planId, new PublishPlanRequest(Now));
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.Equal(3m, published.Value!.CommissionRatePercent);
        var publishAudit = (await AuditRowsAsync()).Last(x => x.Operation == "plan.version_published");
        Assert.Contains("3%", publishAudit.Reason);

        var publicPlans = await subscriptionsOnly.ListPlansAsync(false, 1, 10);
        var listed = Assert.Single(publicPlans.Items, x => x.Id == planId);
        Assert.Equal(3m, listed.CommissionRatePercent);
        Assert.Null(listed.DraftVersion);

        // Next draft copies the rate; changing it and publishing a
        // SCHEDULED future version must not leak to anonymous pricing.
        var nextDraft = await subscriptionsOnly.CreateNextDraftAsync(planId);
        Assert.True(nextDraft.IsSuccess, nextDraft.Failure?.Message);
        Assert.Equal(3m, nextDraft.Value!.DraftVersion!.CommissionRatePercent);
        var edited = await both.UpdateDraftAsync(planId,
            DraftRequest(1m) with { Entitlements = PlanFixture.Complete() });
        Assert.True(edited.IsSuccess, edited.Failure?.Message);

        publicPlans = await subscriptionsOnly.ListPlansAsync(false, 1, 10);
        Assert.Equal(3m, Assert.Single(publicPlans.Items, x => x.Id == planId).CommissionRatePercent);

        var scheduledPublish = await subscriptionsOnly.PublishAsync(
            planId, new PublishPlanRequest(Now.AddDays(7)));
        Assert.True(scheduledPublish.IsSuccess, scheduledPublish.Failure?.Message);
        // Platform projection shows the newest published (scheduled) rate…
        Assert.Equal(1m, scheduledPublish.Value!.CommissionRatePercent);
        // …anonymous still sees the published-effective 3%.
        publicPlans = await subscriptionsOnly.ListPlansAsync(false, 1, 10);
        var anon = Assert.Single(publicPlans.Items, x => x.Id == planId);
        Assert.Equal(3m, anon.CommissionRatePercent);
        Assert.Null(anon.DraftVersion);

        // Once effective, public switches.
        Advance(TimeSpan.FromDays(7));
        publicPlans = await subscriptionsOnly.ListPlansAsync(false, 1, 10);
        Assert.Equal(1m, Assert.Single(publicPlans.Items, x => x.Id == planId).CommissionRatePercent);
    }

    [Fact]
    public async Task PlanRate_InvalidPercentRefusedByValidator()
    {
        var both = PlanService(SubscriptionPermissionNames.PlatformManage,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var bad = await both.CreatePlanAsync(PlanRequest(1.12345m));
        Assert.False(bad.IsSuccess);
        Assert.Equal("subscription.validation", bad.Failure!.Code);
        var over = await both.CreatePlanAsync(PlanRequest(101m));
        Assert.False(over.IsSuccess);
    }

    private sealed class ThrowOnceSaveInterceptor : SaveChangesInterceptor
    {
        private bool _thrown;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_thrown)
            {
                _thrown = true;
                throw new InvalidOperationException("simulated save failure");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    // ------------------------------------------------------------------
    // BILL-11 branch directory (either money key, id + name only)
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetTenantBranches_EitherKey_UnknownTenant404_Unavailable503()
    {
        var branches = new FakeBranchDirectory(new[]
        {
            new CommissionBranchDto(_branchId, "Main Branch"),
            new CommissionBranchDto(Guid.NewGuid(), null),
        });
        // Commission-only key suffices — the BILL-09 gap.
        var commissionOnly = RateServiceWithBranches(branches,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var result = await commissionOnly.GetTenantBranchesAsync(_tenantId);
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(2, result.Value!.Count);
        Assert.Contains(result.Value,
            x => x.BranchId == _branchId && x.Name == "Main Branch");

        var subsOnly = RateServiceWithBranches(branches,
            SubscriptionPermissionNames.PlatformManage);
        Assert.True((await subsOnly.GetTenantBranchesAsync(_tenantId))
            .IsSuccess);

        var neither = RateServiceWithBranches(branches,
            SubscriptionPermissionNames.View);
        Assert.Equal(403,
            (await neither.GetTenantBranchesAsync(_tenantId))
                .Failure!.HttpStatus);

        Assert.Equal(404,
            (await commissionOnly.GetTenantBranchesAsync(Guid.NewGuid()))
                .Failure!.HttpStatus);

        // Port unregistered / throwing: 503, never empty list.
        var unregistered = RateServiceWithBranches(null,
            SubscriptionPermissionNames.PlatformCommissionManage);
        Assert.Equal(503,
            (await unregistered.GetTenantBranchesAsync(_tenantId))
                .Failure!.HttpStatus);
        var throwing = RateServiceWithBranches(
            new FakeBranchDirectory(Array.Empty<CommissionBranchDto>())
                { Throw = true },
            SubscriptionPermissionNames.PlatformCommissionManage);
        Assert.Equal(503,
            (await throwing.GetTenantBranchesAsync(_tenantId))
                .Failure!.HttpStatus);
    }

    private sealed class FakeBranchDirectory(
        IReadOnlyList<CommissionBranchDto> branches)
        : ICommissionBranchDirectory
    {
        public bool Throw { get; set; }
        public Task<IReadOnlyList<CommissionBranchDto>> ListBranchesAsync(
            Guid tenantId, CancellationToken ct = default)
            => Throw
                ? throw new InvalidOperationException("directory down")
                : Task.FromResult(branches);
    }

    private sealed class FakeScopeDirectory : ICommissionScopeDirectory
    {
        public HashSet<Guid> Tenants { get; } = new();
        public Dictionary<Guid, Guid> Branches { get; } = new();
        public bool Throw { get; set; }

        public Task<bool> TenantExistsAsync(Guid tenantId, CancellationToken ct = default)
            => Throw ? throw new InvalidOperationException("directory down")
                     : Task.FromResult(Tenants.Contains(tenantId));

        public Task<bool> BranchBelongsToTenantAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Throw ? throw new InvalidOperationException("directory down")
                     : Task.FromResult(Branches.TryGetValue(branchId, out var owner) && owner == tenantId);
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId) { var previous = Id; Id = tenantId; return new Restore(this, previous); }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
        { public void Dispose() => tenant.Id = previous; }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
