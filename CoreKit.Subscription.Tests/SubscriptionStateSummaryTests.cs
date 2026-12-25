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
/// OB-02: the subscription state summary — one explicit-tenant read that
/// distinguishes none / pending-payment / pending-review / trialing /
/// active / past-due-grace / expired, with the entitled verdict matching
/// the operations gate and billing flags scoped to the episode.
/// </summary>
public sealed class SubscriptionStateSummaryTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) };
    private DateTime Now => _time.Now.UtcDateTime;

    public SubscriptionStateSummaryTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options, new TestTenant());
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private SubscriptionEntitlementReader Reader() => new(_db, _time);

    private async Task<(Guid TenantId, TenantSubscription Sub)> SeedAsync(
        SubscriptionStatus status, Action<TenantSubscription>? tune = null)
    {
        var tenantId = Guid.NewGuid();
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + tenantId.ToString("N")[..8], Name = "Plan",
            Visibility = PlanVisibility.Public, Status = PlanStatus.Published, CreatedAtUtc = Now,
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "Plan",
            MonthlyPrice = 1000m, AnnualPrice = 10000m, GracePeriodDays = 3,
            Status = PlanStatus.Published, CreatedAtUtc = Now,
        };
        var sub = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id, PlanVersionId = version.Id,
            Status = status, BillingCycle = BillingCycle.Monthly, AgreedPrice = 1000m,
            PlanNameSnapshot = "Plan", PlanVersionNumber = 1, GracePeriodDays = 3,
            StartsAtUtc = Now.AddDays(-10), CurrentPeriodStartsAtUtc = Now.AddDays(-10),
            CurrentPeriodEndsAtUtc = Now.AddDays(20),
        };
        tune?.Invoke(sub);
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(sub);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return (tenantId, sub);
    }

    private async Task<SubscriptionInvoice> AddInvoiceAsync(
        Guid tenantId, Guid subscriptionId, InvoiceStatus status = InvoiceStatus.Issued,
        decimal total = 1000m, decimal paid = 0m)
    {
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = tenantId, SubscriptionId = subscriptionId,
            Number = "INV-" + Guid.NewGuid().ToString("N")[..8],
            OperationKey = Guid.NewGuid().ToString("N"), Purpose = InvoicePurposes.Initial,
            IssuedAtUtc = Now, DueAtUtc = Now.AddDays(7),
            PeriodStartUtc = Now, PeriodEndUtc = Now.AddDays(30),
            Subtotal = total, Total = total, Paid = paid, Status = status,
        };
        _db.Invoices.Add(invoice);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return invoice;
    }

    private async Task AddPaymentAsync(Guid tenantId, Guid invoiceId, ManualPaymentStatus status)
    {
        _db.Payments.Add(new ManualPayment
        {
            Id = Guid.NewGuid(), TenantId = tenantId, InvoiceId = invoiceId,
            IdempotencyKey = Guid.NewGuid().ToString("N"), Amount = 1000m,
            Method = "BankTransfer", Reference = Guid.NewGuid().ToString("N"),
            PaidAtUtc = Now, Status = status, SubmittedAtUtc = Now,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task NoSubscription_ReadsNone()
    {
        var summary = await Reader().GetStateSummaryAsync(Guid.NewGuid());
        Assert.Equal(SubscriptionStates.None, summary.State);
        Assert.False(summary.IsEntitled);
        Assert.Null(summary.EffectiveStatus);
        Assert.False(summary.InvoiceOutstanding);
        Assert.False(summary.PaymentPendingReview);
    }

    [Fact]
    public async Task PendingWithoutPayment_ReadsPendingPayment_WithOutstandingInvoice()
    {
        var (tenantId, sub) = await SeedAsync(SubscriptionStatus.Pending);
        await AddInvoiceAsync(tenantId, sub.Id);

        var summary = await Reader().GetStateSummaryAsync(tenantId);
        Assert.Equal(SubscriptionStates.PendingPayment, summary.State);
        Assert.False(summary.IsEntitled);
        Assert.True(summary.InvoiceOutstanding);
        Assert.False(summary.PaymentPendingReview);
    }

    [Fact]
    public async Task PendingWithSubmittedPayment_ReadsPendingReview()
    {
        var (tenantId, sub) = await SeedAsync(SubscriptionStatus.Pending);
        var invoice = await AddInvoiceAsync(tenantId, sub.Id);
        await AddPaymentAsync(tenantId, invoice.Id, ManualPaymentStatus.PendingReview);

        var summary = await Reader().GetStateSummaryAsync(tenantId);
        Assert.Equal(SubscriptionStates.PendingReview, summary.State);
        Assert.False(summary.IsEntitled);
        Assert.True(summary.PaymentPendingReview);
    }

    [Fact]
    public async Task TrialingAndActive_ReadEntitled()
    {
        var (trialTenant, _) = await SeedAsync(SubscriptionStatus.Trialing,
            s => s.TrialEndsAtUtc = Now.AddDays(5));
        var trial = await Reader().GetStateSummaryAsync(trialTenant);
        Assert.Equal(SubscriptionStates.Trialing, trial.State);
        Assert.True(trial.IsEntitled);

        var (activeTenant, _) = await SeedAsync(SubscriptionStatus.Active);
        var active = await Reader().GetStateSummaryAsync(activeTenant);
        Assert.Equal(SubscriptionStates.Active, active.State);
        Assert.True(active.IsEntitled);
        Assert.Equal(SubscriptionStatus.Active, active.EffectiveStatus);
    }

    [Fact]
    public async Task PastDueInsideGrace_ReadsGraceAndEntitled_PastGraceReadsExpired()
    {
        var (graceTenant, _) = await SeedAsync(SubscriptionStatus.PastDue,
            s => s.GraceEndsAtUtc = Now.AddDays(2));
        var grace = await Reader().GetStateSummaryAsync(graceTenant);
        Assert.Equal(SubscriptionStates.PastDueGrace, grace.State);
        Assert.True(grace.IsEntitled);

        var (lapsedTenant, _) = await SeedAsync(SubscriptionStatus.PastDue,
            s => s.GraceEndsAtUtc = Now.AddDays(-1));
        var lapsed = await Reader().GetStateSummaryAsync(lapsedTenant);
        Assert.Equal(SubscriptionStates.Expired, lapsed.State);
        Assert.False(lapsed.IsEntitled);
        Assert.Equal(SubscriptionStatus.Expired, lapsed.EffectiveStatus);
    }

    [Fact]
    public async Task ActivePastPeriodEndInsideGrace_ReadsGrace_NotActive()
    {
        var (tenantId, _) = await SeedAsync(SubscriptionStatus.Active,
            s => s.CurrentPeriodEndsAtUtc = Now.AddDays(-1));
        var summary = await Reader().GetStateSummaryAsync(tenantId);
        Assert.Equal(SubscriptionStates.PastDueGrace, summary.State);
        Assert.True(summary.IsEntitled);
    }

    [Fact]
    public async Task ExpiredEpisode_ReadsExpired_NotNone()
    {
        var (tenantId, _) = await SeedAsync(SubscriptionStatus.Expired);
        var summary = await Reader().GetStateSummaryAsync(tenantId);
        Assert.Equal(SubscriptionStates.Expired, summary.State);
        Assert.False(summary.IsEntitled);
    }

    [Fact]
    public async Task FlagsAreScopedToTheEpisode_OtherTenantsPaymentDoesNotLeak()
    {
        var (tenantId, sub) = await SeedAsync(SubscriptionStatus.Pending);
        await AddInvoiceAsync(tenantId, sub.Id, InvoiceStatus.Paid, paid: 1000m);
        var (otherTenant, otherSub) = await SeedAsync(SubscriptionStatus.Pending);
        var otherInvoice = await AddInvoiceAsync(otherTenant, otherSub.Id);
        await AddPaymentAsync(otherTenant, otherInvoice.Id, ManualPaymentStatus.PendingReview);

        var summary = await Reader().GetStateSummaryAsync(tenantId);
        Assert.Equal(SubscriptionStates.PendingPayment, summary.State);
        Assert.False(summary.InvoiceOutstanding);
        Assert.False(summary.PaymentPendingReview);
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId) { var previous = Id; Id = tenantId; return new Restore(this, previous); }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable { public void Dispose() => tenant.Id = previous; }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
