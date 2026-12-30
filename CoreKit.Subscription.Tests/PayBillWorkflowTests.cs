using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Subscription.Validation;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// Pay Bill workflow (owner 2026-12-30): sender name + mobile are
/// required on every tenant submission, stored normalized, shown
/// in the admin review queue; the PAY- submission reference is
/// stable across submit/queue/history; confirm/reject audit facts
/// (who/when) ride the platform response; duplicate confirm is a
/// replay, never a double settle; rejection needs a reason and a
/// corrected resubmission may reuse the transaction reference.
/// SQLite harness leg, like PlanBillingPhase4Tests.
/// </summary>
public sealed class PayBillWorkflowTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();

    public PayBillWorkflowTests()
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

    private SubscriptionService Service() => new(_db, _tenant,
        new TestHttpContextAccessor(_actor), _time,
        permissions: new FakeSubscriptionPermissionChecker(allowAll: true));

    private Guid _episodeId;

    private Guid SeedInvoice(decimal total = 1000m)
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
            PlanVersionId = version.Id, Status = SubscriptionStatus.Pending,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = total,
            Currency = "PKR", PlanNameSnapshot = "Premium",
            PlanVersionNumber = 1, GracePeriodDays = 7,
            StartsAtUtc = T0.AddDays(-1),
            CurrentPeriodStartsAtUtc = T0.AddDays(-1),
            CurrentPeriodEndsAtUtc = T0.AddDays(29),
        };
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = episode.Id,
            Number = $"DK-20261230-{Guid.NewGuid():N}",
            OperationKey = $"seed:{Guid.NewGuid():N}",
            Purpose = InvoicePurposes.Initial, IssuedAtUtc = T0,
            DueAtUtc = T0.AddDays(14), PeriodStartUtc = T0.AddDays(-1),
            PeriodEndUtc = T0.AddDays(29), Currency = "PKR",
            Subtotal = total, Total = total, Paid = 0m,
            Status = InvoiceStatus.Issued,
        };
        invoice.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = invoice.Id,
            Description = "Bill", Quantity = 1, UnitPrice = total,
            Amount = total, LineKind = "Subscription",
        });
        _episodeId = episode.Id;
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.Invoices.Add(invoice);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return invoice.Id;
    }

    private SubmitManualPaymentRequest Submit(Guid invoiceId,
        string reference = "TXN-1", string key = "key-1",
        string? senderName = "Ahmed Khan", string? senderMobile = "0300 1234567")
        => new(invoiceId, "JazzCash", reference, T0, 1000m, null, key,
            SenderName: senderName, SenderMobile: senderMobile);

    [Theory]
    [InlineData(null, "03001234567")]
    [InlineData("   ", "03001234567")]
    [InlineData("Ahmed Khan", null)]
    [InlineData("Ahmed Khan", "")]
    [InlineData("Ahmed Khan", "02134567890")]
    [InlineData("Ahmed Khan", "0300123")]
    public async Task Sender_name_and_valid_mobile_are_required(
        string? senderName, string? senderMobile)
    {
        var invoiceId = SeedInvoice();
        var result = await Service().SubmitPaymentAsync(
            Submit(invoiceId, senderName: senderName, senderMobile: senderMobile));
        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.validation", result.Failure!.Code);
        Assert.Empty(_db.Payments.ToList());
    }

    [Fact]
    public void Validator_names_the_sender_fields_plainly()
    {
        var validator = new SubmitManualPaymentRequestValidator();
        var noName = validator.Validate(Submit(Guid.NewGuid(), senderName: null));
        Assert.Contains(noName.Errors,
            e => e.ErrorMessage.Contains("Sender name is required"));
        var noMobile = validator.Validate(Submit(Guid.NewGuid(), senderMobile: "123"));
        Assert.Contains(noMobile.Errors,
            e => e.ErrorMessage.Contains("Sender mobile number is required"));
    }

    [Fact]
    public async Task Submit_stores_sender_normalized_and_reference_is_stable()
    {
        var invoiceId = SeedInvoice();
        var service = Service();
        var submitted = await service.SubmitPaymentAsync(Submit(invoiceId));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Message);
        Assert.Equal("Ahmed Khan", submitted.Value!.SenderName);
        Assert.Equal("+923001234567", submitted.Value.SenderMobile);
        Assert.StartsWith("PAY-", submitted.Value.SubmissionReference);
        Assert.Equal(16, submitted.Value.SubmissionReference.Length);
        // Not confirmed yet: still waiting for review.
        Assert.Equal(ManualPaymentStatus.PendingReview, submitted.Value.Status);
        Assert.Null(submitted.Value.VerifiedAtUtc);

        var pending = await service.ListPendingPaymentsAsync(1, 50);
        var queued = Assert.Single(pending.Items);
        Assert.Equal(submitted.Value.SubmissionReference, queued.SubmissionReference);
        Assert.Equal("Ahmed Khan", queued.SenderName);
        Assert.Equal("+923001234567", queued.SenderMobile);

        var mine = await service.ListTenantPaymentsAsync(1, 50);
        var history = Assert.Single(mine.Items);
        Assert.Equal(submitted.Value.SubmissionReference, history.SubmissionReference);
        Assert.Equal("Ahmed Khan", history.SenderName);
        // Tenant never sees the verifier identity/note.
        Assert.Null(history.VerifiedById);
        Assert.Null(history.VerificationReason);
    }

    [Fact]
    public async Task Replay_binds_sender_facts_to_the_idempotency_key()
    {
        var invoiceId = SeedInvoice();
        var service = Service();
        var first = await service.SubmitPaymentAsync(Submit(invoiceId));
        Assert.True(first.IsSuccess, first.Failure?.Message);
        var replay = await service.SubmitPaymentAsync(Submit(invoiceId));
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Equal(first.Value!.Id, replay.Value!.Id);
        var changed = await service.SubmitPaymentAsync(
            Submit(invoiceId, senderMobile: "03219876543"));
        Assert.False(changed.IsSuccess);
        Assert.Equal("subscription.idempotency_conflict", changed.Failure!.Code);
    }

    [Fact]
    public async Task Confirm_records_who_and_when_and_duplicate_confirm_replays()
    {
        var invoiceId = SeedInvoice();
        var service = Service();
        var submitted = await service.SubmitPaymentAsync(Submit(invoiceId));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Message);

        var confirmed = await service.VerifyPaymentAsync(submitted.Value!.Id, true,
            new VerifyManualPaymentRequest("Seen in JazzCash"));
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.Equal(ManualPaymentStatus.Approved, confirmed.Value!.Status);
        Assert.Equal(_actor, confirmed.Value.VerifiedById);
        Assert.Equal(T0, confirmed.Value.VerifiedAtUtc);
        Assert.Equal("Seen in JazzCash", confirmed.Value.VerificationReason);

        // Duplicate confirm: same recorded outcome, no re-settle.
        var again = await service.VerifyPaymentAsync(submitted.Value.Id, true,
            new VerifyManualPaymentRequest());
        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.Equal(confirmed.Value.VerifiedAtUtc, again.Value!.VerifiedAtUtc);
        var invoice = _db.Invoices.Single(x => x.Id == invoiceId);
        Assert.Equal(1000m, invoice.Paid);
    }

    [Fact]
    public async Task Reject_needs_reason_then_corrected_resubmit_reuses_reference()
    {
        var invoiceId = SeedInvoice();
        var service = Service();
        var submitted = await service.SubmitPaymentAsync(Submit(invoiceId));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Message);

        var reasonless = await service.VerifyPaymentAsync(
            submitted.Value!.Id, false, new VerifyManualPaymentRequest());
        Assert.False(reasonless.IsSuccess);

        var rejected = await service.VerifyPaymentAsync(submitted.Value.Id, false,
            new VerifyManualPaymentRequest("Transaction ID does not match our record"));
        Assert.True(rejected.IsSuccess, rejected.Failure?.Message);
        Assert.Equal(_actor, rejected.Value!.VerifiedById);
        Assert.NotNull(rejected.Value.VerifiedAtUtc);

        var mine = await service.ListTenantPaymentsAsync(1, 50);
        Assert.Equal("Transaction ID does not match our record",
            Assert.Single(mine.Items).RejectionReason);

        // Corrected details: same transaction reference is released
        // by the rejection, so the resubmission stands.
        var corrected = await service.SubmitPaymentAsync(
            Submit(invoiceId, key: "key-2"));
        Assert.True(corrected.IsSuccess, corrected.Failure?.Message);
        Assert.NotEqual(submitted.Value.Id, corrected.Value!.Id);
    }

    [Fact]
    public async Task Duplicate_transaction_reference_is_refused()
    {
        var invoiceId = SeedInvoice();
        var service = Service();
        var first = await service.SubmitPaymentAsync(Submit(invoiceId));
        Assert.True(first.IsSuccess, first.Failure?.Message);
        await service.VerifyPaymentAsync(first.Value!.Id, true,
            new VerifyManualPaymentRequest());
        // A second bill cannot be paid with the same transaction.
        var second = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = _episodeId,
            Number = $"DK-20261230-{Guid.NewGuid():N}",
            OperationKey = $"seed:{Guid.NewGuid():N}",
            Purpose = InvoicePurposes.Renewal, IssuedAtUtc = T0,
            DueAtUtc = T0.AddDays(14), PeriodStartUtc = T0,
            PeriodEndUtc = T0.AddDays(30), Currency = "PKR",
            Subtotal = 1000m, Total = 1000m, Paid = 0m,
            Status = InvoiceStatus.Issued,
        };
        second.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = second.Id,
            Description = "Bill", Quantity = 1, UnitPrice = 1000m,
            Amount = 1000m, LineKind = "Subscription",
        });
        _db.Invoices.Add(second);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        var secondInvoice = second.Id;
        var duplicate = await service.SubmitPaymentAsync(
            Submit(secondInvoice, key: "key-2"));
        Assert.False(duplicate.IsSuccess);
        Assert.Equal("subscription.payment_reference_used", duplicate.Failure!.Code);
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
