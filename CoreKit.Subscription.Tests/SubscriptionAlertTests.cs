using System.Security.Claims;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Subscription.Tests.Support;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// D-043: fixed-day billing cycles (30 / 365 days, rolling from the activation anchor)
/// and the lifecycle's owner payment alerts — payment-due at renewal issuance and
/// grace-ending inside the reminder lead window — with audit-log dedupe and
/// best-effort, post-commit delivery through a fake <see cref="ISubscriptionAlertSender"/>.
/// </summary>
public sealed class SubscriptionAlertTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly FakeAlertSender _sender = new();
    private readonly SubscriptionService _service;
    private readonly SubscriptionService _plainService;
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionAlertTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        accessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"));
        var checker = new FakeSubscriptionPermissionChecker(allowAll: true);
        _service = new SubscriptionService(_db, _tenant, accessor, _time, permissions: checker,
            options: new SubscriptionOptions { GraceReminderLeadDays = 2 }, alerts: _sender);
        // The same composition with NO sender registered: delivery is not wired, and
        // the sweep must behave exactly as it did before D-043.
        _plainService = new SubscriptionService(_db, _tenant, accessor, _time, permissions: checker);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Monthly_cycles_are_fixed_thirty_days_and_roll_from_the_anchor()
    {
        // D-043: a business starting on the 31st must not drift (calendar months would
        // renew Feb 28 → Mar 28 → Apr 28). Fixed 30-day cycles roll from the anchor:
        // Jan 31 → Mar 2 → Apr 1 → May 1, each period starting where the last ended.
        _time.Now = new DateTimeOffset(2027, 1, 31, 10, 0, 0, TimeSpan.Zero);
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("DRIFT", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, "drift");

        var current = await _service.GetCurrentAsync();
        Assert.Equal(new DateTime(2027, 3, 2, 10, 0, 0, DateTimeKind.Utc), current.Value!.CurrentPeriodEndsAtUtc);

        _time.Now = new DateTimeOffset(2027, 3, 2, 10, 0, 0, TimeSpan.Zero);
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var firstRenewal = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Purpose == "Renewal");
        Assert.Equal(new DateTime(2027, 3, 2, 10, 0, 0, DateTimeKind.Utc), firstRenewal.PeriodStartUtc);
        Assert.Equal(new DateTime(2027, 4, 1, 10, 0, 0, DateTimeKind.Utc), firstRenewal.PeriodEndUtc);
        await PayInvoiceAsync(firstRenewal.Id, firstRenewal.Total, "drift2");

        _time.Now = new DateTimeOffset(2027, 4, 1, 10, 0, 0, TimeSpan.Zero);
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var secondRenewal = await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.Purpose == "Renewal").OrderByDescending(x => x.PeriodStartUtc).FirstAsync();
        Assert.Equal(new DateTime(2027, 4, 1, 10, 0, 0, DateTimeKind.Utc), secondRenewal.PeriodStartUtc);
        Assert.Equal(new DateTime(2027, 5, 1, 10, 0, 0, DateTimeKind.Utc), secondRenewal.PeriodEndUtc);
    }

    [Fact]
    public async Task Annual_cycle_is_a_fixed_365_days()
    {
        // D-043: 365 fixed days — across the 2028 leap February that is Dec 2, where a
        // calendar year (AddYears) would land on Dec 3.
        _time.Now = new DateTimeOffset(2027, 12, 3, 10, 0, 0, TimeSpan.Zero);
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ANNUALCYCLE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, BillingCycle.Annual, "annual");

        var current = await _service.GetCurrentAsync();
        Assert.Equal(new DateTime(2028, 12, 2, 10, 0, 0, DateTimeKind.Utc), current.Value!.CurrentPeriodEndsAtUtc);
    }

    [Fact]
    public async Task Payment_due_alert_fires_once_for_the_renewal_invoice()
    {
        // D-043: the renewal sweep issues the invoice and lands the subscription in
        // grace; exactly one payment-due alert goes out for that invoice, however many
        // times the sweep runs afterwards (the audit entry is the dedupe record).
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ALERTDUE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, "alertdue");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero); // period end
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        var renewal = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Purpose == "Renewal");
        var alert = Assert.Single(_sender.Sent);
        Assert.Equal(SubscriptionAlertKind.PaymentDue, alert.Kind);
        Assert.Equal(tenantId, alert.TenantId);
        Assert.Equal(renewal.Number, alert.InvoiceNumber);
        Assert.Equal(1000m, alert.AmountDue);
        Assert.Equal("PKR", alert.Currency);
        Assert.Equal(new DateTime(2027, 1, 2, 10, 0, 0, DateTimeKind.Utc), alert.PeriodStartUtc);
        Assert.Equal(new DateTime(2027, 2, 1, 10, 0, 0, DateTimeKind.Utc), alert.PeriodEndUtc);
        Assert.Equal(new DateTime(2027, 1, 5, 10, 0, 0, DateTimeKind.Utc), alert.GraceEndsAtUtc);
        Assert.Equal(3, alert.DaysRemaining);

        Assert.Equal(0, await _service.ProcessDueAsync(50));
        Assert.Single(_sender.Sent);
        Assert.Equal(1, await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.Operation == "subscription.alert.payment_due"));
    }

    [Fact]
    public async Task Payment_due_alert_references_the_open_invoice_when_renewal_is_blocked()
    {
        // D-043: the renewal-blocked path issues no invoice of its own, but the
        // subscription is PastDue owing the renewal invoice RenewAsync issued earlier —
        // the alert references that invoice.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ALERTBLOCKED", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, "alertblocked");

        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess);
        Assert.True((await _service.SetPlanStatusAsync(plan.Value.Id, PlanStatus.Inactive)).IsSuccess);

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero); // period end
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.PastDue, row.Status);

        var alert = Assert.Single(_sender.Sent);
        Assert.Equal(SubscriptionAlertKind.PaymentDue, alert.Kind);
        Assert.Equal(renewal.Value!.Number, alert.InvoiceNumber);
        Assert.Equal(1000m, alert.AmountDue);
    }

    [Fact]
    public async Task Grace_ending_alert_waits_for_the_lead_window_and_fires_once_per_episode()
    {
        // D-043: with a 2-day lead, the grace-ending alert stays quiet while more than
        // the lead remains, fires the first sweep inside the window, and never repeats
        // for the same episode (keyed by subscription + grace end in the audit log).
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ALERTGRACE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, "alertgrace");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero); // period end; grace to Jan 5
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        Assert.Single(_sender.Sent); // the payment-due alert only

        _time.Now = new DateTimeOffset(2027, 1, 3, 9, 0, 0, TimeSpan.Zero); // 2 days 1 hour remain
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        Assert.DoesNotContain(_sender.Sent, x => x.Kind == SubscriptionAlertKind.GraceEnding);

        _time.Now = new DateTimeOffset(2027, 1, 3, 10, 0, 0, TimeSpan.Zero); // exactly the lead remains
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        var alert = Assert.Single(_sender.Sent, x => x.Kind == SubscriptionAlertKind.GraceEnding);
        Assert.Equal(tenantId, alert.TenantId);
        Assert.Equal(1000m, alert.AmountDue);
        Assert.Equal(new DateTime(2027, 1, 5, 10, 0, 0, DateTimeKind.Utc), alert.GraceEndsAtUtc);
        Assert.Equal(2, alert.DaysRemaining);

        _time.Now = new DateTimeOffset(2027, 1, 4, 10, 0, 0, TimeSpan.Zero); // still in the window
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        Assert.Single(_sender.Sent, x => x.Kind == SubscriptionAlertKind.GraceEnding);
        Assert.Equal(1, await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.Operation == "subscription.alert.grace_ending"));
    }

    [Fact]
    public async Task Paid_in_grace_subscription_gets_no_grace_ending_alert()
    {
        // D-043: settling the renewal invoice ends the episode (D-041 consume-once
        // territory) — the subscription is Active again, so the reminder scan, which
        // only looks at PastDue rows, never picks it up.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ALERTPAID", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, "alertpaid");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero); // period end → PastDue
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single(x => x.Status == InvoiceStatus.Issued);
        await PayInvoiceAsync(invoice.Id, invoice.Total, "alertpaid2");
        Assert.Equal(SubscriptionStatus.Active, (await _service.GetCurrentAsync()).Value!.Status);

        _time.Now = new DateTimeOffset(2027, 1, 4, 10, 0, 0, TimeSpan.Zero); // inside the would-be window
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        Assert.DoesNotContain(_sender.Sent, x => x.Kind == SubscriptionAlertKind.GraceEnding);
    }

    [Fact]
    public async Task Alert_send_failure_never_breaks_billing_and_the_grace_alert_retries()
    {
        // D-043: delivery is best-effort and post-commit. A throwing sender leaves the
        // sweep's billing outcome untouched and writes no dedupe entry — so the
        // grace-ending alert (re-derived every sweep) is delivered by a later sweep
        // once sending recovers, while the payment-due alert (collected only at the
        // renewal transition) is simply lost, as best-effort means.
        _sender.Fail = true;
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ALERTFAIL", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, "alertfail");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero); // period end
        Assert.True(await _service.ProcessDueAsync(50) > 0); // billing processed despite the failure
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.PastDue, row.Status);
        Assert.Empty(_sender.Sent);
        Assert.False(await _db.AuditLogs.IgnoreQueryFilters()
            .AnyAsync(x => x.Operation == "subscription.alert.payment_due"));

        _time.Now = new DateTimeOffset(2027, 1, 4, 10, 0, 0, TimeSpan.Zero); // inside the lead window
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        Assert.Empty(_sender.Sent);
        Assert.False(await _db.AuditLogs.IgnoreQueryFilters()
            .AnyAsync(x => x.Operation == "subscription.alert.grace_ending"));

        _sender.Fail = false;
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        var alert = Assert.Single(_sender.Sent);
        Assert.Equal(SubscriptionAlertKind.GraceEnding, alert.Kind);
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters()
            .AnyAsync(x => x.Operation == "subscription.alert.grace_ending"));
    }

    [Fact]
    public async Task Sweep_without_an_alert_sender_is_unchanged()
    {
        // D-043: with no ISubscriptionAlertSender registered (delivery not wired yet),
        // the lifecycle processes exactly as before and writes no alert records.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ALERTNONE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, "alertnone");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero); // period end
        Assert.True(await _plainService.ProcessDueAsync(50) > 0);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.PastDue, row.Status);
        Assert.Empty(_sender.Sent);
        Assert.False(await _db.AuditLogs.IgnoreQueryFilters()
            .AnyAsync(x => x.Operation.StartsWith("subscription.alert.")));
    }

    private async Task PayInvoiceAsync(Guid invoiceId, decimal total, string key)
    {
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoiceId,
            "BankTransfer", $"REF-{key}", _time.Now.UtcDateTime, total, null, $"key-{key}"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
    }

    private async Task ActivatePaidSubscriptionAsync(Guid tenantId, Guid planVersionId, BillingCycle cycle, string key)
    {
        _tenant.Id = tenantId;
        var requested = await _service.RequestPlanAsync(new TenantPlanRequest(planVersionId, cycle, StartTrial: false));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        await PayInvoiceAsync(invoice.Id, invoice.Total, key);
        var current = await _service.GetCurrentAsync();
        Assert.Equal(SubscriptionStatus.Active, current.Value!.Status);
    }

    private async Task AddFeaturesAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("staff_limit", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
    }

    private async Task<SubscriptionResult<PlanDto>> CreatePublishedPlanAsync(string code, int trialDays, decimal monthlyPrice = 1000m)
    {
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null, "Standard", PlanVisibility.Public,
            1, false, monthlyPrice, monthlyPrice * 10, "PKR", trialDays, 3,
            new[] { new EntitlementInput("digital_menu", true), new EntitlementInput("staff_limit", NumericValue: 10) }));
        if (!created.IsSuccess) return created;
        return await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
    }

    /// <summary>Records every alert it is asked to send, or fails every send while <see cref="Fail"/> is set.</summary>
    private sealed class FakeAlertSender : ISubscriptionAlertSender
    {
        public List<SubscriptionAlert> Sent { get; } = new();
        public bool Fail { get; set; }

        public Task SendAsync(SubscriptionAlert alert, CancellationToken ct = default)
        {
            if (Fail) throw new InvalidOperationException("Simulated alert send failure.");
            Sent.Add(alert);
            return Task.CompletedTask;
        }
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
