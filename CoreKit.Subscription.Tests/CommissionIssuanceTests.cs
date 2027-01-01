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
/// BILL-07 commission invoice issuance + stranded-credit
/// conversion (D-174, BILL-02 §7.2/§8.1/§8.5, endpoints #15/#23,
/// gates T63-T76): generate-due permission/flag/scope refusals and
/// the natural-dedupe loser shape (existing statements, never a
/// second invoice), D6 due date (7-day floor, grace+extension,
/// late generation never born overdue, frozen), credit FIFO
/// commission-then-overpayment with born-Paid zero-due, the
/// pre-BILL-07 PendingIssuance backlog draining exactly once
/// (and never while the flag is off), subscription invoices never
/// consuming commission credit, and conversion both-keys /
/// Live guard / partial FIFO / idempotency with the overpayment
/// balance untouched. SQLite harness leg; concurrency, money-lock
/// and app-role proofs are PostgreSQL
/// (CommissionIssuancePgTests).
/// </summary>
public sealed class CommissionIssuanceTests : IDisposable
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
    private readonly EmptyRefundPort _refunds = new();
    private readonly CommissionBillingService _billing;
    private readonly CommissionAccrualProcessor _processor;

    public CommissionIssuanceTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options,
            _tenant, _time);
        _db.Database.EnsureCreated();
        _tenant.Id = _tenantId;
        _directory.Tenants.Add(_tenantId);
        _directory.Tenants.Add(_otherTenantId);
        _directory.Branches[_branchId] = _tenantId;
        _directory.Branches[_otherBranchId] = _otherTenantId;
        _billing = new CommissionBillingService(_db,
            new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformCommissionManage,
                SubscriptionPermissionNames.PlatformManage,
            }), _directory, _flags, _facts, refundFacts: _refunds);
        _processor = new CommissionAccrualProcessor(_db, _time, _flags, _facts,
            refundFacts: _refunds);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private DateTime Now => _time.Now.UtcDateTime;
    private DateTime T0 => new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
    private void SetNow(DateTime at)
        => _time.Now = new DateTimeOffset(at, TimeSpan.Zero);

    private CommissionStatementService Statements(params string[] permissions)
        => new(_db, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: permissions),
            _directory, _flags, _facts, _refunds);

    private CommissionStatementService CommissionKey() => Statements(
        SubscriptionPermissionNames.PlatformCommissionManage);

    private CommissionStatementService BothKeys() => Statements(
        SubscriptionPermissionNames.PlatformManage,
        SubscriptionPermissionNames.PlatformCommissionManage);

    private Guid SeedEpisode(Guid tenantId, int graceDays = 7,
        int graceExtension = 0, DateTime? startsAt = null,
        SubscriptionStatus status = SubscriptionStatus.Active)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Premium", Status = PlanStatus.Published,
            CreatedAtUtc = T0.AddDays(-400),
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "v1",
            MonthlyPrice = 5000, AnnualPrice = 50000, Currency = "PKR",
            GracePeriodDays = graceDays, Status = PlanStatus.Published,
            CreatedAtUtc = T0.AddDays(-400), PublishedAtUtc = T0.AddDays(-400),
            EffectiveAtUtc = T0.AddDays(-400),
        };
        var episode = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = status,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = 5000,
            Currency = "PKR", PlanNameSnapshot = "Premium",
            PlanVersionNumber = 1, GracePeriodDays = graceDays,
            GraceExtensionDays = graceExtension,
            StartsAtUtc = startsAt ?? T0.AddDays(-30),
            CurrentPeriodStartsAtUtc = startsAt ?? T0.AddDays(-30),
            CurrentPeriodEndsAtUtc = (startsAt ?? T0.AddDays(-30)).AddDays(30),
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return episode.Id;
    }

    private void SeedPlatformRate()
    {
        if (_db.CommissionRates.IgnoreQueryFilters().AsNoTracking()
                .Any(x => x.Scope == CommissionRateScope.Platform)) return;
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Platform,
            RatePercent = 3m, EffectiveFromUtc = T0.AddDays(-400),
            Reason = "test rate", CreatedBy = _actor,
            CreatedAtUtc = T0.AddDays(-400),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private async Task<Guid> GoLiveAsync(Guid? tenantId = null,
        int graceDays = 7, int graceExtension = 0)
    {
        var tenant = tenantId ?? _tenantId;
        _flags.On.Add(tenant);
        SeedPlatformRate();
        var episodeId = SeedEpisode(tenant, graceDays, graceExtension);
        var result = await _billing.EnableAsync(tenant,
            new EnableCommissionRequest("Live", "go live"));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return episodeId;
    }

    private async Task AccrueAsync(DateTime completedAt, decimal total = 1000m,
        Guid? tenantId = null)
    {
        var tenant = tenantId ?? _tenantId;
        var orderId = Guid.NewGuid();
        _facts.ByOrder[orderId] = new CommissionOrderFacts(orderId, tenant,
            Guid.NewGuid(),
            tenant == _otherTenantId ? _otherBranchId : _branchId,
            "DK-" + orderId.ToString("N")[..6], "Staff", "Takeaway",
            total, "PKR", completedAt);
        var result = await _processor.ProcessOrderAsync(tenant, orderId,
            completedAt);
        Assert.Equal("Accrued", result.Outcome);
    }

    /// <summary>Seeds a negative statement + its minted commission
    /// credit (the only earn shape), aged by <paramref name="ageDays"/>
    /// for FIFO ordering.</summary>
    private Guid SeedCommissionCredit(Guid tenantId, Guid episodeId,
        decimal amount, int ageDays)
    {
        var periodStart = T0.AddDays(-90 - ageDays * 2);
        var statement = new CommissionStatement
        {
            Id = Guid.NewGuid(), TenantId = tenantId,
            SubscriptionId = episodeId, Kind = "Canonical",
            OperationKey = $"commission:{episodeId:N}:{periodStart.Ticks}",
            PeriodStartUtc = periodStart, PeriodEndUtc = periodStart.AddDays(30),
            Currency = "PKR", GrossCommission = 0, ReversalTotal = amount,
            PreCreditNetAmount = -amount, CreditEarned = amount,
            Status = "Issued", IssuanceState = "NotRequired",
            IssuedAtUtc = T0.AddDays(-ageDays),
        };
        var credit = new CommissionCredit
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Currency = "PKR",
            Amount = amount, SourceKind = "NegativeStatement",
            SourceStatementId = statement.Id,
            CreatedAtUtc = T0.AddDays(-ageDays),
        };
        _db.CommissionStatements.Add(statement);
        _db.CommissionCredits.Add(credit);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return credit.Id;
    }

    /// <summary>Seeds unspent overpayment credit: an approved
    /// payment on a settled subscription invoice + the earn row.</summary>
    private Guid SeedOverpaymentCredit(Guid tenantId, Guid episodeId,
        decimal amount)
    {
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = tenantId,
            SubscriptionId = episodeId,
            Number = $"DK-{T0:yyyyMMdd}-{Guid.NewGuid():N}",
            OperationKey = $"seed:{Guid.NewGuid():N}", Purpose = "Renewal",
            PeriodStartUtc = T0.AddDays(-60), PeriodEndUtc = T0.AddDays(-30),
            Subtotal = 5000, Total = 5000, Paid = 5000, Currency = "PKR",
            Status = InvoiceStatus.Paid, IssuedAtUtc = T0.AddDays(-60),
            DueAtUtc = T0.AddDays(-53),
        };
        var payment = new ManualPayment
        {
            Id = Guid.NewGuid(), TenantId = tenantId, InvoiceId = invoice.Id,
            IdempotencyKey = $"seed-{Guid.NewGuid():N}",
            Amount = 5000 + amount, Currency = "PKR", Method = "Cash",
            Reference = $"REF-{Guid.NewGuid():N}"[..20], PaidAtUtc = T0.AddDays(-59),
            Status = ManualPaymentStatus.Approved,
            Source = PaymentSource.PlatformRecorded,
            SubmittedAtUtc = T0.AddDays(-59), SubmittedBy = _actor,
            VerifiedAtUtc = T0.AddDays(-59), VerifiedBy = _actor,
        };
        _db.Invoices.Add(invoice);
        _db.Payments.Add(payment);
        _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = tenantId,
            SubscriptionId = episodeId, InvoiceId = invoice.Id,
            PaymentId = payment.Id, Kind = MoneyCorrectionKind.OverpaymentCredit,
            Amount = amount, Currency = "PKR", Days = 0,
            Reason = "Overpayment held as credit.",
            Before = "seed", After = "seed", ActorId = _actor,
            CreatedAtUtc = T0.AddDays(-59),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return payment.Id;
    }

    private async Task<List<SubscriptionInvoice>> CommissionInvoicesAsync(
        Guid? tenantId = null)
        => await _db.Invoices.IgnoreQueryFilters().Include(x => x.Lines)
            .AsNoTracking()
            .Where(x => x.Purpose == "Commission"
                && (tenantId == null || x.TenantId == tenantId))
            .OrderBy(x => x.IssuedAtUtc).ToListAsync();

    // ------------------------------------------------------------------
    // #15 shape, guards, natural dedupe
    // ------------------------------------------------------------------

    [Fact]
    public async Task GenerateDue_Guards_FlagOff409_RepeatReturnsExisting()
    {
        // No commission key -> 403 before anything.
        var denied = await Statements(
                SubscriptionPermissionNames.PlatformManage)
            .GenerateDueAsync(_tenantId, new CommissionGenerateDueRequest());
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);

        // Unknown tenant -> 404.
        var unknown = await CommissionKey().GenerateDueAsync(Guid.NewGuid(),
            new CommissionGenerateDueRequest());
        Assert.Equal(404, unknown.Failure!.HttpStatus);

        // Force shape validation.
        var forceNoFinal = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest(Force: true, Reason: "x"));
        Assert.Equal("subscription.validation", forceNoFinal.Failure!.Code);
        var forceNoReason = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest(Final: true, Force: true));
        Assert.Equal("subscription.validation", forceNoReason.Failure!.Code);

        // Flag off -> 409 commission_disabled, nothing generated
        // (the dark feature never reads as "nothing due").
        SeedEpisode(_tenantId);
        var flagOff = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest(IdempotencyKey: "k1"));
        Assert.False(flagOff.IsSuccess);
        Assert.Equal(409, flagOff.Failure!.HttpStatus);
        Assert.Equal("subscription.commission_disabled", flagOff.Failure.Code);
        Assert.Empty(await CommissionInvoicesAsync());

        // Live + due slice -> generated + issued invoice.
        _flags.On.Add(_tenantId);
        SeedPlatformRate();
        var enable = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.True(enable.IsSuccess, enable.Failure?.Message);
        await AccrueAsync(T0.AddDays(1));
        SetNow(T0.AddDays(30));
        var generated = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest(IdempotencyKey: "k2"));
        Assert.True(generated.IsSuccess, generated.Failure?.Message);
        Assert.True(generated.Value!.Changed);
        var statement = Assert.Single(generated.Value.Generated);
        Assert.Equal("Issued", statement.IssuanceState);
        Assert.NotNull(statement.InvoiceId);
        Assert.Empty(generated.Value.Existing);

        // Repeat (same or new key): natural dedupe — existing
        // statement returned, Changed=false, still one invoice.
        var repeat = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest(IdempotencyKey: "k2"));
        Assert.True(repeat.IsSuccess, repeat.Failure?.Message);
        Assert.False(repeat.Value!.Changed);
        Assert.Empty(repeat.Value.Generated);
        Assert.Equal(statement.Id,
            Assert.Single(repeat.Value.Existing).Id);
        Assert.Single(await CommissionInvoicesAsync());
        Assert.Single(await _db.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync());
    }

    // ------------------------------------------------------------------
    // D6 due date
    // ------------------------------------------------------------------

    [Fact]
    public async Task DueDate_SevenDayFloor_GracePlusExtension_LateNotBornOverdue()
    {
        // Grace 3 + extension 0 -> floor 7 from period end.
        await GoLiveAsync(graceDays: 3);
        await AccrueAsync(T0.AddDays(1));
        SetNow(T0.AddDays(30));
        var first = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest());
        var firstStatement = Assert.Single(first.Value!.Generated);
        Assert.Equal(T0.AddDays(37), firstStatement.DueAtUtc);

        // Grace 10 + extension 5 -> 15 days; generated 20 days
        // after period end, due runs from issuance (never born
        // overdue): max(periodEnd, issuedAt) + 15.
        SetNow(T0);
        await GoLiveAsync(_otherTenantId, graceDays: 10, graceExtension: 5);
        await AccrueAsync(T0.AddDays(1), tenantId: _otherTenantId);
        SetNow(T0.AddDays(50));
        var late = await CommissionKey().GenerateDueAsync(_otherTenantId,
            new CommissionGenerateDueRequest());
        var lateStatement = Assert.Single(late.Value!.Generated);
        Assert.Equal(T0.AddDays(30), lateStatement.PeriodEndUtc);
        Assert.Equal(T0.AddDays(65), lateStatement.DueAtUtc);
        var invoice = Assert.Single(await CommissionInvoicesAsync(_otherTenantId));
        Assert.Equal(InvoiceStatus.Issued, invoice.Status);
        Assert.Equal(lateStatement.DueAtUtc, invoice.DueAtUtc);

        // Frozen: a later grace change moves neither row.
        var episode = await _db.Subscriptions.IgnoreQueryFilters()
            .FirstAsync(x => x.TenantId == _otherTenantId);
        episode.GraceExtensionDays = 30;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var reread = await _db.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == lateStatement.Id);
        Assert.Equal(T0.AddDays(65), reread.DueAtUtc);
    }

    // ------------------------------------------------------------------
    // Credit FIFO + born Paid
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreditFifo_CommissionThenOverpayment_BornPaid_ThenPartial()
    {
        var episodeId = await GoLiveAsync();
        var olderCredit = SeedCommissionCredit(_tenantId, episodeId, 10m, ageDays: 5);
        var newerCredit = SeedCommissionCredit(_tenantId, episodeId, 5m, ageDays: 2);
        var overpaymentPayment = SeedOverpaymentCredit(_tenantId, episodeId, 20m);

        // Net 30: commission 10+5 first, then overpayment 15.
        await AccrueAsync(T0.AddDays(1));
        SetNow(T0.AddDays(30));
        var generated = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest());
        var statement = Assert.Single(generated.Value!.Generated);
        Assert.Equal(15m, statement.CommissionCreditApplied);
        Assert.Equal(15m, statement.OverpaymentCreditApplied);
        Assert.Equal(0m, statement.AmountDueAtIssue);

        var invoice = Assert.Single(await CommissionInvoicesAsync());
        Assert.Equal(InvoiceStatus.Paid, invoice.Status); // born Paid
        Assert.Equal(30m, invoice.Paid);
        Assert.Equal(30m, invoice.Total);

        var applications = await _db.CommissionCreditApplications
            .IgnoreQueryFilters().AsNoTracking()
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id).ToListAsync();
        Assert.Equal(2, applications.Count);
        Assert.All(applications, a =>
        {
            Assert.Equal(statement.Id, a.StatementId);
            Assert.Equal(invoice.Id, a.InvoiceId);
            Assert.Null(a.MoneyCorrectionId);
        });
        Assert.Equal(10m, applications.Single(a => a.CreditId == olderCredit).Amount);
        Assert.Equal(5m, applications.Single(a => a.CreditId == newerCredit).Amount);

        var applied = Assert.Single(await _db.MoneyCorrections
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Kind == MoneyCorrectionKind.CreditApplied).ToListAsync());
        Assert.Equal(overpaymentPayment, applied.PaymentId);
        Assert.Equal(invoice.Id, applied.InvoiceId);
        Assert.Equal(15m, applied.Amount);

        // Born Paid fires no activation: episode untouched.
        var episode = await _db.Subscriptions.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == episodeId);
        Assert.Equal(SubscriptionStatus.Active, episode.Status);
        Assert.Equal(T0, episode.CurrentPeriodEndsAtUtc);

        // Next slice net 30: commission credit exhausted, remaining
        // overpayment 5 applies, 25 due, invoice Issued.
        await AccrueAsync(T0.AddDays(31));
        SetNow(T0.AddDays(60));
        var second = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest());
        var secondStatement = Assert.Single(second.Value!.Generated);
        Assert.Equal(0m, secondStatement.CommissionCreditApplied);
        Assert.Equal(5m, secondStatement.OverpaymentCreditApplied);
        Assert.Equal(25m, secondStatement.AmountDueAtIssue);
        var secondInvoice = (await CommissionInvoicesAsync())[1];
        Assert.Equal(InvoiceStatus.Issued, secondInvoice.Status);
        Assert.Equal(5m, secondInvoice.Paid);
    }

    [Fact]
    public async Task TwoOverpaymentRowsSamePayment_NetOnceAgainstSpend()
    {
        // Plan-change conversion + settlement excess can put two
        // OverpaymentCredit rows on one payment. Available is
        // (60 + 40) - 50 already applied = 50, so a net-30
        // statement is fully covered by overpayment credit —
        // netting the spend against each earn row separately
        // would see only 10.
        var episodeId = await GoLiveAsync();
        var paymentId = SeedOverpaymentCredit(_tenantId, episodeId, 60m);
        var invoiceId = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == paymentId).Select(x => x.InvoiceId)
            .SingleAsync();
        _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = episodeId, InvoiceId = invoiceId,
            PaymentId = paymentId, Kind = MoneyCorrectionKind.OverpaymentCredit,
            Amount = 40m, Currency = "PKR", Days = 0,
            Reason = "Plan-change conversion held as credit.",
            Before = "seed", After = "seed", ActorId = _actor,
            CreatedAtUtc = T0.AddDays(-58),
        });
        _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = episodeId, InvoiceId = invoiceId,
            PaymentId = paymentId, Kind = MoneyCorrectionKind.CreditApplied,
            Amount = 50m, Currency = "PKR", Days = 0,
            Reason = "Applied to an earlier bill.",
            Before = "seed", After = "seed", ActorId = _actor,
            CreatedAtUtc = T0.AddDays(-57),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        await AccrueAsync(T0.AddDays(1)); // net 30 at 3%
        SetNow(T0.AddDays(30));
        var generated = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest());
        var statement = Assert.Single(generated.Value!.Generated);
        Assert.Equal(30m, statement.OverpaymentCreditApplied);
        Assert.Equal(0m, statement.AmountDueAtIssue);
    }

    [Fact]
    public async Task SubscriptionInvoice_NeverConsumesCommissionCredit()
    {
        var episodeId = await GoLiveAsync();
        SeedCommissionCredit(_tenantId, episodeId, 500m, ageDays: 3);
        SeedOverpaymentCredit(_tenantId, episodeId, 40m);

        // Tenant renewal creates a subscription invoice: only the
        // overpayment 40 may apply, commission credit stands.
        var service = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformManage,
                SubscriptionPermissionNames.Manage,
                SubscriptionPermissionNames.View,
            }));
        var renew = await service.RenewAsync();
        Assert.True(renew.IsSuccess, renew.Failure?.Message);
        Assert.Equal("Renewal", renew.Value!.Purpose);
        Assert.Equal(40m, renew.Value.Paid);
        Assert.Empty(await _db.CommissionCreditApplications
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        var credit = Assert.Single(await _db.CommissionCredits
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(500m, credit.Amount);
    }

    // ------------------------------------------------------------------
    // PendingIssuance backlog
    // ------------------------------------------------------------------

    [Fact]
    public async Task PendingIssuanceBacklog_DrainsOnce_NeverWhileFlagOff()
    {
        var episodeId = SeedEpisode(_tenantId);
        SeedPlatformRate();
        var pending = new CommissionStatement
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = episodeId, Kind = "Canonical",
            OperationKey = $"commission:{episodeId:N}:{T0.AddDays(-60).Ticks}",
            PeriodStartUtc = T0.AddDays(-60), PeriodEndUtc = T0.AddDays(-30),
            Currency = "PKR", GrossCommission = 120m,
            PreCreditNetAmount = 120m, AmountDueAtIssue = 120m,
            AccrualCount = 4, Status = "Issued",
            IssuanceState = "PendingIssuance", IssuedAtUtc = T0.AddDays(-30),
        };
        _db.CommissionStatements.Add(pending);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        // Flag off: refused, backlog untouched.
        var flagOff = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest());
        Assert.Equal(409, flagOff.Failure!.HttpStatus);
        Assert.Empty(await CommissionInvoicesAsync());

        // Flag on + Live: generate-due drains the backlog first.
        _flags.On.Add(_tenantId);
        var enable = await _billing.EnableAsync(_tenantId,
            new EnableCommissionRequest("Live", "go live"));
        Assert.True(enable.IsSuccess, enable.Failure?.Message);
        var generated = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest());
        Assert.True(generated.IsSuccess, generated.Failure?.Message);
        // BILL-08: backlog drain alone is a change (invoice minted,
        // credit spent) even though this call generated no new
        // statement — never Changed=false over moved money.
        Assert.Empty(generated.Value!.Generated);
        Assert.True(generated.Value.Changed);
        Assert.Contains(generated.Value.Existing, x => x.Id == pending.Id);

        var statement = await _db.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == pending.Id);
        Assert.Equal("Issued", statement.IssuanceState);
        Assert.NotNull(statement.InvoiceId);
        Assert.Equal(120m, statement.AmountDueAtIssue);
        // Due from issuance instant (period end is long past).
        Assert.Equal(T0.AddDays(7), statement.DueAtUtc);
        var invoice = Assert.Single(await CommissionInvoicesAsync());
        Assert.Equal(120m, invoice.Total);
        Assert.Single(await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation == "commission.invoice_issued").ToListAsync());

        // Repeat: exactly once — no second invoice or audit.
        var repeat = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest());
        Assert.True(repeat.IsSuccess, repeat.Failure?.Message);
        Assert.False(repeat.Value!.Changed);
        Assert.Single(await CommissionInvoicesAsync());
        Assert.Single(await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation == "commission.invoice_issued").ToListAsync());
    }

    [Fact]
    public async Task GenerateFinal_ExistingIsLatestFinal_NotLatestOverall()
    {
        // BILL-08: the loser/replay shape for a final pass must
        // answer the standing final even when a canonical slice
        // is newer — filtering after Take(1) answered empty.
        var episodeId = await GoLiveAsync();
        SetNow(T0.AddHours(1));
        var disable = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("closing shop"));
        Assert.True(disable.IsSuccess, disable.Failure?.Message);
        var interval = await _db.CommissionEnablements.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.TenantId == _tenantId);

        CommissionStatement SeedStatement(string kind, Guid? source,
            DateTime periodStart, DateTime periodEnd) => new()
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = episodeId, Kind = kind,
            SourceEnablementId = source,
            OperationKey = $"seed:{Guid.NewGuid():N}",
            PeriodStartUtc = periodStart, PeriodEndUtc = periodEnd,
            Currency = "PKR", GrossCommission = 0m,
            PreCreditNetAmount = 0m, AmountDueAtIssue = 0m,
            Status = "Issued", IssuanceState = "NotRequired",
            IssuedAtUtc = periodEnd,
        };
        var final = SeedStatement("Final", interval.Id,
            T0.AddDays(-30), T0);
        var canonical = SeedStatement("Canonical", null,
            T0, T0.AddDays(30));
        _db.CommissionStatements.AddRange(final, canonical);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var result = await CommissionKey().GenerateDueAsync(_tenantId,
            new CommissionGenerateDueRequest(Final: true));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Empty(result.Value!.Generated);
        Assert.False(result.Value.Changed);
        var existing = Assert.Single(result.Value.Existing);
        Assert.Equal(final.Id, existing.Id);
    }

    // ------------------------------------------------------------------
    // #23 conversion
    // ------------------------------------------------------------------

    [Fact]
    public async Task Conversion_BothKeys_LiveGuard_PartialFifo_Idempotent()
    {
        var episodeId = await GoLiveAsync();
        var olderCredit = SeedCommissionCredit(_tenantId, episodeId, 100m, ageDays: 6);
        var newerCredit = SeedCommissionCredit(_tenantId, episodeId, 50m, ageDays: 2);
        SeedOverpaymentCredit(_tenantId, episodeId, 70m);
        var request = new CommissionCreditConversionRequest(
            120m, "shop closed, paying credit back", "conv-1");

        // One key only -> 403 (either single key).
        var commissionOnly = await CommissionKey()
            .ConvertCommissionCreditAsync(_tenantId, request);
        Assert.Equal(403, commissionOnly.Failure!.HttpStatus);
        var subscriptionsOnly = await Statements(
                SubscriptionPermissionNames.PlatformManage)
            .ConvertCommissionCreditAsync(_tenantId, request);
        Assert.Equal(403, subscriptionsOnly.Failure!.HttpStatus);

        // Live interval open -> not stranded.
        var live = await BothKeys().ConvertCommissionCreditAsync(_tenantId, request);
        Assert.Equal(409, live.Failure!.HttpStatus);
        Assert.Equal("subscription.commission_credit_not_stranded",
            live.Failure.Code);

        // Close Live at the enable instant (frozen clock; no
        // accruals: zero final), then convert. Same-instant
        // close stores ToUtc = FromUtc + 1µs, satisfying
        // CK_SUB_CommissionEnablements_Interval on PostgreSQL
        // (proven in CommissionAccrualTests PG leg).
        var disable = await _billing.DisableAsync(_tenantId,
            new DisableCommissionRequest("closing shop"));
        Assert.True(disable.IsSuccess, disable.Failure?.Message);

        // Shape validation.
        var badAmount = await BothKeys().ConvertCommissionCreditAsync(_tenantId,
            new CommissionCreditConversionRequest(10.001m, "x", "conv-bad"));
        Assert.Equal("subscription.validation", badAmount.Failure!.Code);
        var tooMuch = await BothKeys().ConvertCommissionCreditAsync(_tenantId,
            new CommissionCreditConversionRequest(151m, "x", "conv-big"));
        Assert.Equal(409, tooMuch.Failure!.HttpStatus);
        Assert.Equal("subscription.commission_credit_insufficient",
            tooMuch.Failure.Code);

        var converted = await BothKeys()
            .ConvertCommissionCreditAsync(_tenantId, request);
        Assert.True(converted.IsSuccess, converted.Failure?.Message);
        Assert.True(converted.Value!.Changed);
        Assert.Equal(120m, converted.Value.Amount);
        Assert.Equal(30m, converted.Value.CommissionCreditBalanceAfter);
        var correction = converted.Value.Correction;
        Assert.Equal(MoneyCorrectionKind.CommissionCreditRefunded, correction.Kind);
        Assert.Null(correction.InvoiceId);
        Assert.Null(correction.PaymentId);
        Assert.Equal(2, converted.Value.Applications.Count);
        Assert.Equal(100m, converted.Value.Applications
            .Single(a => a.CreditId == olderCredit).Amount);
        Assert.Equal(20m, converted.Value.Applications
            .Single(a => a.CreditId == newerCredit).Amount);
        Assert.All(converted.Value.Applications, a =>
        {
            Assert.Null(a.StatementId);
            Assert.Null(a.InvoiceId);
            Assert.Equal(correction.Id, a.MoneyCorrectionId);
        });
        Assert.Single(await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation == "commission.credit_converted"
                && x.TenantId == _tenantId).ToListAsync());

        // Overpayment balance untouched: no CreditRefunded, earn stands.
        Assert.Empty(await _db.MoneyCorrections.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.Kind == MoneyCorrectionKind.CreditRefunded).ToListAsync());
        Assert.Equal(70m, (await _db.MoneyCorrections.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.Kind == MoneyCorrectionKind.OverpaymentCredit)
            .ToListAsync()).Sum(x => x.Amount));

        // Idempotent replay: same key + fingerprint, no new rows.
        var replay = await BothKeys().ConvertCommissionCreditAsync(_tenantId, request);
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.False(replay.Value!.Changed);
        Assert.Equal(correction.Id, replay.Value.Correction.Id);
        Assert.Equal(30m, replay.Value.CommissionCreditBalanceAfter);
        Assert.Equal(2, await _db.CommissionCreditApplications
            .IgnoreQueryFilters().CountAsync());
        Assert.Single(await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation == "commission.credit_converted").ToListAsync());

        // Same key, different amount -> conflict.
        var conflict = await BothKeys().ConvertCommissionCreditAsync(_tenantId,
            new CommissionCreditConversionRequest(
                30m, "shop closed, paying credit back", "conv-1"));
        Assert.Equal(409, conflict.Failure!.HttpStatus);
        Assert.Equal("subscription.idempotency_conflict", conflict.Failure.Code);

        // Remaining 30 converts under a new key; balance zero.
        var rest = await BothKeys().ConvertCommissionCreditAsync(_tenantId,
            new CommissionCreditConversionRequest(30m, "rest of it", "conv-2"));
        Assert.True(rest.IsSuccess, rest.Failure?.Message);
        Assert.Equal(0m, rest.Value!.CommissionCreditBalanceAfter);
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
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId,
                "Development", 1, new Dictionary<string, bool>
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

        public Task<bool> BranchBelongsToTenantAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult(Branches.TryGetValue(branchId, out var owner)
                && owner == tenantId);
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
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
}
