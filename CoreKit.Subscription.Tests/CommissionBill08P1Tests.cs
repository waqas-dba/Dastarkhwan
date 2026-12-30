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
/// BILL-08 opening commits: the BILL-07 review P1s (D-174).
/// P1-1 RequestCancellationAsync runs under the per-tenant
/// advisory-lock transaction (like CancelPendingPlanChangeAsync):
/// on PostgreSQL the unwrapped path threw from the money lock's
/// fail-closed ambient-transaction rule whenever a future renewal
/// invoice stood, instead of voiding it and restoring applied
/// credit; commission debt stands either way, and a payment
/// submitted concurrently never ends PendingReview on a Void bill.
/// P1-2 VoidPaymentAsync takes the money lock BEFORE the both-keys
/// clawback guard, so a single-key void racing commission
/// issuance spending the same overpayment excess can never claw
/// a commission invoice back without the commission key.
/// P1-3 unknown invoice purposes fail closed everywhere:
/// subscription legs test membership in the subscription-purpose
/// set (never Purpose != Commission), non-subscription purposes
/// are treated like commission for SoD and void refusal, and
/// CK_SUB_Invoices_Purpose pins the vocabulary in the database
/// (legacy rows are simulated by bypassing the check in-test).
/// SQLite harness leg for the sequential shapes; the race tests
/// are PostgreSQL-only (advisory locks are a no-op on SQLite) and
/// return early there — run with ConnectionStrings__Default set
/// for the PG leg (TestDb scratch database per test).
/// </summary>
public sealed class CommissionBill08P1Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();

    public CommissionBill08P1Tests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options,
            _tenant, _time);
        _db.Database.EnsureCreated();
        _tenant.Id = _tenantId;
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private DateTime T0 => new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private SubscriptionService Service(SubscriptionDbContext db,
        params string[] permissions)
        => new(db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(
                allowed: permissions));

    private SubscriptionService BothKeys() => Service(_db,
        SubscriptionPermissionNames.PlatformManage,
        SubscriptionPermissionNames.PlatformCommissionManage,
        SubscriptionPermissionNames.SubmitPayment,
        SubscriptionPermissionNames.View,
        SubscriptionPermissionNames.Manage);

    private SubscriptionService SubscriptionsKeyOnly() => Service(_db,
        SubscriptionPermissionNames.PlatformManage,
        SubscriptionPermissionNames.SubmitPayment,
        SubscriptionPermissionNames.View,
        SubscriptionPermissionNames.Manage);

    /// <summary>A second context on the same database (PostgreSQL
    /// leg only — on SQLite it would be a different in-memory
    /// database, which is why the race tests return early there).</summary>
    private SubscriptionDbContext SecondContext()
        => new(_testDb.Builder<SubscriptionDbContext>(
            new SqliteConnection("DataSource=:memory:")).Options,
            _tenant, _time);

    private Guid SeedEpisode(
        SubscriptionStatus status = SubscriptionStatus.Active,
        DateTime? periodStart = null, DateTime? periodEnd = null)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Premium", Status = PlanStatus.Published,
            CreatedAtUtc = T0.AddDays(-400),
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1,
            Name = "Premium v1", MonthlyPrice = 5000, AnnualPrice = 50000,
            Currency = "PKR", GracePeriodDays = 7,
            Status = PlanStatus.Published, CreatedAtUtc = T0.AddDays(-400),
            PublishedAtUtc = T0.AddDays(-400),
            EffectiveAtUtc = T0.AddDays(-400),
        };
        var episode = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = status,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = 5000,
            Currency = "PKR", PlanNameSnapshot = "Premium",
            PlanVersionNumber = 1, GracePeriodDays = 7,
            StartsAtUtc = periodStart ?? T0.AddDays(-30),
            CurrentPeriodStartsAtUtc = periodStart ?? T0.AddDays(-30),
            CurrentPeriodEndsAtUtc = periodEnd ?? T0,
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return episode.Id;
    }

    private Guid SeedInvoice(Guid subscriptionId, string purpose,
        decimal total = 5000m, decimal paid = 0m,
        InvoiceStatus status = InvoiceStatus.Issued,
        DateTime? periodStart = null, DateTime? periodEnd = null,
        DateTime? dueAt = null, DateTime? issuedAt = null)
    {
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = subscriptionId,
            Number = $"DK-20261225-{Guid.NewGuid():N}",
            OperationKey = $"seed:{Guid.NewGuid():N}",
            Purpose = purpose,
            IssuedAtUtc = issuedAt ?? T0.AddDays(-1),
            DueAtUtc = dueAt ?? T0.AddDays(14),
            PeriodStartUtc = periodStart ?? T0.AddDays(-30),
            PeriodEndUtc = periodEnd ?? T0,
            Currency = "PKR", Subtotal = total, Total = total, Paid = paid,
            Status = status,
        };
        invoice.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = invoice.Id,
            Description = "Seed bill", Quantity = 1,
            UnitPrice = total, Amount = total,
            LineKind = "Subscription",
        });
        _db.Invoices.Add(invoice);
        if (purpose is not (InvoicePurposes.Initial or InvoicePurposes.Renewal
                or InvoicePurposes.PlanChange or InvoicePurposes.Commission))
        {
            // Simulate a legacy row predating CK_SUB_Invoices_Purpose:
            // bypass the check for this insert only.
            if (_testDb.IsPostgres)
                _db.Database.ExecuteSqlRaw(
                    "ALTER TABLE subscription.\"SUB_Invoices\" "
                    + "DROP CONSTRAINT \"CK_SUB_Invoices_Purpose\"");
            else
                _db.Database.ExecuteSqlRaw(
                    "PRAGMA ignore_check_constraints = ON");
            try { _db.SaveChanges(); }
            finally
            {
                if (!_testDb.IsPostgres)
                    _db.Database.ExecuteSqlRaw(
                        "PRAGMA ignore_check_constraints = OFF");
            }
        }
        else
        {
            _db.SaveChanges();
        }
        _db.ChangeTracker.Clear();
        return invoice.Id;
    }

    private Guid SeedPayment(Guid invoiceId, decimal amount,
        ManualPaymentStatus status = ManualPaymentStatus.Approved)
    {
        var payment = new ManualPayment
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, InvoiceId = invoiceId,
            IdempotencyKey = $"seed-{Guid.NewGuid():N}",
            Amount = amount, Currency = "PKR", Method = "BankTransfer",
            Reference = $"REF-{Guid.NewGuid():N}"[..20],
            PaidAtUtc = T0, Status = status,
            Source = PaymentSource.TenantSubmitted,
            SubmittedAtUtc = T0, SubmittedBy = _actor,
            VerifiedAtUtc = status == ManualPaymentStatus.Approved ? T0 : null,
            VerifiedBy = status == ManualPaymentStatus.Approved ? _actor : null,
        };
        _db.Payments.Add(payment);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return payment.Id;
    }

    private void SeedCorrection(Guid subscriptionId, Guid? invoiceId,
        Guid? paymentId, MoneyCorrectionKind kind, decimal amount)
    {
        _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = subscriptionId, InvoiceId = invoiceId,
            PaymentId = paymentId, Kind = kind, Amount = amount,
            Currency = "PKR", Reason = "seed", Before = "before",
            After = "after", ActorId = _actor, CreatedAtUtc = T0,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private async Task<SubscriptionInvoice> InvoiceAsync(Guid id)
        => await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == id);

    // ------------------------------------------------------------------
    // P1-1 cancellation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Cancellation_VoidsFutureRenewal_RestoresAppliedCredit_CommissionAndUnknownStand()
    {
        var episode = SeedEpisode(periodStart: T0.AddDays(-30), periodEnd: T0);
        // Future renewal bill carrying 1,000 of applied overpayment
        // credit (the shape that threw on PostgreSQL unwrapped).
        var sourceInvoice = SeedInvoice(episode, InvoicePurposes.Initial,
            total: 5000m, paid: 5000m, status: InvoiceStatus.Paid,
            periodStart: T0.AddDays(-60), periodEnd: T0.AddDays(-30));
        var sourcePayment = SeedPayment(sourceInvoice, 6000m);
        SeedCorrection(episode, sourceInvoice, sourcePayment,
            MoneyCorrectionKind.OverpaymentCredit, 1000m);
        var renewal = SeedInvoice(episode, InvoicePurposes.Renewal,
            total: 5000m, paid: 1000m,
            periodStart: T0, periodEnd: T0.AddDays(30));
        SeedCorrection(episode, renewal, sourcePayment,
            MoneyCorrectionKind.CreditApplied, 1000m);
        var commission = SeedInvoice(episode, InvoicePurposes.Commission,
            total: 595m, periodStart: T0.AddDays(-30), periodEnd: T0);
        var unknown = SeedInvoice(episode, "LegacyKind",
            total: 700m, periodStart: T0, periodEnd: T0.AddDays(30));

        var cancelled = await BothKeys().RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true, Reason: "closing"));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Message);

        var renewalRow = await InvoiceAsync(renewal);
        Assert.Equal(InvoiceStatus.Void, renewalRow.Status);
        Assert.Equal(0m, renewalRow.Paid);
        // Applied credit returned to the balance, never stranded.
        Assert.True(await _db.MoneyCorrections.IgnoreQueryFilters()
            .AsNoTracking().AnyAsync(x =>
                x.Kind == MoneyCorrectionKind.CreditRestored
                && x.InvoiceId == renewal && x.Amount == 1000m));
        // Commission debt and the unknown-purpose bill stand.
        Assert.Equal(InvoiceStatus.Issued, (await InvoiceAsync(commission)).Status);
        Assert.Equal(InvoiceStatus.Issued, (await InvoiceAsync(unknown)).Status);
    }

    [Fact]
    public async Task Cancellation_SubmitRace_PendingPaymentNeverStandsOnVoidBill()
    {
        // PostgreSQL leg: advisory locks do not exist on SQLite.
        if (!_testDb.IsPostgres) return;
        var episode = SeedEpisode(periodStart: T0.AddDays(-30), periodEnd: T0);
        var renewal = SeedInvoice(episode, InvoicePurposes.Renewal,
            periodStart: T0, periodEnd: T0.AddDays(30));

        await using var submitDb = SecondContext();
        await using var cancelDb = SecondContext();
        var submit = Service(submitDb,
            SubscriptionPermissionNames.SubmitPayment,
            SubscriptionPermissionNames.Manage);
        var cancel = Service(cancelDb,
            SubscriptionPermissionNames.SubmitPayment,
            SubscriptionPermissionNames.Manage);

        var submitTask = Task.Run(() => submit.SubmitPaymentAsync(
            new SubmitManualPaymentRequest(renewal, "BankTransfer",
                "REF-RACE-1", T0, 5000m, null, "race-submit-1", SenderName: "Test Sender", SenderMobile: "03001234567")));
        var cancelTask = Task.Run(() => cancel.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true,
                Reason: "closing")));
        var submitted = await submitTask;
        var cancelled = await cancelTask;

        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Message);
        var invoice = await InvoiceAsync(renewal);
        Assert.Equal(InvoiceStatus.Void, invoice.Status);
        // The invariant: no PendingReview payment on the Void bill.
        // Submit-first ends Expired by the cancellation; cancel-first
        // refuses the submission with invoice_settled.
        var payments = await _db.Payments.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.InvoiceId == renewal).ToListAsync();
        Assert.DoesNotContain(payments,
            x => x.Status == ManualPaymentStatus.PendingReview);
        if (submitted.IsSuccess)
            Assert.Contains(payments,
                x => x.Status == ManualPaymentStatus.Expired);
        else
            Assert.Equal("subscription.invoice_settled",
                submitted.Failure!.Code);
    }

    // ------------------------------------------------------------------
    // P1-2 void-payment clawback guard inside the money lock
    // ------------------------------------------------------------------

    [Fact]
    public async Task VoidPayment_ExcessAlreadyOnCommissionBill_SingleKeyRefused_CommissionUntouched()
    {
        var episode = SeedEpisode();
        var planInvoice = SeedInvoice(episode, InvoicePurposes.Initial,
            total: 5000m, paid: 5000m, status: InvoiceStatus.Paid);
        var sourcePayment = SeedPayment(planInvoice, 6000m);
        SeedCorrection(episode, planInvoice, sourcePayment,
            MoneyCorrectionKind.OverpaymentCredit, 1000m);
        var commission = SeedInvoice(episode, InvoicePurposes.Commission,
            total: 595m, paid: 595m, status: InvoiceStatus.Paid);
        SeedCorrection(episode, commission, sourcePayment,
            MoneyCorrectionKind.CreditApplied, 595m);

        var refused = await SubscriptionsKeyOnly().VoidPaymentAsync(
            sourcePayment, new VoidPaymentRequest("mistake"));
        Assert.False(refused.IsSuccess);
        Assert.Equal(403, refused.Failure!.HttpStatus);
        var commissionRow = await InvoiceAsync(commission);
        Assert.Equal(InvoiceStatus.Paid, commissionRow.Status);
        Assert.Equal(595m, commissionRow.Paid);
        Assert.False(await _db.MoneyCorrections.IgnoreQueryFilters()
            .AsNoTracking().AnyAsync(x =>
                x.Kind == MoneyCorrectionKind.CreditClawedBack));
    }

    [Fact]
    public async Task VoidPayment_SingleKeyRacingCommissionIssuance_NeverClawsCommissionWithoutKey()
    {
        // PostgreSQL leg: the money lock is the arbiter.
        if (!_testDb.IsPostgres) return;
        var episode = SeedEpisode();
        var planInvoice = SeedInvoice(episode, InvoicePurposes.Initial,
            total: 5000m, paid: 5000m, status: InvoiceStatus.Paid);
        var sourcePayment = SeedPayment(planInvoice, 6000m);
        SeedCorrection(episode, planInvoice, sourcePayment,
            MoneyCorrectionKind.OverpaymentCredit, 1000m);
        // Pre-BILL-07 PendingIssuance statement: generate-due drains
        // it, spending the overpayment excess FIFO (§8.5.2).
        var statement = new CommissionStatement
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = episode, Kind = "Canonical",
            OperationKey = $"commission:{episode:N}:{T0.AddDays(-30).Ticks}",
            PeriodStartUtc = T0.AddDays(-30), PeriodEndUtc = T0,
            Currency = "PKR", GrossCommission = 595m,
            PreCreditNetAmount = 595m, AmountDueAtIssue = 595m,
            AccrualCount = 20, Status = "Issued",
            IssuanceState = "PendingIssuance", IssuedAtUtc = T0,
        };
        _db.CommissionStatements.Add(statement);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        await using var voidDb = SecondContext();
        await using var generateDb = SecondContext();
        var voidService = Service(voidDb,
            SubscriptionPermissionNames.PlatformManage);
        var flags = new FakeFlags();
        flags.On.Add(_tenantId);
        var directory = new FakeScopeDirectory();
        directory.Tenants.Add(_tenantId);
        var statements = new CommissionStatementService(generateDb,
            new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformManage,
                SubscriptionPermissionNames.PlatformCommissionManage,
            }), directory, flags, new EmptyFactsPort(),
            new EmptyRefundPort());

        var voidTask = Task.Run(() => voidService.VoidPaymentAsync(
            sourcePayment, new VoidPaymentRequest("mistake")));
        var generateTask = Task.Run(() => statements.GenerateDueAsync(
            _tenantId, new CommissionGenerateDueRequest(
                IdempotencyKey: "race-generate-1")));
        var voided = await voidTask;
        var generated = await generateTask;
        Assert.True(generated.IsSuccess, generated.Failure?.Message);

        var commission = await _db.Invoices.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x =>
                x.Purpose == InvoicePurposes.Commission);
        var clawed = await _db.MoneyCorrections.IgnoreQueryFilters()
            .AsNoTracking().AnyAsync(x =>
                x.Kind == MoneyCorrectionKind.CreditClawedBack
                && x.InvoiceId == commission.Id);
        // Exactly one of the two serialized shapes, never a
        // single-key clawback of the commission bill:
        // generate-first → void refused 403, commission born Paid
        // from the excess and untouched;
        // void-first → excess reversed, commission issues unpaid.
        Assert.False(clawed);
        if (voided.IsSuccess)
        {
            Assert.Equal(0m, commission.Paid);
            Assert.Equal(InvoiceStatus.Issued, commission.Status);
        }
        else
        {
            Assert.Equal(403, voided.Failure!.HttpStatus);
            Assert.Equal(595m, commission.Paid);
            Assert.Equal(InvoiceStatus.Paid, commission.Status);
        }
    }

    // ------------------------------------------------------------------
    // P1-3 unknown purpose fail-closed
    // ------------------------------------------------------------------

    [Fact]
    public async Task UnknownPurpose_VoidRefused_AndCorrectionsNeedBothKeys()
    {
        var episode = SeedEpisode();
        var unknown = SeedInvoice(episode, "LegacyKind", total: 700m);
        var payment = SeedPayment(unknown, 700m);
        var paidUnknown = await InvoiceAsync(unknown);
        Assert.Equal(0m, paidUnknown.Paid);

        var voidRefused = await BothKeys().VoidInvoiceAsync(
            _tenantId, unknown, new VoidInvoiceRequest("cancel it"));
        Assert.False(voidRefused.IsSuccess);
        Assert.Equal("subscription.commission_invoice_not_voidable",
            voidRefused.Failure!.Code);
        Assert.Equal(InvoiceStatus.Issued, (await InvoiceAsync(unknown)).Status);

        var grantDenied = await SubscriptionsKeyOnly().GrantCreditAsync(
            _tenantId, new GrantCreditRequest(unknown, 100m, "goodwill"));
        Assert.False(grantDenied.IsSuccess);
        Assert.Equal(403, grantDenied.Failure!.HttpStatus);

        var voidPaymentDenied = await SubscriptionsKeyOnly()
            .VoidPaymentAsync(payment, new VoidPaymentRequest("mistake"));
        Assert.False(voidPaymentDenied.IsSuccess);
        Assert.Equal(403, voidPaymentDenied.Failure!.HttpStatus);

        var refundDenied = await SubscriptionsKeyOnly()
            .RecordRefundAsync(payment,
                new RecordRefundRequest(100m, "handed back"));
        Assert.False(refundDenied.IsSuccess);
        Assert.Equal(403, refundDenied.Failure!.HttpStatus);
    }

    [Fact]
    public async Task UnknownPurpose_RenewIgnoresIt_AndAggregatesCountItAsNonPlan()
    {
        var episode = SeedEpisode(periodStart: T0.AddDays(-29),
            periodEnd: T0.AddDays(1));
        var unknown = SeedInvoice(episode, "LegacyKind", total: 700m,
            dueAt: T0.AddDays(-1), issuedAt: T0.AddDays(-2));

        // Renew: the unknown bill neither blocks nor substitutes.
        var renewed = await BothKeys().RenewAsync();
        Assert.True(renewed.IsSuccess, renewed.Failure?.Message);
        Assert.Equal(InvoicePurposes.Renewal, renewed.Value!.Purpose);
        Assert.NotEqual(unknown, renewed.Value.Id);

        // Attention: overdue unknown counts as commission-side,
        // never as a subscription due.
        var attention = await BothKeys().GetPlatformAttentionAsync();
        Assert.True(attention.IsSuccess, attention.Failure?.Message);
        Assert.Equal(0, attention.Value!.OverdueDues);
        Assert.Equal(1, attention.Value.OverdueCommissionDues);

        // Overview: invoiced/outstanding split the same way.
        var overview = await BothKeys().GetPlatformOverviewAsync(30);
        Assert.True(overview.IsSuccess, overview.Failure?.Message);
        Assert.DoesNotContain(overview.Value!.InvoicedByCurrency,
            x => x.Amount == 700m);
        Assert.Contains(overview.Value.CommissionInvoicedByCurrency!,
            x => x.Currency == "PKR" && x.Amount == 700m);
        Assert.Contains(overview.Value.CommissionOutstandingByCurrency!,
            x => x.Currency == "PKR" && x.Amount == 700m);
        Assert.DoesNotContain(overview.Value.OutstandingByCurrency,
            x => x.Amount == 700m);
    }

    [Fact]
    public async Task UnknownPurpose_EntitlementFlagsIgnoreIt()
    {
        var episode = SeedEpisode(status: SubscriptionStatus.Pending);
        var unknown = SeedInvoice(episode, "LegacyKind", total: 700m);
        SeedPayment(unknown, 700m, ManualPaymentStatus.PendingReview);

        var reader = new SubscriptionEntitlementReader(_db, _time);
        var state = await reader.GetStateSummaryAsync(_tenantId);
        Assert.False(state.InvoiceOutstanding);
        Assert.False(state.PaymentPendingReview);
    }

    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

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
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId,
                "Development", 1, new Dictionary<string, bool>
                {
                    [KnownFeatureFlags.SubscriptionCommission] =
                        On.Contains(tenantId),
                }));
    }

    private sealed class EmptyFactsPort : ICommissionOrderFactsPort
    {
        public Task<CommissionOrderFacts?> GetAsync(Guid orderId,
            CancellationToken ct = default)
            => Task.FromResult<CommissionOrderFacts?>(null);
        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc,
            Guid? afterOrderId, int take, CancellationToken ct = default)
            => Task.FromResult(new CommissionOrderFactsPage(
                Array.Empty<CommissionOrderFacts>(), null, null, 0));
        public Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
            => Task.FromResult(new CommissionOrderFactsPage(
                Array.Empty<CommissionOrderFacts>(), null, null, 0));
    }

    private sealed class EmptyRefundPort : ICommissionRefundFactsPort
    {
        public Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CommissionRefundFacts>>(
                Array.Empty<CommissionRefundFacts>());
        public Task<CommissionRefundFactsPage> ListRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc,
            Guid? afterOrderPaymentId, int take,
            CancellationToken ct = default)
            => Task.FromResult(new CommissionRefundFactsPage(
                Array.Empty<CommissionRefundFacts>(), null, null, 0));
        public Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime? afterRefundedAtUtc,
            Guid? afterOrderPaymentId, int take,
            CancellationToken ct = default)
            => Task.FromResult(new CommissionRefundFactsPage(
                Array.Empty<CommissionRefundFacts>(), null, null, 0));
    }

    private sealed class FakeScopeDirectory : ICommissionScopeDirectory
    {
        public HashSet<Guid> Tenants { get; } = new();
        public Task<bool> TenantExistsAsync(Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(Tenants.Contains(tenantId));
        public Task<bool> BranchBelongsToTenantAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult(false);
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
        private sealed class Restore(TestTenant tenant, Guid? previous)
            : IDisposable
        { public void Dispose() => tenant.Id = previous; }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
