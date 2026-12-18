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
/// B2/B3/B5 (2026-12-11 contract audit, owner-authorized fixes):
/// B2 mandatory features are real backend state with publish/assign
/// enforcement; B3 the trial-once zeroing is visible as trialAlreadyUsed;
/// B5 cancellation voids unpayable invoices, renewal respects a scheduled
/// cancellation and the latest episode, alerts resolve on payment, and the
/// entitlement summary agrees with the reader on inactive features.
/// </summary>
public sealed class SubscriptionB2B3B5Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly SubscriptionEntitlementReader _entitlements;
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionB2B3B5Tests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
        _entitlements = new SubscriptionEntitlementReader(_db, _time);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    // ---------------- B2: mandatory features ----------------

    [Fact]
    public async Task Mandatory_flag_round_trips_and_publish_requires_the_feature()
    {
        var feature = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.takeaway", "Online ordering", null, EntitlementType.Boolean, Mandatory: true)));
        Assert.True(feature.IsSuccess);
        Assert.True(feature.Value!.Mandatory);
        var listed = await _service.ListFeaturesAsync(1, 10);
        Assert.True(Assert.Single(listed.Items).Mandatory);

        // A draft may be incomplete while edited, but it cannot publish
        // without the mandatory feature switched on.
        var missing = await _service.CreatePlanAsync(PlanRequest("NOMAND", Array.Empty<EntitlementInput>()));
        Assert.True(missing.IsSuccess);
        var publishMissing = await _service.PublishAsync(missing.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.False(publishMissing.IsSuccess);
        Assert.Equal("subscription.mandatory_feature_missing", publishMissing.Failure!.Code);

        var switchedOff = await _service.CreatePlanAsync(PlanRequest("OFFMAND",
            new[] { new EntitlementInput("ordering.takeaway", false) }));
        Assert.True(switchedOff.IsSuccess);
        var publishOff = await _service.PublishAsync(switchedOff.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.False(publishOff.IsSuccess);
        Assert.Equal("subscription.mandatory_feature_missing", publishOff.Failure!.Code);

        var included = await _service.CreatePlanAsync(PlanRequest("WITHMAND",
            new[] { new EntitlementInput("ordering.takeaway", true) }));
        Assert.True(included.IsSuccess);
        Assert.True((await _service.PublishAsync(included.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime))).IsSuccess);
    }

    [Fact]
    public async Task Numeric_mandatory_feature_needs_a_limit_or_unlimited()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_branches", "Branch limit", null, EntitlementType.Numeric, "branches",
                UnlimitedAllowed: true, Mandatory: true)))).IsSuccess);

        var missing = await _service.CreatePlanAsync(PlanRequest("NUMLIMIT", Array.Empty<EntitlementInput>()));
        Assert.True(missing.IsSuccess);
        Assert.False((await _service.PublishAsync(missing.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime))).IsSuccess);

        // A stated limit of 0 grants nothing, so it does NOT satisfy the
        // mandate (feature/plan gap program, reversing the B2 reading).
        var zero = await _service.CreatePlanAsync(PlanRequest("NUMZERO",
            new[] { new EntitlementInput("store.max_branches", NumericValue: 0) }));
        Assert.True(zero.IsSuccess);
        var publishZero = await _service.PublishAsync(zero.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.False(publishZero.IsSuccess);
        Assert.Equal("subscription.mandatory_feature_missing", publishZero.Failure!.Code);

        var positive = await _service.CreatePlanAsync(PlanRequest("NUMPOS",
            new[] { new EntitlementInput("store.max_branches", NumericValue: 3) }));
        Assert.True(positive.IsSuccess);
        Assert.True((await _service.PublishAsync(positive.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime))).IsSuccess);
    }

    [Fact]
    public async Task Assignment_refuses_a_version_missing_a_mandatory_feature()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("LEGACY", trialDays: 0);
        Assert.True(plan.IsSuccess);
        // Simulate a mandatory feature this published version does not carry
        // (legacy/direct data; the transition guard normally prevents
        // reaching here with a live plan non-compliant — assignment is the
        // backstop).
        _db.Features.Add(new SubscriptionFeature
        {
            Key = "ordering.whatsapp", Name = "Loyalty", Type = EntitlementType.Boolean,
            PubliclyDisplayed = true, Active = true, Mandatory = true, CreatedAtUtc = _time.Now.UtcDateTime
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            Guid.NewGuid(), plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.False(assigned.IsSuccess);
        Assert.Equal("subscription.mandatory_feature_missing", assigned.Failure!.Code);

        _tenant.Id = Guid.NewGuid();
        var requested = await _service.RequestPlanAsync(
            new TenantPlanRequest(plan.Value.PublishedVersionId.Value, BillingCycle.Monthly, StartTrial: false));
        Assert.False(requested.IsSuccess);
        Assert.Equal("subscription.mandatory_feature_missing", requested.Failure!.Code);
    }

    [Fact]
    public async Task Turning_mandatory_on_is_blocked_until_live_plans_include_the_feature()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("LIVE", trialDays: 0);
        Assert.True(plan.IsSuccess);

        // A brand-new mandatory feature the live plan lacks: refused.
        var created = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.whatsapp", "Loyalty", null, EntitlementType.Boolean, Mandatory: true)));
        Assert.False(created.IsSuccess);
        Assert.Equal("subscription.feature_mandatory_blocked", created.Failure!.Code);

        // Same for flagging an existing feature the live plan lacks.
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.whatsapp", "Loyalty", null, EntitlementType.Boolean)))).IsSuccess);
        var flagged = await _service.UpdateFeatureAsync("ordering.whatsapp",
            new UpdateFeatureRequest("Loyalty", null, Mandatory: true));
        Assert.False(flagged.IsSuccess);
        Assert.Equal("subscription.feature_mandatory_blocked", flagged.Failure!.Code);

        // Add it to the plan, publish a new version, then flagging works —
        // and a mandatory feature then refuses deactivation.
        Assert.True((await _service.CreateNextDraftAsync(plan.Value!.Id)).IsSuccess);
        Assert.True((await _service.UpdateDraftAsync(plan.Value.Id, new UpdateDraftPlanRequest(
            "Plan LIVE", null, PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            new[]
            {
                new EntitlementInput("store.digital_menu", true),
                new EntitlementInput("store.max_employees_per_branch", NumericValue: 10),
                new EntitlementInput("ordering.whatsapp", true)
            }))).IsSuccess);
        Assert.True((await _service.PublishAsync(plan.Value.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime))).IsSuccess);
        var flaggedNow = await _service.UpdateFeatureAsync("ordering.whatsapp",
            new UpdateFeatureRequest("Loyalty", null, Mandatory: true));
        Assert.True(flaggedNow.IsSuccess);
        Assert.True(flaggedNow.Value!.Mandatory);

        var deactivated = await _service.SetFeatureActiveAsync("ordering.whatsapp", false);
        Assert.False(deactivated.IsSuccess);
        Assert.Equal("subscription.feature_mandatory", deactivated.Failure!.Code);
    }

    [Fact]
    public async Task An_override_cannot_switch_a_mandatory_feature_off()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.takeaway", "Online ordering", null, EntitlementType.Boolean, Mandatory: true)))).IsSuccess);
        var plan = await _service.CreatePlanAsync(PlanRequest("OVERRIDE",
            new[] { new EntitlementInput("ordering.takeaway", true) }));
        Assert.True(plan.IsSuccess);
        var published = await _service.PublishAsync(plan.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);

        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 5,
            Overrides: new[] { new EntitlementInput("ordering.takeaway", false) }));
        Assert.False(assigned.IsSuccess);
        Assert.Equal("subscription.invalid_override", assigned.Failure!.Code);
    }

    // ---------------- B3: trial-once visibility ----------------

    [Fact]
    public async Task Trial_already_used_explains_the_zeroed_second_trial()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("TRIALONCE", trialDays: 5);
        Assert.True(plan.IsSuccess);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;

        var first = await _service.RequestPlanAsync(
            new TenantPlanRequest(plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, StartTrial: true));
        Assert.True(first.IsSuccess);
        Assert.Equal(SubscriptionStatus.Trialing, first.Value!.Status);
        Assert.False(first.Value.TrialAlreadyUsed);

        Assert.True((await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: false))).IsSuccess);
        _time.Now = _time.Now.AddDays(1);

        // The plan still advertises 5 trial days, but the tenant already
        // consumed one: no trial, first bill straight away — and the DTO
        // now says why instead of zeroing silently.
        var second = await _service.RequestPlanAsync(
            new TenantPlanRequest(plan.Value.PublishedVersionId.Value, BillingCycle.Monthly, StartTrial: true));
        Assert.True(second.IsSuccess);
        Assert.Equal(SubscriptionStatus.Pending, second.Value!.Status);
        Assert.Null(second.Value.TrialEndsAtUtc);
        Assert.True(second.Value.TrialAlreadyUsed);

        var history = await _service.ListTenantSubscriptionHistoryAsync(1, 10);
        Assert.Equal(2, history.Items.Count);
        Assert.True(history.Items[0].TrialAlreadyUsed);
        Assert.False(history.Items[1].TrialAlreadyUsed);
    }

    // ---------------- B5: lifecycle truth ----------------

    [Fact]
    public async Task Cancelling_a_pending_subscription_voids_its_invoice()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("PENDCANCEL", trialDays: 0);
        Assert.True(plan.IsSuccess);
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.RequestPlanAsync(
            new TenantPlanRequest(plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, StartTrial: false));
        Assert.True(requested.IsSuccess);
        Assert.Equal(SubscriptionStatus.Pending, requested.Value!.Status);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(InvoiceStatus.Issued, invoice.Status);

        // Even with AtPeriodEnd (the default), a never-activated episode
        // cancels immediately and its invoice stops being money due.
        var cancelled = await _service.RequestCancellationAsync(new CancelSubscriptionRequest());
        Assert.True(cancelled.IsSuccess);
        Assert.Equal(SubscriptionStatus.Cancelled, cancelled.Value!.Status);

        var after = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(InvoiceStatus.Void, after.Status);
        Assert.Empty((await _service.ListDuePaymentsAsync(1, 10)).Items);

        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "REF-VOID", _time.Now.UtcDateTime, invoice.Total, null, "void-key"));
        Assert.False(payment.IsSuccess);
        Assert.Equal("subscription.invoice_settled", payment.Failure!.Code);
    }

    [Fact]
    public async Task Scheduled_cancellation_voids_the_renewal_invoice_and_bars_renewal()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("SCHEDCANCEL", trialDays: 0);
        Assert.True(plan.IsSuccess);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "schedcancel");

        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess);
        Assert.Equal(InvoiceStatus.Issued, renewal.Value!.Status);

        var cancelled = await _service.RequestCancellationAsync(new CancelSubscriptionRequest(AtPeriodEnd: true));
        Assert.True(cancelled.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, cancelled.Value!.Status);
        Assert.NotNull(cancelled.Value.CancelAtUtc);

        var invoices = (await _service.ListTenantInvoicesAsync(1, 10)).Items;
        Assert.Equal(InvoiceStatus.Void, invoices.Single(x => x.Id == renewal.Value.Id).Status);

        var renewAgain = await _service.RenewAsync();
        Assert.False(renewAgain.IsSuccess);
        Assert.Equal("subscription.cancellation_scheduled", renewAgain.Failure!.Code);
    }

    [Fact]
    public async Task Renewal_does_not_resurrect_an_older_episode_behind_a_cancelled_one()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("RESURRECT", trialDays: 0);
        Assert.True(plan.IsSuccess);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "resurrect");
        var older = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        older.Status = SubscriptionStatus.Expired;
        _db.Subscriptions.Add(new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = older.PlanId, PlanVersionId = older.PlanVersionId,
            Status = SubscriptionStatus.Cancelled, BillingCycle = older.BillingCycle,
            AgreedPrice = older.AgreedPrice, Currency = older.Currency, PlanNameSnapshot = older.PlanNameSnapshot,
            PlanVersionNumber = older.PlanVersionNumber, GracePeriodDays = older.GracePeriodDays,
            StartsAtUtc = older.StartsAtUtc.AddDays(1), CurrentPeriodStartsAtUtc = older.StartsAtUtc.AddDays(1),
            CurrentPeriodEndsAtUtc = older.CurrentPeriodEndsAtUtc!.Value.AddDays(1),
            CancelledAtUtc = older.StartsAtUtc.AddDays(2),
            CreatedBy = _actor, ConcurrencyStamp = Guid.NewGuid()
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        _tenant.Id = tenantId;
        _time.Now = _time.Now.AddDays(31);
        var renewal = await _service.RenewAsync();
        Assert.False(renewal.IsSuccess);
        Assert.Equal("subscription.not_found", renewal.Failure!.Code);
    }

    [Fact]
    public async Task Paying_the_invoice_resolves_its_portal_alerts()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ALERTPAY", trialDays: 0);
        Assert.True(plan.IsSuccess);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "alertpay");

        // MVP-15 inbox completeness: the initial activation itself left
        // PaymentApproved + PlanActive alerts unread. Clear the baseline
        // so the counts below measure only the renewal episode.
        _tenant.Id = tenantId;
        Assert.Equal(2, (await _service.GetUnreadAlertCountAsync()).Value);
        Assert.True((await _service.MarkAllAlertsReadAsync()).IsSuccess);
        Assert.Equal(0, (await _service.GetUnreadAlertCountAsync()).Value);

        _time.Now = _time.Now.AddDays(31); // period ended; sweep issues renewal + alert
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        _tenant.Id = tenantId;
        Assert.Equal(1, (await _service.GetUnreadAlertCountAsync()).Value);
        var renewal = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Purpose == "Renewal");

        await PayInvoiceAsync(renewal.Id, renewal.Total, "alertpay-renewal");

        // B5: the renewal's PaymentDue alert is resolved by payment. The
        // only unread rows left are MVP-15's new-information alerts for
        // this settlement (payment approved, plan active) — those are
        // staged after resolution precisely so they still reach the tenant.
        var dueAlert = await _db.TenantAlerts.IgnoreQueryFilters()
            .SingleAsync(x => x.InvoiceId == renewal.Id && x.Kind == SubscriptionAlertKind.PaymentDue);
        Assert.NotNull(dueAlert.ReadAtUtc);
        Assert.Equal(2, (await _service.GetUnreadAlertCountAsync()).Value);
        var unreadKinds = await _db.TenantAlerts.IgnoreQueryFilters()
            .Where(x => x.InvoiceId == renewal.Id && x.ReadAtUtc == null)
            .Select(x => x.Kind).ToListAsync();
        Assert.Equal(
            new[] { SubscriptionAlertKind.PaymentApproved, SubscriptionAlertKind.PlanActive }.OrderBy(x => x),
            unreadKinds.OrderBy(x => x));
    }

    [Fact]
    public async Task Summary_and_reader_agree_on_inactive_features()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("INACTIVEFEAT", trialDays: 0);
        Assert.True(plan.IsSuccess);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "inactivefeat");

        // An override on a feature that is then deactivated (direct row edit:
        // the service guard blocks deactivation while a published plan uses
        // the feature, but overrides/legacy rows can still reach this state).
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("storefront.customization", "Beta flag", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.SetOverridesAsync(tenantId,
            new[] { new EntitlementInput("storefront.customization", true) }, new ChangeSubscriptionRequest())).IsSuccess);
        var feature = await _db.Features.SingleAsync(x => x.Key == "storefront.customization");
        feature.Active = false;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var reader = await _entitlements.GetEntitlementAsync(tenantId, "storefront.customization");
        Assert.False(reader.Configured);
        _tenant.Id = tenantId;
        var current = await _service.GetCurrentAsync();
        Assert.True(current.IsSuccess);
        Assert.DoesNotContain(current.Value!.Entitlements, x => x.FeatureKey == "storefront.customization");
        // Active features still project as before.
        Assert.Contains(current.Value.Entitlements, x => x.FeatureKey == "store.digital_menu");
    }

    // ---------------- helpers ----------------

    private static CreatePlanRequest PlanRequest(string code, IReadOnlyList<EntitlementInput> entitlements)
        => new(code, $"Plan {code}", null, PlanVisibility.Public, 1, false,
            1000m, 10000m, "PKR", 0, 3, entitlements);

    private async Task ActivatePaidSubscriptionAsync(Guid tenantId, Guid planVersionId, string key)
    {
        _tenant.Id = tenantId;
        var requested = await _service.RequestPlanAsync(
            new TenantPlanRequest(planVersionId, BillingCycle.Monthly, StartTrial: false));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        await PayInvoiceAsync(invoice.Id, invoice.Total, key);
        var current = await _service.GetCurrentAsync();
        Assert.Equal(SubscriptionStatus.Active, current.Value!.Status);
    }

    private async Task PayInvoiceAsync(Guid invoiceId, decimal amount, string key)
    {
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoiceId, "BankTransfer", $"REF-{key}", _time.Now.UtcDateTime, amount, null, key));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
    }

    private async Task AddFeaturesAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_employees_per_branch", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
    }

    private async Task<SubscriptionResult<PlanDto>> CreatePublishedPlanAsync(string code, int trialDays)
    {
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null,
            PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", trialDays, 3,
            new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10) }));
        if (!created.IsSuccess) return created;
        return await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId) { var previous = Id; Id = tenantId; return new Restore(this, previous); }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
        {
            public void Dispose() => tenant.Id = previous;
        }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
