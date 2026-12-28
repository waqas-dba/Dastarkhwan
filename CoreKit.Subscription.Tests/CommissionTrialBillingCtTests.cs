using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// CT-01…CT-10 (D-176, Collection Option A): trial/status snapshot
/// on accrual + exception and statement trial split (CT-02),
/// effective-rate disclosure + consent record incl. the
/// missing-rate and explicit-0% legs (CT-03), trial-start
/// activation readiness with missing-rate list (CT-04), automatic
/// statement sweep incl. episode final on expiry/cancellation
/// exactly-once with manual path retained (CT-05), platform
/// dashboard/export aggregates (CT-06), merchant trial subtotals
/// (CT-07), calc-version + statement numbering + test-order/
/// bad-debt safe defaults (CT-08). Nothing here enables charging:
/// flag-off generates and accrues nothing.
/// </summary>
public sealed class CommissionTrialBillingCtTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
    { Now = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _branchId = Guid.NewGuid();
    private readonly FakeFlags _flags = new();
    private readonly FakeFactsPort _facts = new();
    private readonly EmptyRefundPort _refunds = new();
    private readonly FakeScopeDirectory _directory = new();
    private readonly CommissionBillingService _billing;
    private readonly CommissionAccrualProcessor _processor;
    private readonly CommissionStatementService _statements;

    public CommissionTrialBillingCtTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant, _time);
        _db.Database.EnsureCreated();
        _directory.Tenants.Add(_tenantId);
        _directory.Branches[_branchId] = _tenantId;
        _billing = new CommissionBillingService(_db,
            new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformCommissionManage,
                SubscriptionPermissionNames.PlatformManage,
            }), _directory, _flags, _facts, refundFacts: _refunds);
        _processor = new CommissionAccrualProcessor(_db, _time, _flags, _facts,
            refundFacts: _refunds);
        _statements = new CommissionStatementService(_db,
            new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformCommissionManage,
                SubscriptionPermissionNames.PlatformManage,
            }), _directory, _flags, _facts, _refunds);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private DateTime Now => _time.Now.UtcDateTime;

    private Guid SeedEpisode(SubscriptionStatus status, decimal? planRate = null,
        DateTime? startsAt = null, DateTime? trialStartedAt = null,
        DateTime? trialEndsAt = null, DateTime? periodEndsAt = null,
        DateTime? cancelledAt = null, Guid? tenantId = null)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Basic", Status = PlanStatus.Published, CreatedAtUtc = Now.AddDays(-90),
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "v1",
            MonthlyPrice = 5000, AnnualPrice = 50000, Currency = "PKR",
            CommissionRatePercent = planRate, Status = PlanStatus.Published,
            CreatedAtUtc = Now.AddDays(-90), PublishedAtUtc = Now.AddDays(-90),
        };
        var start = startsAt ?? Now.AddDays(-10);
        var episode = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId ?? _tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = status,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = 5000,
            Currency = "PKR", PlanNameSnapshot = "Basic", PlanVersionNumber = 1,
            StartsAtUtc = start, CurrentPeriodStartsAtUtc = start,
            CurrentPeriodEndsAtUtc = periodEndsAt,
            TrialStartedAtUtc = trialStartedAt, TrialEndsAtUtc = trialEndsAt,
            TrialEndedAtUtc = trialEndsAt,
            CancelledAtUtc = cancelledAt,
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return episode.Id;
    }

    private void SeedPlatformRate(decimal rate)
    {
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Platform,
            RatePercent = rate, EffectiveFromUtc = Now.AddDays(-60),
            Reason = "standard", CreatedBy = _actor, CreatedAtUtc = Now.AddDays(-60),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private async Task EnableLiveAsync()
    {
        _flags.On.Add(_tenantId);
        var result = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.True(result.IsSuccess, result.Failure?.Message);
    }

    private CommissionOrderFacts Facts(Guid orderId, decimal total = 1000m,
        DateTime? completedAt = null, string channel = "Staff")
    {
        var facts = new CommissionOrderFacts(orderId, _tenantId, Guid.NewGuid(),
            _branchId, "DK-" + orderId.ToString("N")[..6], channel, "Takeaway",
            total, "PKR", completedAt ?? Now);
        _facts.ByOrder[orderId] = facts;
        return facts;
    }

    private CommissionTenantService TenantService()
    {
        _tenant.Id = _tenantId;
        return new CommissionTenantService(_db, _tenant,
            new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(
                allowed: new[] { SubscriptionPermissionNames.View }),
            _directory, _flags);
    }

    private CommissionReportService ReportService()
        => new(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformCommissionManage,
            }), _flags);

    // CT-02 + CT-08: trial order snapshots Trialing + calc version;
    // staff/test-channel order still accrues (safe default).
    [Fact]
    public async Task TrialOrder_AccruesWithTrialSnapshotAndCalcVersion()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-5), trialStartedAt: Now.AddDays(-5),
            trialEndsAt: Now.AddDays(9));
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        Facts(orderId, channel: "Staff");
        var result = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("Accrued", result.Outcome);
        var accrual = await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync();
        Assert.True(accrual.IsTrialAtCompletion);
        Assert.Equal("Trialing", accrual.SubscriptionStatusAtCompletion);
        Assert.Equal(CommissionCalc.CurrentVersion, accrual.CalcVersion);
        Assert.Equal(30m, accrual.CommissionAmount);
    }

    // CT-02: completion exactly at trial end is not trial.
    [Fact]
    public async Task OrderAtTrialEnd_IsNotTrial()
    {
        SeedEpisode(SubscriptionStatus.Active, planRate: 3m,
            startsAt: Now.AddDays(-20), trialStartedAt: Now.AddDays(-20),
            trialEndsAt: null);
        // Converted episode: durable trial end Now-6d, period
        // start moved by a later renewal to Now-1d (P1-3).
        var episode = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync();
        episode.TrialEndedAtUtc = Now.AddDays(-6);
        episode.CurrentPeriodStartsAtUtc = Now.AddDays(-1);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        Facts(orderId, completedAt: Now);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        var accrual = await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync();
        Assert.False(accrual.IsTrialAtCompletion);
        Assert.Equal("Active", accrual.SubscriptionStatusAtCompletion);
    }

    // CT-02: exception carries the snapshot; recovery stamps it on.
    [Fact]
    public async Task MissingRateException_CarriesTrialSnapshot_RecoveryStampsAccrual()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: null,
            startsAt: Now.AddDays(-5), trialStartedAt: Now.AddDays(-5),
            trialEndsAt: Now.AddDays(9));
        _flags.On.Add(_tenantId);
        // Live enablement needs a rate; seed interval directly to
        // reach the exception path (operator enabled, rate removed).
        _db.CommissionEnablements.Add(new CommissionEnablement
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Mode = "Live",
            FromUtc = Now.AddDays(-5), Reason = "test", CreatedBy = _actor,
            CreatedAtUtc = Now.AddDays(-5),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var orderId = Guid.NewGuid();
        Facts(orderId);
        var result = await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        Assert.Equal("ExceptionOpened", result.Outcome);
        var exception = await _db.CommissionExceptions.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync();
        Assert.True(exception.IsTrialAtCompletion);
        Assert.Equal("Trialing", exception.SubscriptionStatusAtCompletion);

        SeedPlatformRate(2m);
        var recovered = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("k1", "rate set"));
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);
        Assert.True(recovered.Value!.IsTrialAtCompletion);
        Assert.Equal("Trialing", recovered.Value.SubscriptionStatusAtCompletion);
    }

    // CT-03: disclosure names effective rate from any leg, missing
    // warns (never silent), consent records + replays idempotently.
    [Fact]
    public async Task Disclosure_EffectiveRateConsentAndReplay()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: null,
            startsAt: Now.AddDays(-1), trialStartedAt: Now.AddDays(-1),
            trialEndsAt: Now.AddDays(13));
        var tenant = TenantService();
        var missing = await tenant.GetDisclosureAsync();
        Assert.True(missing.IsSuccess, missing.Failure?.Message);
        Assert.Null(missing.Value!.EffectiveRatePercent);
        Assert.Equal("Missing", missing.Value.EffectiveRateSource);
        Assert.Contains("may still apply", missing.Value.DisclosureText);
        Assert.False(missing.Value.ConsentRecorded);

        SeedPlatformRate(3m);
        var shown = await tenant.GetDisclosureAsync();
        Assert.Equal(3m, shown.Value!.EffectiveRatePercent);
        Assert.Equal("Platform", shown.Value.EffectiveRateSource);
        Assert.Contains("3%", shown.Value.DisclosureText);
        Assert.Contains("bill can arrive", shown.Value.DisclosureText);
        Assert.DoesNotContain("you do not pay it now", shown.Value.DisclosureText);

        var recorded = await tenant.RecordDisclosureAsync(
            new RecordCommissionDisclosureRequest(
                CommissionDisclosureKinds.TrialStart));
        Assert.True(recorded.IsSuccess, recorded.Failure?.Message);
        Assert.Equal(3m, recorded.Value!.RatePercent);
        var replay = await tenant.RecordDisclosureAsync(
            new RecordCommissionDisclosureRequest(
                CommissionDisclosureKinds.TrialStart));
        Assert.Equal(recorded.Value.Id, replay.Value!.Id);
        Assert.Equal(1, await _db.CommissionDisclosures.IgnoreQueryFilters()
            .CountAsync());
        var after = await tenant.GetDisclosureAsync();
        Assert.True(after.Value!.ConsentRecorded);
    }

    // CT-04: missing-rate trialling shop is listed before enablement.
    [Fact]
    public async Task TrialActivation_ListsMissingRateShop()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: null,
            startsAt: Now.AddDays(-1), trialStartedAt: Now.AddDays(-1),
            trialEndsAt: Now.AddDays(13));
        var result = await ReportService().GetTrialActivationAsync();
        Assert.True(result.IsSuccess, result.Failure?.Message);
        var row = Assert.Single(result.Value!.Rows);
        Assert.Contains("MissingRate", row.Blockers);
        Assert.Contains("NoConsent", row.Blockers);
        Assert.Contains("FlagOff", row.Blockers);
        Assert.False(row.Ready);
        Assert.Equal(1, result.Value.MissingRateCount);
    }

    // CT-05 + CT-02 split + CT-08 numbering: sweep generates due
    // slice exactly once; statement carries trial split + number;
    // manual generate-due after sweep creates no second statement.
    [Fact]
    public async Task Sweep_GeneratesDueSliceExactlyOnce_WithTrialSplitAndNumber()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-40), trialStartedAt: Now.AddDays(-40),
            trialEndsAt: Now.AddDays(-26));
        await EnableLiveAsync();
        // Backdate the interval so a 30-day slice is due: close and
        // reopen is not allowed, so seed accruals inside the open
        // interval and move time forward past the slice end instead.
        var trialOrder = Guid.NewGuid();
        // Completed after the Live interval opened (zero backfill:
        // orders before enablement never enter a statement).
        Facts(trialOrder, completedAt: Now);
        await _processor.ProcessOrderAsync(_tenantId, trialOrder, Now);

        _time.Now = _time.Now.AddDays(31);
        var sweep = new CommissionStatementSweepService(_db, _statements, _time);
        var first = await sweep.RunAsync();
        Assert.Equal(1, first.StatementsGenerated);
        var statement = await _db.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync();
        Assert.Equal(30m, statement.GrossCommission);
        Assert.Equal(statement.GrossCommission,
            statement.TrialGrossCommission + statement.NonTrialGrossCommission);
        Assert.StartsWith("DK-COM-", statement.StatementNumber);
        Assert.NotNull(statement.InvoiceId);

        var second = await sweep.RunAsync();
        Assert.Equal(0, second.StatementsGenerated);
        var manual = await _statements.GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest());
        Assert.True(manual.IsSuccess, manual.Failure?.Message);
        Assert.False(manual.Value!.Changed);
        Assert.Equal(1, await _db.CommissionStatements.IgnoreQueryFilters()
            .CountAsync());
    }

    // CT-05: episode final on cancellation, exactly once, debt
    // survives; flag-off sweep generates nothing (born-dark).
    [Fact]
    public async Task Sweep_EpisodeFinalOnCancellation_ExactlyOnce()
    {
        var episodeId = SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-10), trialStartedAt: Now.AddDays(-10),
            trialEndsAt: Now.AddDays(4));
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        Facts(orderId, completedAt: Now);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);

        var episode = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == episodeId);
        episode.Status = SubscriptionStatus.Cancelled;
        episode.CancelledAtUtc = Now.AddHours(1);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _time.Now = _time.Now.AddHours(2);

        var sweep = new CommissionStatementSweepService(_db, _statements, _time);
        var first = await sweep.RunAsync();
        Assert.Equal(1, first.EpisodeFinals);
        var statement = await _db.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync();
        Assert.Equal(CommissionStatementKinds.EpisodeFinal, statement.Kind);
        Assert.Equal(30m, statement.TrialGrossCommission);
        Assert.Equal(0m, statement.NonTrialGrossCommission);

        var second = await sweep.RunAsync();
        Assert.Equal(0, second.StatementsGenerated);
        Assert.Equal(1, await _db.CommissionStatements.IgnoreQueryFilters()
            .CountAsync());
        // Commission invoice survives cancellation (payable).
        var invoice = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Purpose == InvoicePurposes.Commission);
        Assert.Equal(30m, invoice.Total);
    }

    [Fact]
    public async Task Sweep_FlagOff_GeneratesNothing()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-40), trialStartedAt: Now.AddDays(-40),
            trialEndsAt: Now.AddDays(-26));
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        Facts(orderId, completedAt: Now.AddDays(-1));
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        _flags.On.Remove(_tenantId);
        _time.Now = _time.Now.AddDays(31);
        var sweep = new CommissionStatementSweepService(_db, _statements, _time);
        var result = await sweep.RunAsync();
        Assert.Equal(0, result.StatementsGenerated);
        Assert.Equal(0, await _db.CommissionStatements.IgnoreQueryFilters()
            .CountAsync());
    }

    // CT-06 + CT-07: dashboard aggregates + export match; merchant
    // summary trial subtotal + history flag.
    [Fact]
    public async Task DashboardAndSummary_TrialAggregates()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-5), trialStartedAt: Now.AddDays(-5),
            trialEndsAt: Now.AddDays(9));
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        Facts(orderId, total: 2000m);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);

        var dashboard = await ReportService().GetDashboardAsync();
        Assert.True(dashboard.IsSuccess, dashboard.Failure?.Message);
        Assert.Equal(60m, dashboard.Value!.AccruedTrial);
        Assert.Equal(0m, dashboard.Value.AccruedNonTrial);
        Assert.Equal(60m, dashboard.Value.UnstatementedTrial);
        Assert.Single(dashboard.Value.ByStore);
        Assert.Single(dashboard.Value.ByPlan);

        var csv = await ReportService().ExportDashboardCsvAsync();
        Assert.True(csv.IsSuccess);
        Assert.Contains("accrued,all,60.00,0.00,60.00", csv.Value);

        var summary = await TenantService().GetSummaryAsync();
        Assert.True(summary.IsSuccess, summary.Failure?.Message);
        Assert.Equal(60m, summary.Value!.TrialAccruedUnbilled);
        Assert.True(summary.Value.HasCommissionHistory);
        Assert.Equal("Live", summary.Value.EnablementMode);
    }

    // CT-07: no history + not live = tab-absent signal.
    [Fact]
    public async Task Summary_DarkNoHistory_TabAbsentSignal()
    {
        SeedEpisode(SubscriptionStatus.Active, planRate: 3m);
        var summary = await TenantService().GetSummaryAsync();
        Assert.True(summary.IsSuccess, summary.Failure?.Message);
        Assert.Equal("None", summary.Value!.EnablementMode);
        Assert.False(summary.Value.HasCommissionHistory);
    }

    // CT-08: consent rows are append-only under the save guard.
    [Fact]
    public async Task DisclosureRow_AppendOnly()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-1), trialStartedAt: Now.AddDays(-1),
            trialEndsAt: Now.AddDays(13));
        var tenant = TenantService();
        var recorded = await tenant.RecordDisclosureAsync(
            new RecordCommissionDisclosureRequest(
                CommissionDisclosureKinds.TrialStart));
        Assert.True(recorded.IsSuccess);
        var row = await _db.CommissionDisclosures.IgnoreQueryFilters()
            .SingleAsync();
        row.RatePercent = 99m;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _db.SaveChangesAsync());
    }


    // ---- CT fix cycle 1 ------------------------------------------------

    // P1-3: late-processed orders after a renewal: inside the
    // frozen trial window = trial, after it (but before the moved
    // renewal period start) = NOT trial. The old period-start
    // fallback labelled the second one trial.
    [Fact]
    public async Task LateAfterRenewal_TrialSnapshotUsesFrozenTrialEnd()
    {
        _time.Now = _time.Now.AddDays(-40);
        SeedEpisode(SubscriptionStatus.Active, planRate: 3m,
            startsAt: Now, trialStartedAt: Now,
            trialEndsAt: null);
        var episode = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync();
        episode.TrialEndedAtUtc = Now.AddDays(14);
        episode.CurrentPeriodStartsAtUtc = Now.AddDays(38); // renewal moved it
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await EnableLiveAsync();
        _time.Now = _time.Now.AddDays(40);

        var trialOrder = Guid.NewGuid();
        Facts(trialOrder, completedAt: Now.AddDays(-30));
        await _processor.ProcessOrderAsync(_tenantId, trialOrder, Now);
        var paidOrder = Guid.NewGuid();
        Facts(paidOrder, completedAt: Now.AddDays(-10));
        await _processor.ProcessOrderAsync(_tenantId, paidOrder, Now);

        var accruals = await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().OrderBy(x => x.CompletedAtUtc).ToListAsync();
        Assert.Equal(2, accruals.Count);
        Assert.True(accruals[0].IsTrialAtCompletion);
        Assert.False(accruals[1].IsTrialAtCompletion);
        Assert.Equal("Active", accruals[1].SubscriptionStatusAtCompletion);
    }

    // P1-2: consent bound to rate+source+branch set; missing->set
    // and a branch rate appearing both re-ask; Enablement refused.
    [Fact]
    public async Task ConsentBound_RateChangeAndBranchRate_Reask()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: null,
            startsAt: Now.AddDays(-1), trialStartedAt: Now.AddDays(-1),
            trialEndsAt: Now.AddDays(13));
        var tenant = TenantService();
        var missingConsent = await tenant.RecordDisclosureAsync(
            new RecordCommissionDisclosureRequest(
                CommissionDisclosureKinds.TrialStart));
        Assert.True(missingConsent.IsSuccess, missingConsent.Failure?.Message);
        Assert.Null(missingConsent.Value!.RatePercent);

        var enablement = await tenant.RecordDisclosureAsync(
            new RecordCommissionDisclosureRequest(
                CommissionDisclosureKinds.Enablement));
        Assert.False(enablement.IsSuccess);

        SeedPlatformRate(3m);
        var afterSet = await tenant.GetDisclosureAsync();
        Assert.False(afterSet.Value!.ConsentRecorded);
        Assert.True(afterSet.Value.NeedsReacknowledgement);
        Assert.True(afterSet.Value.HasAnyConsent);
        Assert.Null(afterSet.Value.ConsentRatePercent);
        Assert.Equal("Missing", afterSet.Value.ConsentRateSource);
        var summary = await tenant.GetSummaryAsync();
        Assert.True(summary.Value!.ConsentNeedsReacknowledgement);
        Assert.True(summary.Value.IsTrialing);

        var bound = await tenant.RecordDisclosureAsync(
            new RecordCommissionDisclosureRequest(
                CommissionDisclosureKinds.MerchantAcknowledgement));
        Assert.True(bound.IsSuccess, bound.Failure?.Message);
        Assert.True((await tenant.GetDisclosureAsync()).Value!.ConsentRecorded);

        // Branch special rate appears: disclosure is branch-aware
        // and the standing consent no longer covers it.
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Branch,
            TenantId = _tenantId, BranchId = _branchId, RatePercent = 5m,
            EffectiveFromUtc = Now.AddHours(-1), Reason = "branch",
            CreatedBy = _actor, CreatedAtUtc = Now.AddHours(-1),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var branchShown = await tenant.GetDisclosureAsync();
        var branchRate = Assert.Single(branchShown.Value!.BranchRates!);
        Assert.Equal(_branchId, branchRate.BranchId);
        Assert.Equal(5m, branchRate.RatePercent);
        Assert.Contains("branches have their own special rate (5%)",
            branchShown.Value.DisclosureText);
        Assert.False(branchShown.Value.ConsentRecorded);
        Assert.True(branchShown.Value.NeedsReacknowledgement);

        var rebound = await tenant.RecordDisclosureAsync(
            new RecordCommissionDisclosureRequest(
                CommissionDisclosureKinds.MerchantAcknowledgement));
        Assert.True(rebound.IsSuccess, rebound.Failure?.Message);
        Assert.Contains(_branchId.ToString("N"),
            rebound.Value!.BranchRatesSnapshot);
        Assert.True((await tenant.GetDisclosureAsync()).Value!.ConsentRecorded);
    }

    // Fix cycle 2 copy: shop 0% beside a positive branch special
    // rate must not claim no commission is counted and then list
    // branch rates that do count.
    [Fact]
    public async Task Disclosure_ZeroShopRateWithBranchRate_ScopedWording()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 0m,
            startsAt: Now.AddDays(-1), trialStartedAt: Now.AddDays(-1),
            trialEndsAt: Now.AddDays(13));
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Branch,
            TenantId = _tenantId, BranchId = _branchId, RatePercent = 5m,
            EffectiveFromUtc = Now.AddHours(-1), Reason = "branch",
            CreatedBy = _actor, CreatedAtUtc = Now.AddHours(-1),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var shown = await TenantService().GetDisclosureAsync();
        Assert.Equal(0m, shown.Value!.EffectiveRatePercent);
        Assert.Contains("Your shop commission rate is 0%",
            shown.Value.DisclosureText);
        Assert.Contains("except at branches with their own special rate",
            shown.Value.DisclosureText);
        Assert.Contains("special rate (5%)", shown.Value.DisclosureText);
        Assert.DoesNotContain(
            "Your commission rate is 0%, so no commission is counted",
            shown.Value.DisclosureText);
    }

    // P2: unique consent index is the arbiter (duplicate insert
    // refused by the database, not by check-then-insert).
    [Fact]
    public async Task ConsentUniqueIndex_DuplicateInsertRefused()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-1), trialStartedAt: Now.AddDays(-1),
            trialEndsAt: Now.AddDays(13));
        var tenant = TenantService();
        var recorded = await tenant.RecordDisclosureAsync(
            new RecordCommissionDisclosureRequest(
                CommissionDisclosureKinds.TrialStart));
        Assert.True(recorded.IsSuccess);
        var row = await _db.CommissionDisclosures.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync();
        _db.CommissionDisclosures.Add(new CommissionDisclosure
        {
            Id = Guid.NewGuid(), TenantId = row.TenantId,
            SubscriptionId = row.SubscriptionId, Kind = row.Kind,
            DisclosureVersion = row.DisclosureVersion,
            RatePercent = row.RatePercent, RateSource = row.RateSource,
            EnablementMode = row.EnablementMode,
            DisclosureText = row.DisclosureText,
            BranchRatesSnapshot = row.BranchRatesSnapshot,
            ActorId = row.ActorId, CreatedAtUtc = Now.AddMinutes(1),
        });
        await Assert.ThrowsAsync<DbUpdateException>(
            () => _db.SaveChangesAsync());
    }

    // P1-1 cross-seam: the serialized payload carries exactly the
    // keys the FE contract reads (camelCase web defaults).
    [Fact]
    public async Task DashboardActivationDisclosure_PayloadKeysMatchFeContract()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-5), trialStartedAt: Now.AddDays(-5),
            trialEndsAt: Now.AddDays(9));
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        Facts(orderId, total: 2000m);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        var tenant = TenantService();
        await tenant.RecordDisclosureAsync(new RecordCommissionDisclosureRequest(
            CommissionDisclosureKinds.TrialStart));

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var dashboard = JsonDocument.Parse(JsonSerializer.Serialize(
            (await ReportService().GetDashboardAsync()).Value, options));
        var d = dashboard.RootElement;
        Assert.Equal(60m, d.GetProperty("accruedTrial").GetDecimal());
        Assert.True(d.TryGetProperty("generatedAtUtc", out _));
        Assert.True(d.TryGetProperty("overdueInvoiceCount", out _));
        Assert.True(d.TryGetProperty("liveTenantCount", out _));
        Assert.True(d.TryGetProperty("trialTenantCount", out _));
        var store = d.GetProperty("byStore")[0];
        Assert.True(store.TryGetProperty("statemented", out _));
        Assert.True(store.TryGetProperty("tenantName", out _));
        Assert.Equal(60m, store.GetProperty("accruedTrial").GetDecimal());

        var activation = JsonDocument.Parse(JsonSerializer.Serialize(
            (await ReportService().GetTrialActivationAsync()).Value, options));
        var row = activation.RootElement.GetProperty("rows")[0];
        Assert.Equal("Trialing", row.GetProperty("subscriptionStatus").GetString());
        Assert.Equal("Basic", row.GetProperty("planName").GetString());
        Assert.True(row.GetProperty("disclosureReady").GetBoolean());
        // Flag on + Live + rate + bound consent = Ready, no blockers.
        Assert.True(row.GetProperty("ready").GetBoolean());
        Assert.Equal(0, row.GetProperty("blockers").GetArrayLength());
        Assert.True(row.TryGetProperty("branchRates", out _));
        Assert.True(activation.RootElement
            .TryGetProperty("disclosureReadyCount", out _));

        var disclosure = JsonDocument.Parse(JsonSerializer.Serialize(
            (await tenant.GetDisclosureAsync()).Value, options));
        Assert.True(disclosure.RootElement
            .GetProperty("consentRecorded").GetBoolean());
        Assert.True(disclosure.RootElement
            .TryGetProperty("branchRates", out _));
        Assert.True(disclosure.RootElement
            .TryGetProperty("needsReacknowledgement", out _));
    }

    // P2 Ready semantics: blockers present => never Ready.
    [Fact]
    public async Task TrialActivation_BlockersMeanNotReady_DisclosureReadySeparate()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-1), trialStartedAt: Now.AddDays(-1),
            trialEndsAt: Now.AddDays(13));
        var tenant = TenantService();
        await tenant.RecordDisclosureAsync(new RecordCommissionDisclosureRequest(
            CommissionDisclosureKinds.TrialStart));
        var result = await ReportService().GetTrialActivationAsync();
        var row = Assert.Single(result.Value!.Rows);
        Assert.True(row.DisclosureReady);
        Assert.False(row.Ready);
        Assert.Contains("NotLiveEnabled", row.Blockers);
        Assert.Contains("FlagOff", row.Blockers);
        Assert.Equal(0, result.Value.ReadyCount);
        Assert.Equal(1, result.Value.DisclosureReadyCount);
    }

    // P2 CSV: formula-injection + quoting on plan/shop names.
    [Fact]
    public async Task DashboardCsv_EscapesFormulaAndCommaNames()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-5), trialStartedAt: Now.AddDays(-5),
            trialEndsAt: Now.AddDays(9));
        var episode = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync();
        episode.PlanNameSnapshot = "=2+5,\"evil\"";
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        Facts(orderId);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        var csv = await ReportService().ExportDashboardCsvAsync();
        Assert.True(csv.IsSuccess);
        Assert.Contains("\"'=2+5,\"\"evil\"\"\"", csv.Value);
    }

    // P2 sweep cursor: bounded passes rotate tenants, none starved.
    // Fix cycle 2: deterministic GUIDs spanning the first-field
    // sign boundary (00000001… / 7fffffff… / 80000000…), inserted
    // out of order. The sweep sorts in memory with Guid.CompareTo
    // — the same comparer the cursor search uses — so rotation
    // order is pinned by construction, never by however the
    // database provider happens to order uuids.
    [Fact]
    public async Task SweepCursor_RotatesTenantsAcrossPasses()
    {
        CommissionStatementSweepService.ResetCursorForTests();
        var tenants = new[]
        {
            Guid.Parse("80000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000001-0000-0000-0000-000000000002"),
            Guid.Parse("7fffffff-0000-0000-0000-000000000003"),
        };
        foreach (var tenantId in tenants)
            _db.CommissionEnablements.Add(new CommissionEnablement
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Mode = "Live",
                FromUtc = Now.AddDays(-1), Reason = "test",
                CreatedBy = _actor, CreatedAtUtc = Now.AddDays(-1),
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var sweep = new CommissionStatementSweepService(_db, _statements, _time);
        var seen = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var result = await sweep.RunAsync(maxTenants: 1);
            Assert.Equal(1, result.TenantsScanned);
            seen.Add(Assert.Single(result.TenantIds!));
        }
        Assert.Equal(3, seen.Distinct().Count());
        // CompareTo order, named explicitly so the expectation
        // cannot drift with the implementation's sort.
        Assert.Equal(new[] { tenants[1], tenants[2], tenants[0] }, seen);
        CommissionStatementSweepService.ResetCursorForTests();
    }

    // CT-09 expiry final (cancellation twin exists above).
    [Fact]
    public async Task Sweep_EpisodeFinalOnExpiry_ExactlyOnce()
    {
        var episodeId = SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-10), trialStartedAt: Now.AddDays(-10),
            trialEndsAt: Now.AddDays(4));
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        Facts(orderId, completedAt: Now);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        var episode = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == episodeId);
        episode.Status = SubscriptionStatus.Expired;
        episode.CurrentPeriodEndsAtUtc = Now.AddHours(1);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _time.Now = _time.Now.AddHours(2);
        var sweep = new CommissionStatementSweepService(_db, _statements, _time);
        var first = await sweep.RunAsync();
        Assert.Equal(1, first.EpisodeFinals);
        var second = await sweep.RunAsync();
        Assert.Equal(0, second.StatementsGenerated);
        Assert.Equal(1, await _db.CommissionStatements.IgnoreQueryFilters()
            .CountAsync());
    }

    // CT-09: overdue commission never suspends the shop, and COD
    // cash is not commission money (outstanding splits by purpose).
    [Fact]
    public async Task OverdueCommission_NoSuspension_CodSeparated()
    {
        var episodeId = SeedEpisode(SubscriptionStatus.Trialing, planRate: 3m,
            startsAt: Now.AddDays(-40), trialStartedAt: Now.AddDays(-40),
            trialEndsAt: Now.AddDays(-26));
        await EnableLiveAsync();
        var orderId = Guid.NewGuid();
        Facts(orderId, total: 1000m, completedAt: Now, channel: "Delivery");
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        _time.Now = _time.Now.AddDays(31);
        var sweep = new CommissionStatementSweepService(_db, _statements, _time);
        await sweep.RunAsync();
        var invoice = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Purpose == InvoicePurposes.Commission);
        Assert.Equal(30m, invoice.Total);
        // Past due + another sweep: debt stands, shop not suspended.
        _time.Now = new DateTimeOffset(
            invoice.DueAtUtc.AddDays(10), TimeSpan.Zero);
        await sweep.RunAsync();
        var episode = await _db.Subscriptions.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == episodeId);
        Assert.NotEqual(SubscriptionStatus.Suspended, episode.Status);
        var summary = await TenantService().GetSummaryAsync();
        Assert.Equal(30m, summary.Value!.OutstandingCommission);
        Assert.Equal(0m, summary.Value.OutstandingSubscription);
        var disclosure = await TenantService().GetDisclosureAsync();
        Assert.Contains("COD) is your money", disclosure.Value!.DisclosureText);
    }

    // P2 tab history: open exception alone keeps history true.
    [Fact]
    public async Task Summary_OpenExceptionOnly_HistoryTrue()
    {
        SeedEpisode(SubscriptionStatus.Trialing, planRate: null,
            startsAt: Now.AddDays(-5), trialStartedAt: Now.AddDays(-5),
            trialEndsAt: Now.AddDays(9));
        _flags.On.Add(_tenantId);
        _db.CommissionEnablements.Add(new CommissionEnablement
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Mode = "Live",
            FromUtc = Now.AddDays(-5), Reason = "test", CreatedBy = _actor,
            CreatedAtUtc = Now.AddDays(-5),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var orderId = Guid.NewGuid();
        Facts(orderId);
        await _processor.ProcessOrderAsync(_tenantId, orderId, Now);
        var summary = await TenantService().GetSummaryAsync();
        Assert.True(summary.Value!.HasCommissionHistory);
        Assert.Equal(1, summary.Value.OpenExceptionCount);
    }

    private sealed class FakeFlags : IFeatureFlagEvaluator
    {
        public HashSet<Guid> On { get; } = new();
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(
                key == KnownFeatureFlags.SubscriptionCommission
                && On.Contains(tenantId));
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(
                tenantId, "Development", 1,
                new Dictionary<string, bool>
                {
                    [KnownFeatureFlags.SubscriptionCommission] =
                        On.Contains(tenantId),
                }));
    }

    private sealed class FakeFactsPort : ICommissionOrderFactsPort
    {
        public Dictionary<Guid, CommissionOrderFacts> ByOrder { get; } = new();
        public Task<CommissionOrderFacts?> GetAsync(Guid orderId,
            CancellationToken ct = default)
            => Task.FromResult(ByOrder.GetValueOrDefault(orderId));
        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId,
            int take, CancellationToken ct = default)
            => Task.FromResult(Page(ByOrder.Values
                .Where(x => x.CompletedAtUtc >= fromUtc), take));
        public Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
            => Task.FromResult(Page(ByOrder.Values.Where(x =>
                x.TenantId == tenantId && x.CompletedAtUtc >= fromUtc
                && x.CompletedAtUtc < toUtcExclusive), take));
        private static CommissionOrderFactsPage Page(
            IEnumerable<CommissionOrderFacts> rows, int take)
        {
            var list = rows.OrderBy(x => x.CompletedAtUtc).Take(take).ToList();
            return new CommissionOrderFactsPage(list,
                list.LastOrDefault()?.CompletedAtUtc,
                list.LastOrDefault()?.OrderId, list.Count);
        }
    }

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

    private sealed class FakeScopeDirectory : ICommissionScopeDirectory
    {
        public HashSet<Guid> Tenants { get; } = new();
        public Dictionary<Guid, Guid> Branches { get; } = new();
        public Task<bool> TenantExistsAsync(Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(Tenants.Contains(tenantId));
        public Task<bool> BranchBelongsToTenantAsync(Guid tenantId,
            Guid branchId, CancellationToken ct = default)
            => Task.FromResult(Branches.TryGetValue(branchId, out var owner)
                && owner == tenantId);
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
