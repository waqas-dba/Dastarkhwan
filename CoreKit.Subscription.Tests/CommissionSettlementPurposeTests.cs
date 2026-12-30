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
/// BILL-07 settlement purpose contract (D-174, BILL-02 §8.2 P0-1,
/// gate T63/T69/T76): a Purpose=Commission invoice settles
/// invoice/payment/credit ONLY — never subscription status, period,
/// trial, grace (incl. extension consume-once), scheduled
/// cancellation, pending plan change, AgreedPrice or plan version —
/// on every entry path (tenant submit + platform verify, record
/// cash, grant credit / credit settlement, void payment, record
/// refund), and stays settleable in every subscription state so
/// final debt is collectible without reactivation. Commission
/// invoices are never voided (incl. by cancellation/lifecycle
/// void sweeps), corrections on them require both platform keys,
/// overdue commission is visibility-only, and subscription-purpose
/// settlement behaviour is unchanged. Commission invoices are
/// seeded directly here: the purpose gate must hold BEFORE the
/// first commission invoice can be issued (issuance is proven in
/// CommissionIssuanceTests). SQLite harness leg; the same
/// regressions run on PostgreSQL in CommissionIssuancePgTests.
/// </summary>
public sealed class CommissionSettlementPurposeTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();

    public CommissionSettlementPurposeTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options,
            _tenant, _time);
        _db.Database.EnsureCreated();
        _tenant.Id = _tenantId;
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private DateTime Now => _time.Now.UtcDateTime;
    private DateTime T0 => new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private SubscriptionService Service(params string[] permissions)
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(
                allowed: permissions));

    private SubscriptionService BothKeys() => Service(
        SubscriptionPermissionNames.PlatformManage,
        SubscriptionPermissionNames.PlatformCommissionManage,
        SubscriptionPermissionNames.SubmitPayment,
        SubscriptionPermissionNames.View,
        SubscriptionPermissionNames.Manage);

    private SubscriptionService SubscriptionsKeyOnly() => Service(
        SubscriptionPermissionNames.PlatformManage,
        SubscriptionPermissionNames.SubmitPayment,
        SubscriptionPermissionNames.View,
        SubscriptionPermissionNames.Manage);

    /// <summary>Seeds plan + version + episode in the given state.
    /// Annual period [T0-30d, T0+335d) unless overridden, so a
    /// commission period inside it is the annual-interim trap shape:
    /// settling it must not truncate the annual period to the
    /// 30-day commission slice.</summary>
    private Guid SeedEpisode(
        SubscriptionStatus status = SubscriptionStatus.Active,
        BillingCycle cycle = BillingCycle.Annual,
        decimal agreedPrice = 50000m, int graceDays = 7, int graceExtension = 0,
        DateTime? periodStart = null, DateTime? periodEnd = null,
        DateTime? trialEnds = null, DateTime? graceEnds = null,
        DateTime? cancelAt = null, Guid? pendingVersionId = null,
        DateTime? pendingChangeAt = null, DateTime? pendingRequestedAt = null)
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
            Currency = "PKR", GracePeriodDays = graceDays,
            Status = PlanStatus.Published, CreatedAtUtc = T0.AddDays(-400),
            PublishedAtUtc = T0.AddDays(-400),
            EffectiveAtUtc = T0.AddDays(-400),
        };
        var episode = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = status, BillingCycle = cycle,
            AgreedPrice = agreedPrice, Currency = "PKR",
            PlanNameSnapshot = "Premium", PlanVersionNumber = 1,
            GracePeriodDays = graceDays, GraceExtensionDays = graceExtension,
            StartsAtUtc = periodStart ?? T0.AddDays(-30),
            CurrentPeriodStartsAtUtc = periodStart ?? T0.AddDays(-30),
            CurrentPeriodEndsAtUtc = periodEnd ?? T0.AddDays(335),
            TrialEndsAtUtc = trialEnds, GraceEndsAtUtc = graceEnds,
            CancelAtUtc = cancelAt,
            CancelledAtUtc = status == SubscriptionStatus.Cancelled
                ? T0.AddDays(-1) : null,
            PendingPlanVersionId = pendingVersionId,
            PendingBillingCycle = pendingVersionId is null
                ? null : BillingCycle.Monthly,
            PendingChangeAtUtc = pendingChangeAt,
            PendingChangeRequestedAtUtc = pendingRequestedAt,
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return episode.Id;
    }

    private Guid SeedInvoice(Guid subscriptionId, string purpose,
        decimal total = 595m, decimal paid = 0m,
        InvoiceStatus status = InvoiceStatus.Issued,
        DateTime? periodStart = null, DateTime? periodEnd = null,
        DateTime? dueAt = null, DateTime? issuedAt = null)
    {
        // Statement period unique per (tenant, subscription, bounds):
        // jitter default commission periods so one episode can carry
        // several seeded commission bills.
        if (purpose == InvoicePurposes.Commission && periodStart is null)
        {
            var jitter = TimeSpan.FromMinutes(Random.Shared.Next(1, 100000));
            periodStart = T0.AddDays(-30).Add(jitter);
            periodEnd ??= T0.Add(jitter);
        }
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = subscriptionId,
            Number = $"DK-20261225-{Guid.NewGuid():N}",
            OperationKey = purpose == InvoicePurposes.Commission
                ? $"commission-invoice:{Guid.NewGuid():N}"
                : $"seed:{Guid.NewGuid():N}",
            Purpose = purpose,
            IssuedAtUtc = issuedAt ?? T0,
            DueAtUtc = dueAt ?? T0.AddDays(14),
            PeriodStartUtc = periodStart ?? T0.AddDays(-30),
            PeriodEndUtc = periodEnd ?? T0,
            Currency = "PKR", Subtotal = total, Total = total, Paid = paid,
            Status = status,
        };
        Guid? statementId = null;
        if (purpose == InvoicePurposes.Commission)
        {
            // Real shape: the aggregated commission line names its
            // statement (line shape check), statement PendingIssuance
            // first, then the issuance transition stamps the invoice.
            var statement = new CommissionStatement
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                SubscriptionId = subscriptionId, Kind = "Canonical",
                OperationKey = $"commission:{subscriptionId:N}:"
                    + $"{(periodStart ?? T0.AddDays(-30)).Ticks}:{Guid.NewGuid():N}",
                PeriodStartUtc = periodStart ?? T0.AddDays(-30),
                PeriodEndUtc = periodEnd ?? T0, Currency = "PKR",
                GrossCommission = total, PreCreditNetAmount = total,
                AmountDueAtIssue = total, AccrualCount = 20,
                Status = "Issued", IssuanceState = "PendingIssuance",
                IssuedAtUtc = issuedAt ?? T0,
            };
            statementId = statement.Id;
            _db.CommissionStatements.Add(statement);
            _db.SaveChanges();
            _db.ChangeTracker.Clear();
        }
        invoice.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = invoice.Id,
            Description = purpose == InvoicePurposes.Commission
                ? "Commission 2026-11-25 to 2026-12-25 (20 orders)"
                : "Premium subscription (Annual)",
            Quantity = 1, UnitPrice = total, Amount = total,
            LineKind = purpose == InvoicePurposes.Commission
                ? "Commission" : "Subscription",
            CommissionStatementId = statementId,
        });
        _db.Invoices.Add(invoice);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        if (statementId is { } sid)
        {
            var statement = _db.CommissionStatements.IgnoreQueryFilters()
                .Single(x => x.Id == sid);
            statement.IssuanceState = "Issued";
            statement.InvoiceId = invoice.Id;
            statement.DueAtUtc = invoice.DueAtUtc;
            _db.SaveChanges();
            _db.ChangeTracker.Clear();
        }
        return invoice.Id;
    }

    private Guid SeedPayment(Guid invoiceId, decimal amount,
        ManualPaymentStatus status = ManualPaymentStatus.PendingReview,
        string method = "BankTransfer")
    {
        var payment = new ManualPayment
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, InvoiceId = invoiceId,
            IdempotencyKey = $"seed-{Guid.NewGuid():N}",
            Amount = amount, Currency = "PKR", Method = method,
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

    /// <summary>Every subscription field settlement could mutate,
    /// as one comparable snapshot (§8.2 list).</summary>
    private async Task<string> SubscriptionSnapshotAsync(Guid id)
    {
        var row = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == id);
        return string.Join("|", row.Status, row.BillingCycle,
            row.AgreedPrice, row.Currency, row.PlanId, row.PlanVersionId,
            row.PlanVersionNumber, row.PlanNameSnapshot, row.GracePeriodDays,
            row.GraceExtensionDays, row.CurrentPeriodStartsAtUtc.Ticks,
            row.CurrentPeriodEndsAtUtc?.Ticks, row.TrialEndsAtUtc?.Ticks,
            row.GraceEndsAtUtc?.Ticks, row.CancelAtUtc?.Ticks,
            row.CancelledAtUtc?.Ticks, row.PendingPlanVersionId,
            row.PendingBillingCycle, row.PendingChangeAtUtc?.Ticks,
            row.PendingChangeRequestedAtUtc?.Ticks);
    }

    private async Task<SubscriptionInvoice> InvoiceAsync(Guid id)
        => await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == id);

    [Fact]
    public async Task AnnualInterim_CommissionVerifyFull_SubscriptionUntouched()
    {
        var episode = SeedEpisode(graceExtension: 5,
            cancelAt: T0.AddDays(335));
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Commission);
        var before = await SubscriptionSnapshotAsync(episode);
        var service = BothKeys();

        var submitted = await service.SubmitPaymentAsync(
            new SubmitManualPaymentRequest(invoiceId, "BankTransfer",
                "COMM-ANNUAL-1", T0, 595m, null, "key-comm-annual", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Message);
        Assert.Equal(InvoicePurposes.Commission, submitted.Value!.Purpose);

        var pending = Assert.Single(
            (await service.ListPendingPaymentsAsync(1, 10)).Items);
        Assert.Equal(InvoicePurposes.Commission, pending.Purpose);
        Assert.Contains("Commission bill", pending.NextStep);

        var verified = await service.VerifyPaymentAsync(
            submitted.Value.Id, true, new VerifyManualPaymentRequest());
        Assert.True(verified.IsSuccess, verified.Failure?.Message);
        Assert.Equal(InvoicePurposes.Commission, verified.Value!.Purpose);

        var invoice = await InvoiceAsync(invoiceId);
        Assert.Equal(InvoiceStatus.Paid, invoice.Status);
        Assert.Equal(595m, invoice.Paid);
        // Annual period not truncated to the commission slice; trial/
        // grace/extension/cancellation/agreed price all untouched.
        Assert.Equal(before, await SubscriptionSnapshotAsync(episode));
        Assert.False(await _db.TenantAlerts.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.Kind == SubscriptionAlertKind.PlanActive));
        Assert.False(await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.Operation == "subscription.payment_activated"));
    }

    [Theory]
    [InlineData(SubscriptionStatus.Trialing)]
    [InlineData(SubscriptionStatus.PastDue)]
    [InlineData(SubscriptionStatus.Expired)]
    [InlineData(SubscriptionStatus.Suspended)]
    [InlineData(SubscriptionStatus.Cancelled)]
    public async Task CommissionCashSettlement_EveryState_NoReactivation(
        SubscriptionStatus status)
    {
        var episode = SeedEpisode(status,
            trialEnds: status == SubscriptionStatus.Trialing
                ? T0.AddDays(10) : null,
            graceEnds: status == SubscriptionStatus.PastDue
                ? T0.AddDays(3) : null,
            graceExtension: status == SubscriptionStatus.PastDue ? 3 : 0,
            periodEnd: status == SubscriptionStatus.Trialing
                ? T0.AddDays(10) : T0.AddDays(335));
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Commission);
        var before = await SubscriptionSnapshotAsync(episode);

        // Record cash needs only platform.subscriptions.manage (§10.2);
        // final debt is collectible without reactivating the shop.
        var recorded = await SubscriptionsKeyOnly().RecordCashPaymentAsync(
            _tenantId, new RecordCashPaymentRequest(invoiceId, 595m, "cash"));
        Assert.True(recorded.IsSuccess, recorded.Failure?.Message);
        Assert.Equal(InvoicePurposes.Commission, recorded.Value!.Purpose);
        Assert.Equal(InvoiceStatus.Paid, (await InvoiceAsync(invoiceId)).Status);
        Assert.Equal(before, await SubscriptionSnapshotAsync(episode));
    }

    [Fact]
    public async Task PendingPlanChange_CommissionSettlement_NotAppliedNotRepriced()
    {
        // The exact trap shape: pending change effective at/before the
        // commission invoice period start, requested before it issued —
        // subscription settlement would apply it and set
        // AgreedPrice = invoice.Total (595). Commission must not.
        var pendingPlan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Basic", Status = PlanStatus.Published,
            CreatedAtUtc = T0.AddDays(-400),
        };
        var pendingVersion = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = pendingPlan.Id, VersionNumber = 1,
            Name = "Basic v1", MonthlyPrice = 1000, AnnualPrice = 10000,
            Currency = "PKR", GracePeriodDays = 3,
            Status = PlanStatus.Published, CreatedAtUtc = T0.AddDays(-400),
            PublishedAtUtc = T0.AddDays(-400), EffectiveAtUtc = T0.AddDays(-400),
        };
        _db.Plans.Add(pendingPlan);
        _db.PlanVersions.Add(pendingVersion);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var episode = SeedEpisode(pendingVersionId: pendingVersion.Id,
            pendingChangeAt: T0.AddDays(-30),
            pendingRequestedAt: T0.AddDays(-31));
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Commission,
            periodStart: T0.AddDays(-30), periodEnd: T0, issuedAt: T0);
        var before = await SubscriptionSnapshotAsync(episode);

        var recorded = await BothKeys().RecordCashPaymentAsync(
            _tenantId, new RecordCashPaymentRequest(invoiceId, 700m, "cash"));
        Assert.True(recorded.IsSuccess, recorded.Failure?.Message);
        Assert.Equal(InvoiceStatus.Paid, (await InvoiceAsync(invoiceId)).Status);
        // Overpayment excess mints overpayment credit (§8.4) — money
        // leg only, subscription still byte-identical.
        Assert.Equal(before, await SubscriptionSnapshotAsync(episode));
        var row = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == episode);
        Assert.Equal(50000m, row.AgreedPrice);
        Assert.Equal(pendingVersion.Id, row.PendingPlanVersionId);
        var excess = Assert.Single(await _db.MoneyCorrections
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(MoneyCorrectionKind.OverpaymentCredit, excess.Kind);
        Assert.Equal(105m, excess.Amount);
    }

    [Fact]
    public async Task GrantCreditCommission_BothKeys_FullyCreditedNoActivation()
    {
        var episode = SeedEpisode(SubscriptionStatus.Suspended);
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Commission);
        var before = await SubscriptionSnapshotAsync(episode);

        var denied = await SubscriptionsKeyOnly().GrantCreditAsync(_tenantId,
            new GrantCreditRequest(invoiceId, 595m, "write-off"));
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);
        Assert.Equal(0m, (await InvoiceAsync(invoiceId)).Paid);

        var granted = await BothKeys().GrantCreditAsync(_tenantId,
            new GrantCreditRequest(invoiceId, 595m,
                "write-off of final commission debt"));
        Assert.True(granted.IsSuccess, granted.Failure?.Message);
        Assert.Equal(InvoiceStatus.Paid, (await InvoiceAsync(invoiceId)).Status);
        Assert.Equal(before, await SubscriptionSnapshotAsync(episode));
    }

    /// <summary>BILL-12 P2: grant-credit / record-refund amounts
    /// carry at most two decimal places, matching commission
    /// adjustment/conversion validation — a sub-paisa 0.001 on a
    /// commission invoice is refused and moves nothing.</summary>
    [Fact]
    public async Task GrantCreditAndRefundCommission_SubPaisaAmount_Refused()
    {
        var episode = SeedEpisode();
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Commission);

        var credit = await BothKeys().GrantCreditAsync(_tenantId,
            new GrantCreditRequest(invoiceId, 0.001m, "sub-paisa"));
        Assert.False(credit.IsSuccess);
        Assert.Equal("subscription.validation", credit.Failure!.Code);
        Assert.Equal(0m, (await InvoiceAsync(invoiceId)).Paid);

        var paidInvoiceId = SeedInvoice(episode,
            InvoicePurposes.Commission, paid: 595m,
            status: InvoiceStatus.Paid);
        var paymentId = SeedPayment(paidInvoiceId, 595m,
            ManualPaymentStatus.Approved);
        var refund = await BothKeys().RecordRefundAsync(paymentId,
            new RecordRefundRequest(0.001m, "sub-paisa"));
        Assert.False(refund.IsSuccess);
        Assert.Equal("subscription.validation", refund.Failure!.Code);
        Assert.Equal(595m, (await InvoiceAsync(paidInvoiceId)).Paid);
    }

    [Fact]
    public async Task VoidCommissionInvoice_Refused_AppliedCreditNotRestored()
    {
        var episode = SeedEpisode();
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Commission,
            paid: 200m);
        // Applied overpayment credit standing on the bill: the void
        // machinery's restore leg must never run for commission.
        _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = episode, InvoiceId = invoiceId,
            PaymentId = Guid.NewGuid(), Kind = MoneyCorrectionKind.CreditApplied,
            Amount = 200m, Currency = "PKR", Reason = "applied",
            Before = "before", After = "after", ActorId = _actor,
            CreatedAtUtc = T0,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var refused = await BothKeys().VoidInvoiceAsync(_tenantId, invoiceId,
            new VoidInvoiceRequest("cancel it"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.commission_invoice_not_voidable",
            refused.Failure!.Code);
        Assert.Equal(409, refused.Failure.HttpStatus);
        var invoice = await InvoiceAsync(invoiceId);
        Assert.Equal(InvoiceStatus.Issued, invoice.Status);
        Assert.Equal(200m, invoice.Paid);
        Assert.False(await _db.MoneyCorrections.IgnoreQueryFilters()
            .AsNoTracking().AnyAsync(
                x => x.Kind == MoneyCorrectionKind.CreditRestored));
    }

    [Fact]
    public async Task VoidPaymentAndRefundCommission_BothKeys_PaidMovesOnly()
    {
        var episode = SeedEpisode(SubscriptionStatus.Cancelled);
        var before = await SubscriptionSnapshotAsync(episode);

        var voidInvoiceId = SeedInvoice(episode, InvoicePurposes.Commission,
            paid: 595m, status: InvoiceStatus.Paid);
        var voidPaymentId = SeedPayment(voidInvoiceId, 595m,
            ManualPaymentStatus.Approved);
        var deniedVoid = await SubscriptionsKeyOnly().VoidPaymentAsync(
            voidPaymentId, new VoidPaymentRequest("mistake"));
        Assert.False(deniedVoid.IsSuccess);
        Assert.Equal(403, deniedVoid.Failure!.HttpStatus);
        Assert.Equal(InvoiceStatus.Paid,
            (await InvoiceAsync(voidInvoiceId)).Status);

        var voided = await BothKeys().VoidPaymentAsync(
            voidPaymentId, new VoidPaymentRequest("mistake"));
        Assert.True(voided.IsSuccess, voided.Failure?.Message);
        var reopened = await InvoiceAsync(voidInvoiceId);
        Assert.Equal(0m, reopened.Paid);
        Assert.Equal(InvoiceStatus.Issued, reopened.Status);
        Assert.Equal(before, await SubscriptionSnapshotAsync(episode));

        var refundInvoiceId = SeedInvoice(episode, InvoicePurposes.Commission,
            paid: 595m, status: InvoiceStatus.Paid);
        var refundPaymentId = SeedPayment(refundInvoiceId, 595m,
            ManualPaymentStatus.Approved);
        var deniedRefund = await SubscriptionsKeyOnly().RecordRefundAsync(
            refundPaymentId, new RecordRefundRequest(100m, "handed back"));
        Assert.False(deniedRefund.IsSuccess);
        Assert.Equal(403, deniedRefund.Failure!.HttpStatus);

        var refunded = await BothKeys().RecordRefundAsync(
            refundPaymentId, new RecordRefundRequest(100m, "handed back"));
        Assert.True(refunded.IsSuccess, refunded.Failure?.Message);
        Assert.Equal(495m, (await InvoiceAsync(refundInvoiceId)).Paid);
        Assert.Equal(before, await SubscriptionSnapshotAsync(episode));
    }

    [Fact]
    public async Task Cancellation_VoidsSubscriptionBill_NeverCommissionDebt()
    {
        var episode = SeedEpisode();
        var renewalId = SeedInvoice(episode, InvoicePurposes.Renewal,
            total: 50000m, periodStart: T0.AddDays(335),
            periodEnd: T0.AddDays(700));
        // Even a commission period starting after the cancellation
        // instant (supplemental-final shape) is debt, not a future
        // subscription period to withdraw.
        var commissionId = SeedInvoice(episode, InvoicePurposes.Commission,
            periodStart: T0.AddDays(1), periodEnd: T0.AddDays(31));

        var cancelled = await BothKeys().RequestCancellationAsync(
            new CancelSubscriptionRequest(false, "closing"));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Message);
        Assert.Equal(InvoiceStatus.Void, (await InvoiceAsync(renewalId)).Status);
        Assert.Equal(InvoiceStatus.Issued,
            (await InvoiceAsync(commissionId)).Status);
    }

    [Fact]
    public async Task Renew_OpenCommissionBill_DoesNotBlockOrSubstitute()
    {
        var episode = SeedEpisode(cycle: BillingCycle.Monthly,
            agreedPrice: 5000m, periodStart: T0.AddDays(-29),
            periodEnd: T0.AddDays(1));
        var commissionId = SeedInvoice(episode, InvoicePurposes.Commission,
            issuedAt: T0.AddDays(-2));

        var renewed = await BothKeys().RenewAsync();
        Assert.True(renewed.IsSuccess, renewed.Failure?.Message);
        Assert.Equal(InvoicePurposes.Renewal, renewed.Value!.Purpose);
        Assert.NotEqual(commissionId, renewed.Value.Id);
        Assert.Equal(InvoiceStatus.Issued,
            (await InvoiceAsync(commissionId)).Status);
    }

    [Fact]
    public async Task OverdueCommission_MarkedOverdue_NoSubscriptionConsequence()
    {
        var episode = SeedEpisode();
        var commissionId = SeedInvoice(episode, InvoicePurposes.Commission,
            dueAt: T0.AddDays(-1));
        var before = await SubscriptionSnapshotAsync(episode);
        var service = BothKeys();

        await service.ProcessDueAsync(100);
        Assert.Equal(InvoiceStatus.Overdue,
            (await InvoiceAsync(commissionId)).Status);
        Assert.Equal(before, await SubscriptionSnapshotAsync(episode));

        var attention = await service.GetPlatformAttentionAsync();
        Assert.True(attention.IsSuccess, attention.Failure?.Message);
        Assert.Equal(0, attention.Value!.OverdueDues);
        Assert.Equal(1, attention.Value.OverdueCommissionDues);

        var overview = await service.GetPlatformOverviewAsync(30);
        Assert.True(overview.IsSuccess, overview.Failure?.Message);
        Assert.Empty(overview.Value!.OutstandingByCurrency);
        Assert.Equal(595m, Assert.Single(
            overview.Value.CommissionOutstandingByCurrency!).Amount);
    }

    [Fact]
    public async Task EntitlementState_CommissionOutstanding_NotSubscriptionUnpaid()
    {
        var episode = SeedEpisode();
        SeedInvoice(episode, InvoicePurposes.Commission);
        var reader = new SubscriptionEntitlementReader(_db, _time);
        var state = await reader.GetStateSummaryAsync(_tenantId);
        Assert.False(state.InvoiceOutstanding);
        Assert.False(state.PaymentPendingReview);

        SeedInvoice(episode, InvoicePurposes.Renewal, total: 50000m);
        state = await reader.GetStateSummaryAsync(_tenantId);
        Assert.True(state.InvoiceOutstanding);
    }

    [Fact]
    public async Task SubscriptionPurposeSettlement_Unchanged_Activates()
    {
        var episode = SeedEpisode(SubscriptionStatus.Pending,
            cycle: BillingCycle.Monthly, agreedPrice: 5000m,
            periodStart: T0, periodEnd: T0.AddDays(30));
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Initial,
            total: 5000m, periodStart: T0, periodEnd: T0.AddDays(30));
        var service = BothKeys();
        var submitted = await service.SubmitPaymentAsync(
            new SubmitManualPaymentRequest(invoiceId, "BankTransfer",
                "INIT-1", T0, 5000m, null, "key-init-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Message);
        var verified = await service.VerifyPaymentAsync(
            submitted.Value!.Id, true, new VerifyManualPaymentRequest());
        Assert.True(verified.IsSuccess, verified.Failure?.Message);
        var row = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == episode);
        Assert.Equal(SubscriptionStatus.Active, row.Status);
        Assert.Equal(T0, row.CurrentPeriodStartsAtUtc);
        Assert.Equal(T0.AddDays(30), row.CurrentPeriodEndsAtUtc);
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
