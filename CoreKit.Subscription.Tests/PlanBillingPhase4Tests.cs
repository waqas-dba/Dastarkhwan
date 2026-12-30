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
/// Plan/billing Phase 4 backend safety fixes (review 2026-12-29):
/// reference-reuse app/DB agreement, cash-record idempotency, proof
/// beyond shape + reuse + deletion-guard read, amount scale/max,
/// purpose-separated pending counts, cross-purpose overpayment
/// credit preserved, platform payment-submitted raise, and submit
/// tied to active payment instructions. Financial rules unchanged:
/// partial/over stay submittable, credit stays purpose-agnostic.
/// SQLite harness leg (TestDb switches to real PostgreSQL when
/// ConnectionStrings__Default is configured).
/// </summary>
public sealed class PlanBillingPhase4Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();

    public PlanBillingPhase4Tests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options,
            _tenant, _time);
        _db.Database.EnsureCreated();
        _tenant.Id = _tenantId;
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private DateTime T0 => _time.Now.UtcDateTime;

    private SubscriptionService Service(
        IPaymentProofVerifier? proofVerifier = null,
        IPlatformPaymentSubmittedNotifier? notifier = null,
        SubscriptionOptions? options = null)
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true),
            options: options, proofVerifier: proofVerifier,
            paymentSubmittedNotifier: notifier);

    private Guid SeedEpisode()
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
            PublishedAtUtc = T0.AddDays(-400), EffectiveAtUtc = T0.AddDays(-400),
        };
        var episode = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = 5000m,
            Currency = "PKR", PlanNameSnapshot = "Premium",
            PlanVersionNumber = 1, GracePeriodDays = 7,
            StartsAtUtc = T0.AddDays(-30),
            CurrentPeriodStartsAtUtc = T0.AddDays(-30),
            CurrentPeriodEndsAtUtc = T0.AddDays(1),
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return episode.Id;
    }

    private Guid SeedInvoice(Guid subscriptionId, string purpose,
        decimal total = 1000m, decimal paid = 0m)
    {
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = subscriptionId,
            Number = $"DK-20261229-{Guid.NewGuid():N}",
            OperationKey = $"seed:{Guid.NewGuid():N}",
            Purpose = purpose, IssuedAtUtc = T0, DueAtUtc = T0.AddDays(14),
            PeriodStartUtc = T0.AddDays(-30), PeriodEndUtc = T0.AddDays(1),
            Currency = "PKR", Subtotal = total, Total = total, Paid = paid,
            Status = InvoiceStatus.Issued,
        };
        invoice.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = invoice.Id,
            Description = "Bill", Quantity = 1, UnitPrice = total,
            Amount = total,
            // Seed shortcut: purpose is the fact under test; a real
            // commission line names its statement (shape check).
            LineKind = "Subscription",
        });
        _db.Invoices.Add(invoice);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return invoice.Id;
    }

    private SubmitManualPaymentRequest Submit(Guid invoiceId, string reference,
        decimal amount, string key, string method = "BankTransfer",
        string? proofUrl = null)
        => new(invoiceId, method, reference, T0, amount, null, key, proofUrl,
            SenderName: "Test Sender", SenderMobile: "03001234567");

    private string ProofUrl() =>
        $"/media/files/{_tenantId:N}/{Guid.NewGuid():N}.jpg";

    [Fact]
    public async Task Same_invoice_reference_reuse_is_reference_used_not_pending()
    {
        var episode = SeedEpisode();
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Renewal);
        var service = Service();
        var first = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-1", 400m, "key-1"));
        Assert.True(first.IsSuccess, first.Failure?.Message);
        var verified = await service.VerifyPaymentAsync(
            first.Value!.Id, true, new VerifyManualPaymentRequest());
        Assert.True(verified.IsSuccess, verified.Failure?.Message);

        // Partial settled; remainder still owed. Reusing the same
        // real-world reference toward the SAME bill: the DB index
        // has no same-invoice exception, so the app must refuse
        // with payment_reference_used (before Phase 4 this reached
        // the index and was misclassified payment_pending).
        var reused = await service.SubmitPaymentAsync(
            Submit(invoiceId, "txn-1", 600m, "key-2"));
        Assert.False(reused.IsSuccess);
        Assert.Equal("subscription.payment_reference_used", reused.Failure!.Code);
    }

    [Fact]
    public async Task Cash_partial_recording_with_key_replays_and_conflicts()
    {
        var episode = SeedEpisode();
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Renewal);
        var service = Service();
        var request = new RecordCashPaymentRequest(
            invoiceId, 400m, "part cash", IdempotencyKey: "till-42");
        var first = await service.RecordCashPaymentAsync(_tenantId, request);
        Assert.True(first.IsSuccess, first.Failure?.Message);

        var replay = await service.RecordCashPaymentAsync(_tenantId, request);
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Equal(first.Value!.Id, replay.Value!.Id);
        var invoice = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == invoiceId);
        Assert.Equal(400m, invoice.Paid);

        var conflict = await service.RecordCashPaymentAsync(_tenantId,
            request with { Amount = 401m });
        Assert.False(conflict.IsSuccess);
        Assert.Equal("subscription.idempotency_conflict", conflict.Failure!.Code);

        // Without a key, repeat partial cash remains legitimately
        // repeatable real money (historical behaviour preserved).
        var again = await service.RecordCashPaymentAsync(_tenantId,
            new RecordCashPaymentRequest(invoiceId, 100m));
        var again2 = await service.RecordCashPaymentAsync(_tenantId,
            new RecordCashPaymentRequest(invoiceId, 100m));
        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.True(again2.IsSuccess, again2.Failure?.Message);
        Assert.NotEqual(again.Value!.Id, again2.Value!.Id);
    }

    [Fact]
    public async Task Amount_scale_and_max_are_rejected_never_rounded()
    {
        var episode = SeedEpisode();
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Renewal);
        var service = Service(options: new SubscriptionOptions
            { MaxSubscriptionPrice = 100000m });

        var scaled = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-S", 100.001m, "key-s"));
        Assert.False(scaled.IsSuccess);
        Assert.Equal("subscription.validation", scaled.Failure!.Code);

        var tooBig = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-B", 100000.01m, "key-b"));
        Assert.False(tooBig.IsSuccess);

        var cashScaled = await service.RecordCashPaymentAsync(_tenantId,
            new RecordCashPaymentRequest(invoiceId, 10.005m));
        Assert.False(cashScaled.IsSuccess);

        // Two-decimal partial/over amounts stay submittable.
        var ok = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-OK", 1500.50m, "key-ok"));
        Assert.True(ok.IsSuccess, ok.Failure?.Message);
    }

    [Fact]
    public async Task Proof_must_be_stored_and_single_use_until_released()
    {
        var episode = SeedEpisode();
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Renewal);
        var invoice2Id = SeedInvoice(episode, InvoicePurposes.Renewal);
        var proof = ProofUrl();
        var verifier = new FakeProofVerifier(accepted: proof);
        var service = Service(proofVerifier: verifier);

        // Well-shaped but not a stored payment-proof upload.
        var fake = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-P1", 100m, "key-p1", proofUrl: ProofUrl()));
        Assert.False(fake.IsSuccess);
        Assert.Equal("subscription.validation", fake.Failure!.Code);

        var first = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-P2", 100m, "key-p2", proofUrl: proof));
        Assert.True(first.IsSuccess, first.Failure?.Message);
        Assert.True(await service.IsProofAwaitingReviewAsync(_tenantId, proof));

        // Same receipt on a second standing payment: refused.
        var reused = await service.SubmitPaymentAsync(
            Submit(invoice2Id, "TXN-P3", 100m, "key-p3", proofUrl: proof));
        Assert.False(reused.IsSuccess);
        Assert.Equal("subscription.payment_proof_used", reused.Failure!.Code);

        // Rejection releases the proof for the corrected resubmission,
        // and the deletion guard lifts with the decision.
        var rejected = await service.VerifyPaymentAsync(
            first.Value!.Id, false, new VerifyManualPaymentRequest("Unreadable."));
        Assert.True(rejected.IsSuccess, rejected.Failure?.Message);
        Assert.False(await service.IsProofAwaitingReviewAsync(_tenantId, proof));
        var corrected = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-P4", 100m, "key-p4", proofUrl: proof));
        Assert.True(corrected.IsSuccess, corrected.Failure?.Message);
    }

    [Fact]
    public async Task Submit_is_tied_to_active_instructions_once_configured()
    {
        var episode = SeedEpisode();
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Renewal);
        _db.PaymentInstructions.AddRange(
            new PaymentInstruction
            {
                Id = Guid.NewGuid(), Method = "BankTransfer",
                AccountTitle = "Dastarkhwan", AccountNumber = "PK00",
                Active = false, UpdatedAtUtc = T0,
            },
            new PaymentInstruction
            {
                Id = Guid.NewGuid(), Method = "JazzCash",
                AccountTitle = "Dastarkhwan", AccountNumber = "0300",
                Active = true, UpdatedAtUtc = T0,
            });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        var service = Service();

        var inactive = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-I1", 100m, "key-i1"));
        Assert.False(inactive.IsSuccess);
        Assert.Equal("subscription.payment_instructions_missing",
            inactive.Failure!.Code);

        var unpublished = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-I2", 100m, "key-i2", method: "Easypaisa"));
        Assert.False(unpublished.IsSuccess);
        Assert.Equal("subscription.payment_instructions_missing",
            unpublished.Failure!.Code);

        var active = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-I3", 100m, "key-i3", method: "JazzCash"));
        Assert.True(active.IsSuccess, active.Failure?.Message);
    }

    [Fact]
    public async Task Pending_counts_are_purpose_separated_and_sum_to_total()
    {
        var episode = SeedEpisode();
        var planInvoice = SeedInvoice(episode, InvoicePurposes.Renewal);
        var commissionInvoice = SeedInvoice(episode, InvoicePurposes.Commission);
        var service = Service();
        Assert.True((await service.SubmitPaymentAsync(
            Submit(planInvoice, "TXN-A", 100m, "key-a"))).IsSuccess);
        Assert.True((await service.SubmitPaymentAsync(
            Submit(commissionInvoice, "TXN-C", 100m, "key-c"))).IsSuccess);

        _time.Now = _time.Now.AddDays(4);
        var attention = await service.GetPlatformAttentionAsync();
        Assert.True(attention.IsSuccess, attention.Failure?.Message);
        Assert.Equal(2, attention.Value!.PendingPayments);
        Assert.Equal(1, attention.Value.PendingPlanPayments);
        Assert.Equal(1, attention.Value.PendingCommissionPayments);
        Assert.Equal(2, attention.Value.AgeingPendingPayments);
        Assert.Equal(1, attention.Value.AgeingPendingPlanPayments);
        Assert.Equal(1, attention.Value.AgeingPendingCommissionPayments);
    }

    [Fact]
    public async Task Submitted_payment_raises_platform_notification_once_per_payment()
    {
        var episode = SeedEpisode();
        var invoiceId = SeedInvoice(episode, InvoicePurposes.Renewal);
        var notifier = new FakeNotifier();
        var service = Service(notifier: notifier);

        var submitted = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-N", 100m, "key-n"));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Message);
        Assert.Equal(new[] { submitted.Value!.Id }, notifier.PaymentIds);

        // Idempotent replay raises the same payment id (the ledger
        // dedupes on it); a decided payment's replay raises nothing.
        var replay = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-N", 100m, "key-n"));
        Assert.True(replay.IsSuccess);
        Assert.Equal(2, notifier.PaymentIds.Count);
        Assert.All(notifier.PaymentIds,
            id => Assert.Equal(submitted.Value.Id, id));

        await service.VerifyPaymentAsync(submitted.Value.Id, false,
            new VerifyManualPaymentRequest("No match."));
        var decidedReplay = await service.SubmitPaymentAsync(
            Submit(invoiceId, "TXN-N", 100m, "key-n"));
        Assert.True(decidedReplay.IsSuccess);
        Assert.Equal(2, notifier.PaymentIds.Count);
    }

    [Fact]
    public async Task Commission_overpayment_credit_settles_next_plan_bill()
    {
        // Cross-purpose credit preserved by design (Phase 4): excess
        // on a commission bill is tenant money held by the platform
        // and applies FIFO to the next bill, plan bills included.
        var episode = SeedEpisode();
        var commissionInvoice = SeedInvoice(
            episode, InvoicePurposes.Commission, total: 100m);
        var service = Service();
        var submitted = await service.SubmitPaymentAsync(
            Submit(commissionInvoice, "TXN-X", 150m, "key-x"));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Message);
        var verified = await service.VerifyPaymentAsync(
            submitted.Value!.Id, true, new VerifyManualPaymentRequest());
        Assert.True(verified.IsSuccess, verified.Failure?.Message);

        var renewal = await service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Message);
        Assert.Equal(InvoicePurposes.Renewal, renewal.Value!.Purpose);
        Assert.Equal(50m, renewal.Value.Paid);
    }

    private sealed class FakeProofVerifier : IPaymentProofVerifier
    {
        private readonly string _accepted;
        public FakeProofVerifier(string accepted) => _accepted = accepted;
        public Task<bool> IsStoredPaymentProofAsync(Guid tenantId,
            string proofUrl, CancellationToken ct = default)
            => Task.FromResult(proofUrl == _accepted);
    }

    private sealed class FakeNotifier : IPlatformPaymentSubmittedNotifier
    {
        public List<Guid> PaymentIds { get; } = new();
        public Task NotifyPaymentSubmittedAsync(Guid tenantId, Guid paymentId,
            CancellationToken ct = default)
        {
            PaymentIds.Add(paymentId);
            return Task.CompletedTask;
        }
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
