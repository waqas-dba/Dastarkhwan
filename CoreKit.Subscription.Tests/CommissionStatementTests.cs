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
/// BILL-06 commission statements + shadow preview (D-174,
/// BILL-02 §7/§8.5/§2): canonical slice periods (monthly 30-day
/// anchor, annual 12×30 + 5-day stub, generating-episode and
/// cycle-switch re-anchors, gap truncation), watermark + zero-row
/// skip, zero-net/negative/positive issuance intent (no invoice
/// is created — BILL-07), atomic claim totals from the claimed
/// set, boundary completion in the next slice, shadow preview
/// non-claiming, Live preview equals the would-be claim, final
/// frozen bounds + supplemental derivation by owner interval,
/// derived pending-final (flag/exceptions/force persistence),
/// pre-statement drain completeness, deferred-head scan-ahead
/// starvation fix, BILL-05 P1 residuals (heal-close flag-off
/// deferral, waive-heal drive, durable refund-drive marker),
/// statement reads either-key, and append-only guards.
/// SQLite leg: advisory-lock claim concurrency, RLS and the
/// UPDATE…RETURNING claim are PostgreSQL proofs
/// (CommissionStatementPgTests); everything asserted here is
/// provider-independent behaviour over the identical predicates.
/// </summary>
public sealed class CommissionStatementTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero) };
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
    private readonly CommissionStatementService _statements;

    public CommissionStatementTests()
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
        _billing = Billing();
        _adjustments = new CommissionAdjustmentService(_db,
            new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformCommissionManage,
                SubscriptionPermissionNames.PlatformManage,
            }), _directory);
        _processor = new CommissionAccrualProcessor(_db, _time, _flags, _facts,
            refundFacts: _refunds);
        _statements = Statements(SubscriptionPermissionNames.PlatformCommissionManage);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CommissionBillingService Billing(
        ICommissionRefundFactsPort? refundFacts = null)
        => new(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformCommissionManage,
                SubscriptionPermissionNames.PlatformManage,
            }), _directory, _flags, _facts,
            refundFacts: refundFacts ?? _refunds);

    private CommissionStatementService Statements(params string[] permissions)
        => new(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: permissions),
            _directory, _flags, _facts, _refunds);

    private DateTime Now => _time.Now.UtcDateTime;
    private DateTime T0 => new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
    private void Advance(TimeSpan by) => _time.Now += by;
    private void SetNow(DateTime at)
        => _time.Now = new DateTimeOffset(at, TimeSpan.Zero);

    private Guid SeedEpisode(Guid tenantId, BillingCycle cycle = BillingCycle.Monthly,
        DateTime? startsAt = null, DateTime? periodStartsAt = null)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Premium", Status = PlanStatus.Published,
            CreatedAtUtc = Now.AddDays(-400),
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "v1",
            MonthlyPrice = 5000, AnnualPrice = 50000, Currency = "PKR",
            Status = PlanStatus.Published, CreatedAtUtc = Now.AddDays(-400),
            PublishedAtUtc = Now.AddDays(-400),
        };
        var episode = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
            BillingCycle = cycle, AgreedPrice = 5000, Currency = "PKR",
            PlanNameSnapshot = "Premium", PlanVersionNumber = 1,
            StartsAtUtc = startsAt ?? T0.AddDays(-30),
            CurrentPeriodStartsAtUtc = periodStartsAt ?? startsAt ?? T0.AddDays(-30),
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return episode.Id;
    }

    private void SeedPlatformRate(decimal rate = 3m)
    {
        if (_db.CommissionRates.IgnoreQueryFilters().AsNoTracking()
                .Any(x => x.Scope == CommissionRateScope.Platform)) return;
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Platform,
            RatePercent = rate, EffectiveFromUtc = T0.AddDays(-400),
            Reason = "test rate", CreatedBy = _actor,
            CreatedAtUtc = T0.AddDays(-400),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private async Task GoLiveAsync(Guid? tenantId = null,
        BillingCycle cycle = BillingCycle.Monthly, DateTime? episodeStartsAt = null)
    {
        var tenant = tenantId ?? _tenantId;
        _flags.On.Add(tenant);
        SeedPlatformRate();
        SeedEpisode(tenant, cycle, episodeStartsAt);
        var result = await _billing.EnableAsync(tenant,
            new EnableCommissionRequest("Live", "go live"));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.True(result.Value!.Changed);
    }

    private CommissionOrderFacts Facts(Guid orderId, Guid? tenantId = null,
        decimal? total = 1000m, string? currency = "PKR",
        DateTime? completedAt = null, Guid? branchId = null,
        string orderNumber = "DK-1")
        => new(orderId, tenantId ?? _tenantId, Guid.NewGuid(),
            branchId ?? _branchId, orderNumber, "Staff", "Takeaway",
            total, currency, completedAt ?? Now);

    private async Task<Guid> AccrueAsync(DateTime completedAt,
        decimal total = 1000m, Guid? tenantId = null, string orderNumber = "DK-1")
    {
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, tenantId, total,
            completedAt: completedAt, orderNumber: orderNumber,
            branchId: tenantId == _otherTenantId ? _otherBranchId : _branchId);
        var result = await _processor.ProcessOrderAsync(
            tenantId ?? _tenantId, orderId, completedAt);
        Assert.Equal("Accrued", result.Outcome);
        return orderId;
    }

    private async Task<List<CommissionStatement>> StatementRowsAsync(Guid? tenantId = null)
        => await _db.CommissionStatements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => tenantId == null || x.TenantId == tenantId)
            .OrderBy(x => x.PeriodStartUtc).ThenBy(x => x.IssuedAtUtc).ToListAsync();

    private async Task<CommissionTenantState?> StateAsync(Guid? tenantId = null)
        => await _db.CommissionTenantStates.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == (tenantId ?? _tenantId));

    // ------------------------------------------------------------------
    // Canonical periods
    // ------------------------------------------------------------------

    [Fact]
    public async Task MonthlyCanonical_BoundaryCompletionNextSlice_IssuesCommissionInvoice()
    {
        await GoLiveAsync(); // episode anchor T0-30d, slice [T0, T0+30d)
        await AccrueAsync(T0.AddDays(1));
        await AccrueAsync(T0.AddDays(30), orderNumber: "DK-boundary");
        SetNow(T0.AddDays(30));

        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal("Canonical", statement.Kind);
        Assert.Equal(T0, statement.PeriodStartUtc);
        Assert.Equal(T0.AddDays(30), statement.PeriodEndUtc);
        Assert.Equal(30m, statement.GrossCommission);
        Assert.Equal(30m, statement.PreCreditNetAmount);
        Assert.Equal(1, statement.AccrualCount);
        Assert.Equal("Issued", statement.Status);
        // BILL-07: the commission invoice issues in the claim
        // transaction, linked exactly once, due frozen on both.
        Assert.Equal("Issued", statement.IssuanceState);
        Assert.NotNull(statement.InvoiceId);
        Assert.NotNull(statement.DueAtUtc);
        Assert.Equal(30m, statement.AmountDueAtIssue);
        Assert.Equal(T0.AddDays(30), (await StateAsync())!.LastStatementPeriodEndUtc);
        var invoice = Assert.Single(await _db.Invoices.IgnoreQueryFilters()
            .Include(x => x.Lines).AsNoTracking().ToListAsync());
        Assert.Equal(statement.InvoiceId, invoice.Id);
        Assert.Equal("Commission", invoice.Purpose);
        Assert.Equal($"commission-invoice:{statement.Id:N}", invoice.OperationKey);
        Assert.Equal(30m, invoice.Total);
        Assert.Equal(0m, invoice.Paid);
        Assert.Equal(statement.DueAtUtc, invoice.DueAtUtc);
        var line = Assert.Single(invoice.Lines);
        Assert.Equal("Commission", line.LineKind);
        Assert.Equal(statement.Id, line.CommissionStatementId);
        var audit = await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation == "commission.statement_issued").ToListAsync();
        Assert.Single(audit);

        // Boundary completion belongs to the next slice.
        SetNow(T0.AddDays(60));
        var second = await _statements.GenerateDueAsync(_tenantId, _actor);
        var next = Assert.Single(second.Generated);
        Assert.Equal(T0.AddDays(30), next.PeriodStartUtc);
        Assert.Equal(T0.AddDays(60), next.PeriodEndUtc);
        Assert.Equal(30m, next.GrossCommission);

        // Repeated generation is a no-op (watermark + uniques).
        var repeat = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(repeat.Generated);
        Assert.Equal(2, (await StatementRowsAsync()).Count);
    }

    [Fact]
    public async Task LiveBeforeEpisodeStart_FirstSliceStartsAtEpisodeStart_ClaimsPreEpisodeAccrualOnce()
    {
        // BILL-10 P1-2: Live opens at T0 against a future-dated
        // episode starting T0+10 (precondition accepts the latest
        // episode). Canonical generation must not stick at the
        // interval FromUtc where no episode had started: the
        // first slice is [episode start, +30d), and the accrual
        // completed inside the Live interval before the episode
        // started claims on it as a late line (claim predicate is
        // interval-FromUtc..cutoff, no period-start lower bound),
        // exactly once.
        await GoLiveAsync(episodeStartsAt: T0.AddDays(10));
        var preEpisodeOrder = await AccrueAsync(T0.AddDays(2),
            orderNumber: "DK-pre-episode");
        await AccrueAsync(T0.AddDays(15), orderNumber: "DK-in-slice");

        // Slice not yet due at episode start + 29d.
        SetNow(T0.AddDays(39));
        var early = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(early.Generated);

        SetNow(T0.AddDays(40));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal("Canonical", statement.Kind);
        Assert.Equal(T0.AddDays(10), statement.PeriodStartUtc);
        Assert.Equal(T0.AddDays(40), statement.PeriodEndUtc);
        Assert.Equal(2, statement.AccrualCount);
        Assert.Equal(60m, statement.GrossCommission);
        Assert.Equal(T0.AddDays(40),
            (await StateAsync())!.LastStatementPeriodEndUtc);
        var preEpisodeAccrual = await _db.CommissionAccruals
            .IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.OrderId == preEpisodeOrder);
        Assert.Equal(statement.Id, preEpisodeAccrual.StatementId);

        // Next slice claims only its own accrual: the pre-episode
        // row is never claimed twice and generation keeps moving.
        await AccrueAsync(T0.AddDays(41), orderNumber: "DK-next-slice");
        SetNow(T0.AddDays(70));
        var second = await _statements.GenerateDueAsync(_tenantId, _actor);
        var next = Assert.Single(second.Generated);
        Assert.Equal(T0.AddDays(40), next.PeriodStartUtc);
        Assert.Equal(T0.AddDays(70), next.PeriodEndUtc);
        Assert.Equal(1, next.AccrualCount);
        Assert.Equal(30m, next.GrossCommission);
        Assert.Equal(2, (await StatementRowsAsync()).Count);
    }

    [Fact]
    public async Task DisableBeforeEpisodeStart_GenerateDuePendingEpisode_NoSpin_FinalAfterStartOnce()
    {
        // BILL-11 deferred-final spin: Live opens at T0 against an
        // episode starting T0+10 and is disabled at T0+3, before
        // the episode starts. The final candidate exists but no
        // generating episode exists at its period start or now,
        // so generation must answer the honest pending_episode
        // outcome promptly — not exhaust claim retries into a
        // mislabelled pending_flag, and not spin generate-due to
        // its iteration cap. Nothing is claimed; attention still
        // counts the pending final; once the episode starts the
        // final issues exactly once with its frozen bounds.
        await GoLiveAsync(episodeStartsAt: T0.AddDays(10));
        var orderId = await AccrueAsync(T0.AddDays(2),
            orderNumber: "DK-deferred-final");

        SetNow(T0.AddDays(3));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close before episode"));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);
        Assert.Equal("pending_episode", disabled.Value!.FinalStatement);
        Assert.Equal("Pending",
            disabled.Value.Enablement!.FinalStatementState);
        Assert.Empty(await StatementRowsAsync());

        var due = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(due.Generated);
        Assert.Equal("pending_episode", due.FinalStatement);
        Assert.Equal("subscription.commission_pending_episode",
            due.BlockedReason);
        Assert.Empty(await StatementRowsAsync());
        var accrual = await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.OrderId == orderId);
        Assert.Null(accrual.StatementId);

        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.True(preview.IsSuccess, preview.Failure?.Message);
        Assert.Equal("pending_episode", preview.Value!.PendingFinalState);

        // Attention (both keys, BILL-11 P1-1) still counts it.
        var attentionService = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(
                allowed: new[]
                {
                    SubscriptionPermissionNames.PlatformManage,
                    SubscriptionPermissionNames.PlatformCommissionManage,
                }));
        var attention = await attentionService.GetPlatformAttentionAsync();
        Assert.True(attention.IsSuccess, attention.Failure?.Message);
        Assert.Equal(1, attention.Value!.PendingCommissionFinalStatements);
        // BILL-11 P2-2 row-bearing leg: surfacing and the queue
        // count agree (pending_episode surfaces AND counts).
        var queue = await attentionService.GetCommissionQueueCountsAsync();
        Assert.True(queue.IsSuccess, queue.Failure?.Message);
        Assert.Equal(1, queue.Value!.PendingFinalStatements);

        // After the episode starts: exactly one final, frozen
        // bounds [Live From, close), claiming the pre-episode
        // accrual once. A repeat is a no-op.
        SetNow(T0.AddDays(11));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal("Final", statement.Kind);
        Assert.Equal(T0, statement.PeriodStartUtc);
        Assert.Equal(T0.AddDays(3), statement.PeriodEndUtc);
        Assert.Equal(30m, statement.GrossCommission);
        Assert.Equal(1, statement.AccrualCount);
        var repeat = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(repeat.Generated);
        Assert.Equal("none", repeat.FinalStatement);
        Assert.Single(await StatementRowsAsync());
        var settled = await attentionService.GetPlatformAttentionAsync();
        Assert.Equal(0, settled.Value!.PendingCommissionFinalStatements);
    }

    [Fact]
    public async Task LiveToShadowBeforeEpisodeStart_GenerateDuePendingEpisode_FinalAfterStartOnce()
    {
        // BILL-11 variant: Live→Shadow before the first episode
        // starts defers the final the same way; generate-due
        // answers pending_episode without spinning or claiming,
        // and the final issues once after the episode starts.
        await GoLiveAsync(episodeStartsAt: T0.AddDays(10));
        await AccrueAsync(T0.AddDays(2),
            orderNumber: "DK-deferred-shadow");

        SetNow(T0.AddDays(3));
        var switched = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "back to shadow"));
        Assert.True(switched.IsSuccess, switched.Failure?.Message);
        Assert.True(switched.Value!.Changed);
        Assert.Equal("pending_episode", switched.Value.FinalStatement);
        Assert.Empty(await StatementRowsAsync());

        var due = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(due.Generated);
        Assert.Equal("pending_episode", due.FinalStatement);
        Assert.Equal("subscription.commission_pending_episode",
            due.BlockedReason);
        Assert.Empty(await StatementRowsAsync());

        SetNow(T0.AddDays(11));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal("Final", statement.Kind);
        Assert.Equal(T0, statement.PeriodStartUtc);
        Assert.Equal(T0.AddDays(3), statement.PeriodEndUtc);
        Assert.Equal(30m, statement.GrossCommission);
        var repeat = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(repeat.Generated);
        Assert.Single(await StatementRowsAsync());
    }

    private SubscriptionService PlatformCountsService()
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(
                allowed: new[]
                {
                    SubscriptionPermissionNames.PlatformManage,
                }));

    [Fact]
    public async Task DisableBeforeEpisodeStart_ZeroRows_NoPendingEpisode_CountAgrees()
    {
        // BILL-11 P2-2 zero-row leg: Live closed before the first
        // episode starts with no accruals and no exceptions.
        // Nothing is owed, so no surface may call it an
        // actionable pending_episode final while the queue count
        // reads 0 — disable, preview and generate-due answer the
        // honest none, and the zero-row final still decides as a
        // watermark-advancing skip once the episode starts.
        await GoLiveAsync(episodeStartsAt: T0.AddDays(10));
        SetNow(T0.AddDays(3));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close before episode, no orders"));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);
        Assert.Equal("none", disabled.Value!.FinalStatement);
        Assert.Null(disabled.Value.Enablement!.FinalStatementState);
        Assert.Empty(await StatementRowsAsync());

        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.True(preview.IsSuccess, preview.Failure?.Message);
        Assert.Null(preview.Value!.PendingFinalState);

        var due = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(due.Generated);
        Assert.Equal("none", due.FinalStatement);
        Assert.Null(due.BlockedReason);

        var counts = PlatformCountsService();
        var queue = await counts.GetCommissionQueueCountsAsync();
        Assert.True(queue.IsSuccess, queue.Failure?.Message);
        Assert.Equal(0, queue.Value!.PendingFinalStatements);
        Assert.Equal(0, queue.Value.OpenExceptions);
        var attention = await counts.GetPlatformAttentionAsync();
        Assert.Equal(0, attention.Value!.PendingCommissionFinalStatements);

        // After the episode starts the deferred zero-row final
        // decides exactly once as a skip (watermark to the frozen
        // close), never as a statement.
        SetNow(T0.AddDays(11));
        var afterStart = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(afterStart.Generated);
        Assert.Equal("none", afterStart.FinalStatement);
        Assert.Equal(1, afterStart.SkippedZeroCount);
        Assert.Equal(T0.AddDays(3),
            (await StateAsync())!.LastStatementPeriodEndUtc);
        Assert.Empty(await StatementRowsAsync());
    }

    [Fact]
    public async Task DisableBeforeEpisodeStart_ForcedExceptionOnly_NoPendingEpisode_CountAgrees()
    {
        // BILL-11 P2-2 forced-exception-only leg: the operator
        // forced the final past the one open exception at close
        // and no rows are owed, so the final is decided — it must
        // not resurface as pending_episode pre-episode while the
        // queue count reads 0. The exception itself stays open
        // and counted; recovery later still lands supplemental
        // (proven in ForcedZeroRowFinal_DecidedNotPending).
        await GoLiveAsync(episodeStartsAt: T0.AddDays(10));
        var badOrder = Guid.NewGuid();
        _facts.ByOrder[badOrder] = Facts(badOrder, total: null,
            completedAt: T0.AddDays(1));
        var opened = await _processor.ProcessOrderAsync(
            _tenantId, badOrder, T0.AddDays(1));
        Assert.Equal("ExceptionOpened", opened.Outcome);

        SetNow(T0.AddDays(3));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close forced", ForceFinal: true));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);
        Assert.Equal("none", disabled.Value!.FinalStatement);
        Assert.Empty(await StatementRowsAsync());

        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.Null(preview.Value!.PendingFinalState);
        var due = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(due.Generated);
        Assert.Equal("none", due.FinalStatement);
        Assert.Null(due.BlockedReason);

        var queue = await PlatformCountsService()
            .GetCommissionQueueCountsAsync();
        Assert.Equal(0, queue.Value!.PendingFinalStatements);
        Assert.Equal(1, queue.Value.OpenExceptions);

        // After the episode starts: zero-row skip decides it,
        // watermark to the frozen close, exception still open.
        SetNow(T0.AddDays(11));
        var afterStart = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(afterStart.Generated);
        Assert.Equal("none", afterStart.FinalStatement);
        Assert.Equal(T0.AddDays(3),
            (await StateAsync())!.LastStatementPeriodEndUtc);
        var settled = await PlatformCountsService()
            .GetCommissionQueueCountsAsync();
        Assert.Equal(0, settled.Value!.PendingFinalStatements);
        Assert.Equal(1, settled.Value.OpenExceptions);
    }

    [Fact]
    public async Task DisableBeforeEpisodeStart_UnforcedException_PendingExceptions_CountAgrees()
    {
        // BILL-11 P2-2 unforced leg: an unforced open exception
        // DOES block the final pre-episode — pending_exceptions
        // surfaces and the queue count includes it. Only the
        // nothing-owed candidate was suppressed.
        await GoLiveAsync(episodeStartsAt: T0.AddDays(10));
        var badOrder = Guid.NewGuid();
        _facts.ByOrder[badOrder] = Facts(badOrder, total: null,
            completedAt: T0.AddDays(1));
        await _processor.ProcessOrderAsync(_tenantId, badOrder, T0.AddDays(1));

        SetNow(T0.AddDays(3));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close unforced"));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);
        Assert.Equal("pending_exceptions", disabled.Value!.FinalStatement);

        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.Equal("pending_exceptions", preview.Value!.PendingFinalState);
        var due = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Equal("pending_exceptions", due.FinalStatement);

        var queue = await PlatformCountsService()
            .GetCommissionQueueCountsAsync();
        Assert.Equal(1, queue.Value!.PendingFinalStatements);
        Assert.Equal(1, queue.Value.OpenExceptions);
    }

    [Fact]
    public async Task AnnualStubThenThirtyDaySlices_ZeroRowSkipAdvancesWatermark()
    {
        // Annual anchor T0-360d: boundaries T0 (360), T0+5 (365
        // stub end), T0+35, ... Enable at T0 inside the stub.
        await GoLiveAsync(cycle: BillingCycle.Annual,
            episodeStartsAt: T0.AddDays(-360));

        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.True(preview.IsSuccess, preview.Failure?.Message);
        Assert.Equal(T0, preview.Value!.PeriodStartUtc);
        Assert.Equal(T0.AddDays(5), preview.Value.PeriodEndUtc);

        SetNow(T0.AddDays(5));
        var stub = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(stub.Generated); // zero-row: no statement
        Assert.Equal(1, stub.SkippedZeroCount);
        Assert.Equal(T0.AddDays(5), (await StateAsync())!.LastStatementPeriodEndUtc);
        Assert.Empty(await StatementRowsAsync());

        await AccrueAsync(T0.AddDays(6));
        SetNow(T0.AddDays(35));
        var slice = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(slice.Generated);
        Assert.Equal(T0.AddDays(5), statement.PeriodStartUtc);
        Assert.Equal(T0.AddDays(35), statement.PeriodEndUtc);
        Assert.Equal(30m, statement.PreCreditNetAmount);
    }

    [Fact]
    public async Task GeneratingEpisodeChange_TruncatesSliceAndReanchors()
    {
        var firstEpisode = Guid.Empty;
        _flags.On.Add(_tenantId);
        SeedPlatformRate();
        firstEpisode = SeedEpisode(_tenantId);
        var enable = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.True(enable.IsSuccess, enable.Failure?.Message);
        await AccrueAsync(T0.AddDays(1));

        SetNow(T0.AddDays(10));
        var first = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == firstEpisode);
        first.Status = SubscriptionStatus.Cancelled;
        first.CancelledAtUtc = T0.AddDays(10);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var successor = SeedEpisode(_tenantId, BillingCycle.Annual,
            startsAt: T0.AddDays(10));
        await AccrueAsync(T0.AddDays(11), orderNumber: "DK-2");

        SetNow(T0.AddDays(40));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Equal(2, generated.Generated.Count);
        var truncated = generated.Generated[0];
        Assert.Equal(T0, truncated.PeriodStartUtc);
        Assert.Equal(T0.AddDays(10), truncated.PeriodEndUtc);
        Assert.Equal(firstEpisode, truncated.SubscriptionId);
        var reanchored = generated.Generated[1];
        Assert.Equal(T0.AddDays(10), reanchored.PeriodStartUtc);
        Assert.Equal(T0.AddDays(40), reanchored.PeriodEndUtc);
        Assert.Equal(successor, reanchored.SubscriptionId);
        var state = await StateAsync();
        Assert.Equal(T0.AddDays(10), state!.SlicePatternAnchorUtc);
        Assert.Equal("Annual", state.SlicePatternCycle);
    }

    [Fact]
    public async Task BillingCycleSwitch_TruncatesSliceAndReanchors()
    {
        // Stored-pattern scenario: the first generation stores
        // (episode start, Monthly); a later cycle switch then
        // truncates the slice in progress at the switch event.
        // (A switch before first generation initializes the
        // pattern to the new cycle at episode start, §7.1 literal.)
        _flags.On.Add(_tenantId);
        SeedPlatformRate();
        var episodeId = SeedEpisode(_tenantId);
        var enable = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.True(enable.IsSuccess, enable.Failure?.Message);
        await AccrueAsync(T0.AddDays(1));
        SetNow(T0.AddDays(30));
        var first = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Single(first.Generated);
        Assert.Equal("Monthly", (await StateAsync())!.SlicePatternCycle);

        // Pending cycle applied at the T0+40d period roll.
        var episode = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == episodeId);
        episode.BillingCycle = BillingCycle.Annual;
        episode.CurrentPeriodStartsAtUtc = T0.AddDays(40);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await AccrueAsync(T0.AddDays(35), orderNumber: "DK-2");
        await AccrueAsync(T0.AddDays(45), orderNumber: "DK-3");

        SetNow(T0.AddDays(70));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Equal(2, generated.Generated.Count);
        Assert.Equal(T0.AddDays(30), generated.Generated[0].PeriodStartUtc);
        Assert.Equal(T0.AddDays(40), generated.Generated[0].PeriodEndUtc);
        Assert.Equal(T0.AddDays(40), generated.Generated[1].PeriodStartUtc);
        Assert.Equal(T0.AddDays(70), generated.Generated[1].PeriodEndUtc);
        var state = await StateAsync();
        Assert.Equal(T0.AddDays(40), state!.SlicePatternAnchorUtc);
        Assert.Equal("Annual", state.SlicePatternCycle);
    }

    [Fact]
    public async Task ReEnable_PeriodNeverSpansGap()
    {
        await GoLiveAsync();
        await AccrueAsync(T0.AddDays(1));
        SetNow(T0.AddDays(5));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("pause"));
        Assert.Equal("issued", disabled.Value!.FinalStatement);

        SetNow(T0.AddDays(20));
        var reenabled = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "back"));
        Assert.True(reenabled.IsSuccess, reenabled.Failure?.Message);
        await AccrueAsync(T0.AddDays(21), orderNumber: "DK-2");

        SetNow(T0.AddDays(30));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var canonical = Assert.Single(generated.Generated);
        Assert.Equal("Canonical", canonical.Kind);
        Assert.Equal(T0.AddDays(20), canonical.PeriodStartUtc);
        Assert.Equal(T0.AddDays(30), canonical.PeriodEndUtc);
        Assert.Equal(1, canonical.AccrualCount);
    }

    // ------------------------------------------------------------------
    // Zero / negative / totals
    // ------------------------------------------------------------------

    [Fact]
    public async Task ZeroNet_StatementNoCreditNoInvoice()
    {
        await GoLiveAsync();
        await AccrueAsync(T0.AddDays(1)); // +30
        SetNow(T0.AddDays(2));
        var manual = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualCredit", 30m, "goodwill", "k-zero"));
        Assert.True(manual.IsSuccess, manual.Failure?.Message);

        SetNow(T0.AddDays(30));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal(30m, statement.GrossCommission);
        Assert.Equal(-30m, statement.ManualAdjustmentNet);
        Assert.Equal(0m, statement.PreCreditNetAmount);
        Assert.Equal("NotRequired", statement.IssuanceState);
        Assert.Equal(0m, statement.CreditEarned);
        Assert.Empty(await _db.CommissionCredits.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync());
        Assert.Empty(await _db.Invoices.IgnoreQueryFilters().AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task NegativeNet_MintsCommissionCreditExactlyOnce()
    {
        await GoLiveAsync();
        SetNow(T0.AddDays(1));
        var manual = await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualCredit", 50m, "correction", "k-neg"));
        Assert.True(manual.IsSuccess, manual.Failure?.Message);

        SetNow(T0.AddDays(30));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal(-50m, statement.PreCreditNetAmount);
        Assert.Equal(50m, statement.CreditEarned);
        Assert.Equal("NotRequired", statement.IssuanceState);
        var credit = Assert.Single(await _db.CommissionCredits
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(50m, credit.Amount);
        Assert.Equal("NegativeStatement", credit.SourceKind);
        Assert.Equal(statement.Id, credit.SourceStatementId);

        var repeat = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(repeat.Generated);
        Assert.Single(await _db.CommissionCredits.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync());

        // Preview surfaces the credit balance for display.
        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.Equal(50m, preview.Value!.CommissionCreditBalance);
    }

    [Fact]
    public async Task Canonical_OpenExceptionsRecordedNotBlocking_LateRowNextStatement()
    {
        await GoLiveAsync();
        await AccrueAsync(T0.AddDays(1));
        var badOrder = Guid.NewGuid();
        _facts.ByOrder[badOrder] = Facts(badOrder, currency: "USD",
            completedAt: T0.AddDays(2), orderNumber: "DK-usd");
        var bad = await _processor.ProcessOrderAsync(_tenantId, badOrder, T0.AddDays(2));
        Assert.Equal("ExceptionOpened", bad.Outcome);

        SetNow(T0.AddDays(30));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal(1, statement.OpenExceptionCountAtIssue);
        Assert.Equal(30m, statement.PreCreditNetAmount);
    }

    // ------------------------------------------------------------------
    // Shadow + Live preview
    // ------------------------------------------------------------------

    [Fact]
    public async Task ShadowPreview_NonClaiming_ShadowRowsNeverClaimed()
    {
        _flags.On.Add(_tenantId);
        SeedPlatformRate();
        SeedEpisode(_tenantId);
        var shadow = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Shadow", "trial"));
        Assert.True(shadow.IsSuccess, shadow.Failure?.Message);
        await AccrueAsync(T0.AddDays(1));

        var preview = await _statements.PreviewAsync(_tenantId, "Shadow");
        Assert.True(preview.IsSuccess, preview.Failure?.Message);
        Assert.Equal("Shadow", preview.Value!.PreviewKind);
        Assert.Equal(30m, preview.Value.PreCreditNetAmount);
        Assert.Equal(1, preview.Value.AccrualCount);
        Assert.Equal(1000m, preview.Value.EligibleOrderTotal);
        Assert.Single(preview.Value.BranchBands);

        // Repeatable and stamps nothing; generate-due claims no
        // shadow row and creates no statement.
        var again = await _statements.PreviewAsync(_tenantId, "Shadow");
        Assert.Equal(preview.Value.PreCreditNetAmount, again.Value!.PreCreditNetAmount);
        SetNow(T0.AddDays(40));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(generated.Generated);
        Assert.Empty(await StatementRowsAsync());
        var accrual = Assert.Single(await _db.CommissionAccruals
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.True(accrual.IsShadow);
        Assert.Null(accrual.StatementId);
    }

    [Fact]
    public async Task LivePreview_EqualsWouldBeClaim_StampsNothing()
    {
        await GoLiveAsync();
        await AccrueAsync(T0.AddDays(1));
        SetNow(T0.AddDays(2));
        await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualDebit", 5m, "fix", "k-prev"));

        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.True(preview.IsSuccess, preview.Failure?.Message);
        Assert.Equal("Canonical", preview.Value!.PreviewKind);
        Assert.Equal(T0, preview.Value.PeriodStartUtc);
        Assert.Equal(T0.AddDays(30), preview.Value.PeriodEndUtc);
        Assert.Equal(35m, preview.Value.PreCreditNetAmount);
        Assert.Null(preview.Value.PendingFinalState);
        var accrual = Assert.Single(await _db.CommissionAccruals
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Null(accrual.StatementId);

        SetNow(T0.AddDays(30));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal(preview.Value.GrossCommission, statement.GrossCommission);
        Assert.Equal(preview.Value.ManualAdjustmentNet, statement.ManualAdjustmentNet);
        Assert.Equal(preview.Value.PreCreditNetAmount, statement.PreCreditNetAmount);
    }

    // ------------------------------------------------------------------
    // Final + supplemental
    // ------------------------------------------------------------------

    [Fact]
    public async Task FinalOnDisable_FrozenBounds_LateRefundSupplementalMintsCredit()
    {
        await GoLiveAsync();
        var orderId = await AccrueAsync(T0.AddDays(1));
        SetNow(T0.AddDays(5));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close"));
        Assert.Equal("issued", disabled.Value!.FinalStatement);
        var final = Assert.Single(await StatementRowsAsync());
        Assert.Equal("Final", final.Kind);
        Assert.Equal(T0, final.PeriodStartUtc);
        Assert.Equal(T0.AddDays(5), final.PeriodEndUtc);
        Assert.Equal(30m, final.PreCreditNetAmount);
        Assert.NotNull(final.SourceEnablementId);

        // Full refund after the close: reversal owner is the
        // accrual's interval, claimed by supplemental final.
        SetNow(T0.AddDays(7));
        _refunds.AddRefund(orderId, 1000m, T0.AddDays(7));
        var driven = await _processor.ProcessRefundsAsync(_tenantId, orderId);
        Assert.Equal("ReversalRecorded", Assert.Single(driven).Outcome);

        Advance(TimeSpan.FromMinutes(1));
        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.Equal("SupplementalFinal", preview.Value!.PreviewKind);
        Assert.Equal("pending", preview.Value.PendingFinalState);
        Assert.Equal(-30m, preview.Value.PreCreditNetAmount);

        SetNow(T0.AddDays(8));
        var supplemental = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        Assert.Equal("issued", supplemental.FinalStatement);
        var row = Assert.Single(supplemental.Generated);
        Assert.Equal("SupplementalFinal", row.Kind);
        Assert.Equal(T0.AddDays(5), row.PeriodStartUtc);
        Assert.Equal(T0.AddDays(8), row.PeriodEndUtc);
        Assert.Equal(30m, row.ReversalTotal);
        Assert.Equal(-30m, row.PreCreditNetAmount);
        Assert.Equal(30m, row.CreditEarned);
        Assert.Single(await _db.CommissionCredits.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync());

        // Nothing left: repeat final is none, no second credit.
        var repeat = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        Assert.Equal("none", repeat.FinalStatement);
        Assert.Single(await _db.CommissionCredits.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task ManualWhileLiveClaimsFinal_GapManualSupplemental_ReEnableCanonical()
    {
        await GoLiveAsync();
        SetNow(T0.AddDays(1));
        await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualDebit", 10m, "fix", "k-live"));
        SetNow(T0.AddDays(5));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close"));
        Assert.Equal("issued", disabled.Value!.FinalStatement);
        var final = Assert.Single(await StatementRowsAsync());
        Assert.Equal(10m, final.PreCreditNetAmount);

        // Manual created while no Live interval is open:
        // supplemental-final ownership.
        SetNow(T0.AddDays(6));
        await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualDebit", 5m, "fix", "k-gap"));
        SetNow(T0.AddDays(7));
        var supplemental = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        var supplementalRow = Assert.Single(supplemental.Generated);
        Assert.Equal("SupplementalFinal", supplementalRow.Kind);
        Assert.Equal(5m, supplementalRow.PreCreditNetAmount);

        // Manual created while Live is open again claims the
        // next canonical slice, never a supplemental final.
        SetNow(T0.AddDays(10));
        await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "back"));
        SetNow(T0.AddDays(11));
        await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualDebit", 7m, "fix", "k-live2"));
        var earlyFinal = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        Assert.Equal("none", earlyFinal.FinalStatement);

        SetNow(T0.AddDays(30));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var canonical = Assert.Single(generated.Generated);
        Assert.Equal("Canonical", canonical.Kind);
        Assert.Equal(7m, canonical.PreCreditNetAmount);
        Assert.Equal(T0.AddDays(10), canonical.PeriodStartUtc);
    }

    [Fact]
    public async Task PendingFinal_FlagOffBlocks_ThenIssuesOnRelease()
    {
        await GoLiveAsync();
        await AccrueAsync(T0.AddDays(1));
        _flags.On.Remove(_tenantId);
        SetNow(T0.AddDays(5));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close"));
        Assert.Equal("pending_flag", disabled.Value!.FinalStatement);
        Assert.Equal("PendingFlag", disabled.Value.Enablement!.FinalStatementState);
        Assert.Empty(await StatementRowsAsync());

        var blocked = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        Assert.Equal("pending_flag", blocked.FinalStatement);
        Assert.Equal("subscription.commission_disabled", blocked.BlockedReason);
        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.Equal("pending_flag", preview.Value!.PendingFinalState);
        Assert.False(preview.Value.FlagOn);

        _flags.On.Add(_tenantId);
        var issued = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        Assert.Equal("issued", issued.FinalStatement);
        var final = Assert.Single(issued.Generated);
        Assert.Equal(T0.AddDays(5), final.PeriodEndUtc); // frozen, not generation time
    }

    [Fact]
    public async Task PendingFinal_ExceptionsBlock_ForcePersistsWithNoRows()
    {
        await GoLiveAsync();
        var badOrder = Guid.NewGuid();
        _facts.ByOrder[badOrder] = Facts(badOrder, total: null,
            completedAt: T0.AddDays(1));
        var opened = await _processor.ProcessOrderAsync(
            _tenantId, badOrder, T0.AddDays(1));
        Assert.Equal("ExceptionOpened", opened.Outcome);

        SetNow(T0.AddDays(5));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close anyway", ForceFinal: true));
        // No claimable rows: zero-row final, no statement — but
        // the force decision persists on the closed interval.
        Assert.Equal("none", disabled.Value!.FinalStatement);
        var interval = Assert.Single(await _db.CommissionEnablements
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.True(interval.FinalForceRequested);
        Assert.Empty(await StatementRowsAsync());
        // P1-1: decided, not pending — preview shows no pending final.
        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.Null(preview.Value!.PendingFinalState);

        // Facts arrive; recovery creates the late accrual and the
        // supplemental final claims it (exception now resolved).
        _facts.ByOrder[badOrder] = Facts(badOrder, total: 1000m,
            completedAt: T0.AddDays(1));
        var exception = Assert.Single(await _db.CommissionExceptions
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        SetNow(T0.AddDays(6));
        var recovered = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("rec-1", "priced", 3m));
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);

        SetNow(T0.AddDays(7));
        var supplemental = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        var row = Assert.Single(supplemental.Generated);
        Assert.Equal("SupplementalFinal", row.Kind);
        Assert.Equal(30m, row.PreCreditNetAmount);
    }

    [Fact]
    public async Task ForcedZeroRowFinal_DecidedNotPending_RecoverySupplemental()
    {
        // BILL-07 P1-1: a forced final with zero claimable rows and
        // an open exception is DECIDED — attention 0, preview carries
        // no pending-final, generate-due prompts for nothing — while
        // a later recovery still lands on a supplemental final. Both
        // force sources: recorded at close, and supplied to
        // GenerateFinal (persisted on the zero-row outcome).
        await GoLiveAsync();
        var badOrder = Guid.NewGuid();
        _facts.ByOrder[badOrder] = Facts(badOrder, total: null,
            completedAt: T0.AddDays(1));
        var opened = await _processor.ProcessOrderAsync(
            _tenantId, badOrder, T0.AddDays(1));
        Assert.Equal("ExceptionOpened", opened.Outcome);

        SetNow(T0.AddDays(5));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close"));
        Assert.Equal("pending_exceptions", disabled.Value!.FinalStatement);

        // Attention is subscriptions-only; its commission counts
        // are true values for that guard (BILL-11 P2-1).
        var attentionService = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(
                allowed: new[]
                {
                    SubscriptionPermissionNames.PlatformManage,
                    SubscriptionPermissionNames.PlatformCommissionManage,
                }));
        var before = await attentionService.GetPlatformAttentionAsync();
        Assert.Equal(1, before.Value!.PendingCommissionFinalStatements);

        // GenerateFinal-supplied force, zero rows: decided + persisted.
        var forced = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: true, reason: "close the books");
        Assert.Equal("none", forced.FinalStatement);
        Assert.Empty(forced.Generated);
        var interval = Assert.Single(await _db.CommissionEnablements
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.True(interval.FinalForceRequested);
        Assert.Empty(await StatementRowsAsync());

        var after = await attentionService.GetPlatformAttentionAsync();
        Assert.Equal(0, after.Value!.PendingCommissionFinalStatements);
        Assert.Equal(1, after.Value.OpenCommissionExceptions);
        var preview = await _statements.PreviewAsync(_tenantId, "Live");
        Assert.Null(preview.Value!.PendingFinalState);
        var due = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(due.Generated);
        Assert.Equal("none", due.FinalStatement);
        Assert.Null(due.BlockedReason);

        // Recovery after the forced zero final: supplemental claims it.
        _facts.ByOrder[badOrder] = Facts(badOrder, total: 1000m,
            completedAt: T0.AddDays(1));
        var exception = Assert.Single(await _db.CommissionExceptions
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        SetNow(T0.AddDays(6));
        var recovered = await _billing.RecoverExceptionAsync(exception.Id,
            new RecoverCommissionExceptionRequest("rec-p11", "priced", 3m));
        Assert.True(recovered.IsSuccess, recovered.Failure?.Message);
        var pendingAgain = await attentionService.GetPlatformAttentionAsync();
        Assert.Equal(1, pendingAgain.Value!.PendingCommissionFinalStatements);

        SetNow(T0.AddDays(7));
        var supplemental = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        var row = Assert.Single(supplemental.Generated);
        Assert.Equal("SupplementalFinal", row.Kind);
        Assert.Equal(30m, row.PreCreditNetAmount);
        var settled = await attentionService.GetPlatformAttentionAsync();
        Assert.Equal(0, settled.Value!.PendingCommissionFinalStatements);
    }

    [Fact]
    public async Task PendingFinal_UnforcedExceptionsBlockUntilWaived()
    {
        await GoLiveAsync();
        await AccrueAsync(T0.AddDays(1));
        var badOrder = Guid.NewGuid();
        _facts.ByOrder[badOrder] = Facts(badOrder, currency: "USD",
            completedAt: T0.AddDays(2), orderNumber: "DK-usd");
        await _processor.ProcessOrderAsync(_tenantId, badOrder, T0.AddDays(2));

        SetNow(T0.AddDays(5));
        var disabled = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("close"));
        Assert.Equal("pending_exceptions", disabled.Value!.FinalStatement);
        Assert.Empty(await StatementRowsAsync());

        var blocked = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        Assert.Equal("pending_exceptions", blocked.FinalStatement);

        var exception = Assert.Single(await _db.CommissionExceptions
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        var waived = await _billing.WaiveExceptionAsync(exception.Id,
            new WaiveCommissionExceptionRequest("non-PKR, waived"));
        Assert.True(waived.IsSuccess, waived.Failure?.Message);

        var issued = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        Assert.Equal("issued", issued.FinalStatement);
        Assert.Equal(30m, Assert.Single(issued.Generated).PreCreditNetAmount);
    }

    // ------------------------------------------------------------------
    // Drain + starvation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Drain_CompletenessBeyondOnePage_OtherTenantDeferredIgnored()
    {
        await GoLiveAsync();
        // Other tenant live but flag killed: its deferred rows
        // must not block this tenant's drain/claim.
        await GoLiveAsync(_otherTenantId);
        _flags.On.Remove(_otherTenantId);
        for (var i = 0; i < 250; i++)
        {
            var orderId = Guid.NewGuid();
            _facts.ByOrder[orderId] = Facts(orderId,
                completedAt: T0.AddMinutes(i + 1), orderNumber: $"DK-{i}");
        }
        var otherOrder = Guid.NewGuid();
        _facts.ByOrder[otherOrder] = Facts(otherOrder, _otherTenantId,
            completedAt: T0.AddMinutes(1), branchId: _otherBranchId);

        SetNow(T0.AddDays(30));
        var generated = await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal(250, statement.AccrualCount);
        Assert.Equal(250 * 30m, statement.PreCreditNetAmount);
        Assert.Empty(await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.TenantId == _otherTenantId).ToListAsync());
    }

    [Fact]
    public async Task Sweep_DeferredHeadDoesNotStarveLaterAccruals()
    {
        await GoLiveAsync();          // tenant A, will defer
        await GoLiveAsync(_otherTenantId); // tenant B accrues
        _flags.On.Remove(_tenantId);
        var head = Guid.NewGuid();
        _facts.ByOrder[head] = Facts(head, completedAt: T0.AddMinutes(1));
        // More than one progress pass (10 pages × 200) behind the
        // deferred head.
        for (var i = 0; i < 2100; i++)
        {
            var orderId = Guid.NewGuid();
            _facts.ByOrder[orderId] = Facts(orderId, _otherTenantId,
                completedAt: T0.AddMinutes(2 + i), branchId: _otherBranchId,
                orderNumber: $"DK-{i}");
        }
        SetNow(T0.AddDays(3));

        var first = await _processor.SweepAsync();
        Assert.True(first.DeferredFlagOff >= 1);
        var second = await _processor.SweepAsync();
        Assert.True(second.DeferredFlagOff >= 1);
        var accruedB = await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().CountAsync(x => x.TenantId == _otherTenantId);
        Assert.Equal(2100, accruedB);
        Assert.Empty(await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.TenantId == _tenantId).ToListAsync());

        _flags.On.Add(_tenantId);
        var catchUp = await _processor.SweepAsync();
        Assert.True(catchUp.Accrued >= 1);
        Assert.Single(await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.TenantId == _tenantId).ToListAsync());
    }

    [Fact]
    public async Task Sweep_WaitingRefundHeadDoesNotStarveLaterRefunds()
    {
        await GoLiveAsync();
        // Waiting head: open exception, refund waits.
        var waitingOrder = Guid.NewGuid();
        _facts.ByOrder[waitingOrder] = Facts(waitingOrder, total: null,
            completedAt: T0.AddMinutes(1));
        await _processor.ProcessOrderAsync(_tenantId, waitingOrder, T0.AddMinutes(1));
        _refunds.AddRefund(waitingOrder, 1000m, T0.AddMinutes(2));

        for (var i = 0; i < 450; i++)
        {
            var orderId = await AccrueAsync(T0.AddMinutes(3 + i),
                orderNumber: $"DK-{i}");
            _refunds.AddRefund(orderId, 1000m, T0.AddMinutes(3 + i));
        }
        SetNow(T0.AddDays(2));
        var first = await _processor.SweepAsync();
        Assert.Equal(450, first.RefundsRecorded);
        Assert.Equal(1, first.RefundsWaiting);

        // New refunds behind the waiting head are reached by the
        // scan-ahead position on the next pass.
        for (var i = 0; i < 10; i++)
        {
            var orderId = await AccrueAsync(T0.AddDays(2).AddMinutes(i),
                orderNumber: $"DK-new-{i}");
            _refunds.AddRefund(orderId, 1000m, T0.AddDays(2).AddMinutes(i));
        }
        var second = await _processor.SweepAsync();
        Assert.Equal(10, second.RefundsRecorded);
        Assert.Equal(1, second.RefundsWaiting);
        Assert.Equal(460, await _db.CommissionAdjustments.IgnoreQueryFilters()
            .AsNoTracking().CountAsync(
                x => x.Kind == CommissionAdjustmentKinds.RefundReversal));
    }

    // ------------------------------------------------------------------
    // BILL-05 P1 residuals: heal deferral, waive drive, marker
    // ------------------------------------------------------------------

    private async Task<(Guid OrderId, Guid ExceptionId)> SeedAnomalyAsync(
        DateTime completedAt)
    {
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, completedAt: completedAt);
        _db.CommissionAccruals.Add(new CommissionAccrual
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, StoreId = Guid.NewGuid(),
            BranchId = _branchId, OrderId = orderId, OrderNumber = "DK-1",
            Channel = "Staff", OrderType = "Takeaway", OrderTotal = 1000m,
            Currency = "PKR", RatePercent = 3m, RateSource = "RecoveryOverride",
            CommissionAmount = 30m, CompletedAtUtc = completedAt,
            AccruedAtUtc = Now, IsShadow = false,
        });
        var exceptionId = Guid.NewGuid();
        _db.CommissionExceptions.Add(new CommissionException
        {
            Id = exceptionId, TenantId = _tenantId, BranchId = _branchId,
            OrderId = orderId, OrderNumber = "DK-1", Channel = "Staff",
            OrderType = "Takeaway", OrderTotal = 1000m, Currency = "PKR",
            CompletedAtUtc = completedAt, IsShadow = false,
            Reason = "NoRateConfigured", Status = "Open",
            FirstSeenAtUtc = Now, LastSeenAtUtc = Now, AttemptCount = 1,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return (orderId, exceptionId);
    }

    [Fact]
    public async Task HealClose_FlagOffDefers_RecoverRefused409_ThenHealsAndDrives()
    {
        await GoLiveAsync();
        var (orderId, exceptionId) = await SeedAnomalyAsync(T0.AddDays(1));
        _refunds.AddRefund(orderId, 1000m, T0.AddDays(2));
        _flags.On.Remove(_tenantId);

        var deferred = await _processor.ProcessOrderAsync(
            _tenantId, orderId, T0.AddDays(1));
        Assert.Equal("FlagOffDeferred", deferred.Outcome);
        var exception = await _db.CommissionExceptions.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == exceptionId);
        Assert.Equal("Open", exception.Status);

        var refused = await _billing.RecoverExceptionAsync(exceptionId,
            new RecoverCommissionExceptionRequest("rec-heal", "heal", null));
        Assert.False(refused.IsSuccess);
        Assert.Equal(409, refused.Failure!.HttpStatus);
        Assert.Equal("subscription.commission_disabled", refused.Failure.Code);
        exception = await _db.CommissionExceptions.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == exceptionId);
        Assert.Equal("Open", exception.Status);
        Assert.Empty(await _db.CommissionAdjustments.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync());

        _flags.On.Add(_tenantId);
        var healed = await _billing.RecoverExceptionAsync(exceptionId,
            new RecoverCommissionExceptionRequest("rec-heal", "heal", null));
        Assert.True(healed.IsSuccess, healed.Failure?.Message);
        exception = await _db.CommissionExceptions.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == exceptionId);
        Assert.Equal("Resolved", exception.Status);
        Assert.Equal("ResolvedByAccrual", exception.ResolutionKind);
        var reversal = Assert.Single(await _db.CommissionAdjustments
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(30m, reversal.Amount);
    }

    [Fact]
    public async Task WaiveHeal_PostCommitDrivePostsReversal()
    {
        await GoLiveAsync();
        var (orderId, exceptionId) = await SeedAnomalyAsync(T0.AddDays(1));
        _refunds.AddRefund(orderId, 1000m, T0.AddDays(2));

        var waived = await _billing.WaiveExceptionAsync(exceptionId,
            new WaiveCommissionExceptionRequest("waive it"));
        Assert.True(waived.IsSuccess, waived.Failure?.Message);
        Assert.Equal("ResolvedByAccrual", waived.Value!.ResolutionKind);
        var reversal = Assert.Single(await _db.CommissionAdjustments
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(30m, reversal.Amount);
        Assert.Empty(await _db.CommissionRefundDrives.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RefundDriveMarker_TransientThrowSurvives_SweepMarkerLegPostsOnce()
    {
        await GoLiveAsync();
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = Facts(orderId, completedAt: T0.AddDays(1));
        _refunds.AddRefund(orderId, 1000m, T0.AddDays(2));

        var flaky = new FlakyRefundPort(_refunds) { FailGetForOrder = 1 };
        var processor = new CommissionAccrualProcessor(
            _db, _time, _flags, _facts, refundFacts: flaky);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => processor.ProcessOrderAsync(_tenantId, orderId, T0.AddDays(1)));
        // Accrual + marker committed; reversal still owed.
        Assert.Single(await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync());
        Assert.Single(await _db.CommissionRefundDrives.AsNoTracking().ToListAsync());
        Assert.Empty(await _db.CommissionAdjustments.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync());

        // Refund stream list now fails too: only the marker
        // rotation can reach the reversal.
        flaky.FailList = true;
        SetNow(T0.AddDays(3));
        var sweep = await processor.SweepAsync();
        Assert.Equal(1, sweep.RefundsRecorded);
        var reversal = Assert.Single(await _db.CommissionAdjustments
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(30m, reversal.Amount);
        Assert.Empty(await _db.CommissionRefundDrives.AsNoTracking().ToListAsync());

        var again = await processor.SweepAsync();
        Assert.Equal(0, again.RefundsRecorded);
        Assert.Single(await _db.CommissionAdjustments.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync());
    }

    // ------------------------------------------------------------------
    // Reads + guards
    // ------------------------------------------------------------------

    [Fact]
    public async Task StatementReads_EitherKey_Forbidden_Unknown404_InvalidMode()
    {
        await GoLiveAsync();
        await AccrueAsync(T0.AddDays(1));
        SetNow(T0.AddDays(30));
        await _statements.GenerateDueAsync(_tenantId, _actor);
        var statement = Assert.Single(await StatementRowsAsync());

        foreach (var key in new[]
                 {
                     SubscriptionPermissionNames.PlatformManage,
                     SubscriptionPermissionNames.PlatformCommissionManage,
                 })
        {
            var reader = Statements(key);
            var list = await reader.ListStatementsAsync(null, 1, 20);
            Assert.True(list.IsSuccess, list.Failure?.Message);
            Assert.Single(list.Value!.Items);
            var detail = await reader.GetStatementAsync(statement.Id);
            Assert.True(detail.IsSuccess, detail.Failure?.Message);
            Assert.Single(detail.Value!.BranchBands);
            Assert.Equal(30m, detail.Value.BranchBands[0].CommissionAmount);
        }

        var forbidden = Statements();
        var denied = await forbidden.ListStatementsAsync(null, 1, 20);
        Assert.Equal(403, denied.Failure!.HttpStatus);
        var deniedPreview = await forbidden.PreviewAsync(_tenantId, "Live");
        Assert.Equal(403, deniedPreview.Failure!.HttpStatus);

        var unknownStatement = await _statements.GetStatementAsync(Guid.NewGuid());
        Assert.Equal(404, unknownStatement.Failure!.HttpStatus);
        var unknownTenant = await _statements.ListStatementsAsync(
            Guid.NewGuid(), 1, 20);
        Assert.Equal(404, unknownTenant.Failure!.HttpStatus);
        var invalidMode = await _statements.PreviewAsync(_tenantId, "live");
        Assert.Equal(400, invalidMode.Failure!.HttpStatus);

        // No scope directory: unverifiable scope fails closed 503.
        var noDirectory = new CommissionStatementService(_db,
            new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
                { SubscriptionPermissionNames.PlatformManage }),
            scopeDirectory: null, _flags, _facts, _refunds);
        var unverifiable = await noDirectory.PreviewAsync(_tenantId, "Live");
        Assert.Equal(503, unverifiable.Failure!.HttpStatus);
    }

    [Fact]
    public async Task AppendOnlyGuards_StatementCreditApplication()
    {
        await GoLiveAsync();
        SetNow(T0.AddDays(1));
        await _adjustments.CreateManualAdjustmentAsync(_tenantId,
            new CreateCommissionAdjustmentRequest("ManualCredit", 50m, "fix", "k-guard"));
        SetNow(T0.AddDays(30));
        await _statements.GenerateDueAsync(_tenantId, _actor);

        var statement = await _db.CommissionStatements.IgnoreQueryFilters().SingleAsync();
        statement.GrossCommission = 999m;
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
        statement = await _db.CommissionStatements.IgnoreQueryFilters().SingleAsync();
        _db.CommissionStatements.Remove(statement);
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();

        var credit = await _db.CommissionCredits.IgnoreQueryFilters().SingleAsync();
        credit.Amount = 1m;
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
        credit = await _db.CommissionCredits.IgnoreQueryFilters().SingleAsync();
        _db.CommissionCredits.Remove(credit);
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();

        // Valid conversion-shape application (schema only;
        // the conversion act is BILL-07), then append-only.
        var correction = new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            Kind = MoneyCorrectionKind.CommissionCreditRefunded,
            Amount = 10m, Currency = "PKR", Reason = "conversion",
            Before = "{}", After = "{}", CreatedAtUtc = Now,
            IdempotencyKey = "conv-1", IdempotencyFingerprint = "fp",
        };
        _db.MoneyCorrections.Add(correction);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var application = new CommissionCreditApplication
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, CreditId = credit.Id,
            MoneyCorrectionId = correction.Id, Amount = 10m, CreatedAtUtc = Now,
        };
        _db.CommissionCreditApplications.Add(application);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var tracked = await _db.CommissionCreditApplications
            .IgnoreQueryFilters().SingleAsync();
        tracked.Amount = 1m;
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
        tracked = await _db.CommissionCreditApplications
            .IgnoreQueryFilters().SingleAsync();
        _db.CommissionCreditApplications.Remove(tracked);
        Assert.Throws<InvalidOperationException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();

        // XOR shape: statement set without invoice is refused by
        // the DB check even bypassing services.
        _db.CommissionCreditApplications.Add(new CommissionCreditApplication
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, CreditId = credit.Id,
            StatementId = statement.Id, Amount = 5m, CreatedAtUtc = Now,
        });
        Assert.Throws<DbUpdateException>(() => _db.SaveChanges());
        _db.ChangeTracker.Clear();
    }

    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    private sealed class FakeFlags : IFeatureFlagEvaluator
    {
        public HashSet<Guid> On { get; } = new();
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default)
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

        public Task<CommissionOrderFacts?> GetAsync(Guid orderId,
            CancellationToken ct = default)
            => Task.FromResult(ByOrder.GetValueOrDefault(orderId));

        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId,
            int take, CancellationToken ct = default)
            => Task.FromResult(Page(null, fromUtc, null,
                afterCompletedAtUtc, afterOrderId, take));

        public Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
            => Task.FromResult(Page(tenantId, fromUtc, toUtcExclusive,
                afterCompletedAtUtc, afterOrderId, take));

        private CommissionOrderFactsPage Page(Guid? tenantId, DateTime fromUtc,
            DateTime? toUtcExclusive, DateTime? afterCompletedAtUtc,
            Guid? afterOrderId, int take)
        {
            var history = ByOrder.Values
                .Where(x => (tenantId == null || x.TenantId == tenantId)
                    && x.CompletedAtUtc is { } c && c >= fromUtc
                    && (toUtcExclusive == null || c < toUtcExclusive))
                .Select(x => (x.OrderId, CompletedAtUtc: x.CompletedAtUtc!.Value, Facts: x))
                .Where(x => afterCompletedAtUtc is null || afterOrderId is null
                    || x.CompletedAtUtc > afterCompletedAtUtc.Value
                    || (x.CompletedAtUtc == afterCompletedAtUtc.Value
                        && string.CompareOrdinal(x.OrderId.ToString("N"),
                            afterOrderId.Value.ToString("N")) > 0))
                .OrderBy(x => x.CompletedAtUtc)
                .ThenBy(x => x.OrderId.ToString("N"), StringComparer.Ordinal)
                .Take(take).ToList();
            return new CommissionOrderFactsPage(
                history.Select(x => x.Facts).ToList(),
                history.Count == 0 ? null : history[^1].CompletedAtUtc,
                history.Count == 0 ? null : history[^1].OrderId,
                history.Count);
        }
    }

    private sealed class FakeRefundPort(FakeFactsPort facts)
        : ICommissionRefundFactsPort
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
            => Task.FromResult(Page(null, fromUtc,
                afterRefundedAtUtc, afterOrderPaymentId, take));

        public Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc,
            DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
            => Task.FromResult(Page(tenantId, fromUtc,
                afterRefundedAtUtc, afterOrderPaymentId, take));

        private CommissionRefundFactsPage Page(Guid? tenantId, DateTime fromUtc,
            DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId, int take)
        {
            var page = _rows
                .Where(x => x.AtUtc >= fromUtc
                    && (tenantId == null
                        || (facts.ByOrder.TryGetValue(x.OrderId, out var order)
                            && order.TenantId == tenantId)))
                .Where(x => afterRefundedAtUtc is null || afterOrderPaymentId is null
                    || x.AtUtc > afterRefundedAtUtc.Value
                    || (x.AtUtc == afterRefundedAtUtc.Value
                        && string.CompareOrdinal(x.PaymentId.ToString("N"),
                            afterOrderPaymentId.Value.ToString("N")) > 0))
                .OrderBy(x => x.AtUtc)
                .ThenBy(x => x.PaymentId.ToString("N"), StringComparer.Ordinal)
                .Take(take).ToList();
            return new CommissionRefundFactsPage(
                page.Select(Map).ToList(),
                page.Count == 0 ? null : page[^1].AtUtc,
                page.Count == 0 ? null : page[^1].PaymentId,
                page.Count);
        }
    }

    /// <summary>Transient-failure refund port: GetForOrder throws
    /// a counted number of times, list legs can be made to fail
    /// outright so only the marker rotation can drive.</summary>
    private sealed class FlakyRefundPort(ICommissionRefundFactsPort inner)
        : ICommissionRefundFactsPort
    {
        public int FailGetForOrder;
        public bool FailList;

        public Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
        {
            if (FailGetForOrder > 0)
            {
                FailGetForOrder--;
                throw new InvalidOperationException("transient refund read failure");
            }
            return inner.GetForOrderAsync(orderId, ct);
        }

        public Task<CommissionRefundFactsPage> ListRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
            => FailList
                ? throw new InvalidOperationException("refund list unavailable")
                : inner.ListRefundsAsync(fromUtc, afterRefundedAtUtc,
                    afterOrderPaymentId, take, ct);

        public Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc,
            DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
            => FailList
                ? throw new InvalidOperationException("refund list unavailable")
                : inner.ListRefundsForTenantAsync(tenantId, fromUtc,
                    afterRefundedAtUtc, afterOrderPaymentId, take, ct);
    }

    private sealed class FakeScopeDirectory : ICommissionScopeDirectory
    {
        public HashSet<Guid> Tenants { get; } = new();
        public Dictionary<Guid, Guid> Branches { get; } = new();

        public Task<bool> TenantExistsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(Tenants.Contains(tenantId));

        public Task<bool> BranchBelongsToTenantAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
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
