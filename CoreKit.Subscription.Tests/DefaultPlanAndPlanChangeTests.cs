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
/// D-175: default plan VERSION auto-assignment, merchant
/// self-selection retired, kitchen-board verdict, and the owner
/// extension plan-change policies (upgrade prorated difference,
/// current plan unrestricted while pending, downgrade scheduled
/// at renewal, cycle preserved, one pending change maximum).
/// </summary>
public sealed class DefaultPlanAndPlanChangeTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly SubscriptionEntitlementReader _reader;
    private readonly FakeUsage _usage = new();

    public DefaultPlanAndPlanChangeTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true),
            usage: _usage);
        _reader = new SubscriptionEntitlementReader(_db, _time);
    }

    private sealed class FakeUsage : ISubscriptionUsagePort
    {
        public int ActiveBranches = 1;
        public bool ReturnNull;
        public Task<SubscriptionUsageDto?> GetUsageAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<SubscriptionUsageDto?>(ReturnNull
                ? null
                : new SubscriptionUsageDto(ActiveBranches, false, false, false,
                    false, false, MaxEmployeesOnBranch: 0));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private async Task<(Guid PlanId, Guid VersionId)> PublishedPlanAsync(
        string code, decimal monthly, bool kitchen = false, int trialDays = 0,
        PlanVisibility visibility = PlanVisibility.Public, decimal branches = 3)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(
            code, $"Plan {code}", null, visibility, 1, false, monthly, monthly * 10,
            "PKR", trialDays, 3,
            PlanFixture.Complete(new[]
            {
                new EntitlementInput("store.digital_menu", true),
                new EntitlementInput(KnownEntitlementKeys.KitchenDisplay, kitchen),
                new EntitlementInput(KnownEntitlementKeys.StoreMaxBranches, NumericValue: branches),
            })));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        var published = await _service.PublishAsync(created.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Message);
        return (published.Value!.Id, published.Value.PublishedVersionId!.Value);
    }

    private async Task SetDefaultAsync(Guid planId, Guid versionId, string? token = null)
    {
        var set = await _service.SetDefaultPlanAsync(new SetDefaultPlanRequest(
            planId, "owner default", token, versionId));
        Assert.True(set.IsSuccess, set.Failure?.Message);
    }

    private async Task ActivateAsync(Guid tenantId, Guid versionId, string key)
    {
        _tenant.Id = tenantId;
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, versionId, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Message);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        if (invoice.Total > 0)
        {
            var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
                invoice.Id, "BankTransfer", $"REF-{key}", _time.Now.UtcDateTime,
                invoice.Total, null, key, SenderName: "Test Sender", SenderMobile: "03001234567"));
            Assert.True(payment.IsSuccess, payment.Failure?.Message);
            Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
                new VerifyManualPaymentRequest())).IsSuccess);
        }
        _db.ChangeTracker.Clear();
    }

    // ---------------- default version assignment ----------------

    [Fact]
    public async Task Assignment_pins_configured_version_even_after_newer_publishes()
    {
        var (planId, v1) = await PublishedPlanAsync("BASIC", 1000m);
        await SetDefaultAsync(planId, v1);
        // Publish v2 dearer; default must still pin v1 until re-pointed.
        Assert.True((await _service.CreateNextDraftAsync(planId)).IsSuccess);
        var updated = await _service.UpdateDraftAsync(planId, new UpdateDraftPlanRequest(
            "Plan BASIC", null, PlanVisibility.Public, 1, false, 1500m, 15000m,
            "PKR", 0, 3, PlanFixture.Complete(new[]
            {
                new EntitlementInput("store.digital_menu", true),
            })));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        var v2 = await _service.PublishAsync(planId, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(v2.IsSuccess, v2.Failure?.Message);

        var settings = await _service.GetDefaultPlanAsync();
        Assert.True(settings.IsSuccess);
        Assert.False(settings.Value!.Current!.IsCurrentVersion);
        Assert.Equal(v1, settings.Value.Current.VersionId);
        Assert.Equal(v2.Value!.PublishedVersionId, settings.Value.Current.LatestVersionId);
        Assert.Equal(2, settings.Value.Current.LatestVersionNumber);
        // FE reconciliation aliases + enum billingCycle convention.
        Assert.False(settings.Value.Current.IsCurrentPublishedVersion);
        Assert.Equal(v2.Value.PublishedVersionId,
            settings.Value.Current.CurrentPublishedVersionId);
        Assert.Equal(2, settings.Value.Current.CurrentPublishedVersionNumber);
        Assert.Equal(BillingCycle.Monthly, settings.Value.Current.BillingCycle);
        Assert.All(settings.Value.EligiblePlans,
            x => Assert.Equal(BillingCycle.Monthly, x.BillingCycle));

        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignDefaultPlanAsync(tenantId);
        Assert.Equal("assigned", assigned.AssignmentState);
        Assert.Equal("Pending", assigned.SubscriptionStatus);
        Assert.Equal(1000m, assigned.AmountDue);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(v1, row.PlanVersionId);
        Assert.Equal(1000m, row.AgreedPrice);
        Assert.Equal(BillingCycle.Monthly, row.BillingCycle);
    }

    [Fact]
    public async Task Missing_default_is_setup_pending_then_retry_heals()
    {
        var tenantId = Guid.NewGuid();
        var failed = await _service.AssignDefaultPlanAsync(tenantId);
        Assert.Equal("setup_pending", failed.AssignmentState);
        Assert.False(failed.SubscriptionStarted);
        Assert.Empty(await _db.Subscriptions.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ToListAsync());
        Assert.Empty(await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ToListAsync());
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
            x.TenantId == tenantId
            && x.Operation == "subscription.default_assignment_failed"));

        var (planId, versionId) = await PublishedPlanAsync("BASIC", 0m);
        await SetDefaultAsync(planId, versionId);
        _tenant.Id = tenantId;
        var healed = await _service.RetryDefaultAssignmentAsync();
        Assert.True(healed.IsSuccess, healed.Failure?.Message);
        Assert.Equal("assigned", healed.Value!.AssignmentState);
        Assert.Equal("Active", healed.Value.SubscriptionStatus);
        Assert.Equal(0m, healed.Value.AmountDue);
        // Idempotent: retry again, existing wins, still one episode.
        var again = await _service.RetryDefaultAssignmentAsync();
        Assert.Equal("existing", again.Value!.AssignmentState);
        Assert.Single(await _db.Subscriptions.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ToListAsync());
    }

    [Fact]
    public async Task Paid_default_trial_forced_zero_and_private_default_does_not_leak()
    {
        var (planId, versionId) = await PublishedPlanAsync(
            "SECRET", 2500m, trialDays: 14, visibility: PlanVisibility.Private);
        await SetDefaultAsync(planId, versionId);
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignDefaultPlanAsync(tenantId);
        Assert.Equal("Pending", assigned.SubscriptionStatus);
        Assert.Equal(2500m, assigned.AmountDue);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Null(row.TrialEndsAtUtc);
        Assert.Null(row.TrialStartedAtUtc);
        var publicPlans = await _service.ListPlansAsync(false, 1, 10);
        Assert.DoesNotContain(publicPlans.Items, x => x.Id == planId);
    }

    [Fact]
    public async Task Set_default_requires_reason_eligible_version_and_fresh_token()
    {
        var (planId, versionId) = await PublishedPlanAsync("BASIC", 1000m);
        var noReason = await _service.SetDefaultPlanAsync(
            new SetDefaultPlanRequest(planId, " ", null, versionId));
        Assert.False(noReason.IsSuccess);
        var wrongVersion = await _service.SetDefaultPlanAsync(
            new SetDefaultPlanRequest(planId, "r", null, Guid.NewGuid()));
        Assert.False(wrongVersion.IsSuccess);
        await SetDefaultAsync(planId, versionId);
        var stale = await _service.SetDefaultPlanAsync(new SetDefaultPlanRequest(
            planId, "again", Guid.NewGuid().ToString(), versionId));
        Assert.False(stale.IsSuccess);
        Assert.Equal("subscription.concurrency_conflict", stale.Failure!.Code);
        var settings = await _service.GetDefaultPlanAsync();
        var history = Assert.Single(settings.Value!.History);
        Assert.Null(history.OldPlanName);
        Assert.Equal(1, history.NewVersionNumber);
        // Pause of the current default is refused.
        var pause = await _service.SetPlanStatusAsync(planId, PlanStatus.Inactive);
        Assert.False(pause.IsSuccess);
        Assert.Equal("subscription.default_plan_in_use", pause.Failure!.Code);
    }

    [Fact]
    public async Task Merchant_self_selection_always_refused()
    {
        var (_, versionId) = await PublishedPlanAsync("BASIC", 1000m);
        _tenant.Id = Guid.NewGuid();
        var result = await _service.RequestPlanAsync(
            new TenantPlanRequest(versionId, BillingCycle.Monthly));
        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.plan_assigned_by_platform", result.Failure!.Code);
        Assert.Empty(await _db.Subscriptions.IgnoreQueryFilters().ToListAsync());
    }

    // ---------------- kitchen verdict ----------------

    [Fact]
    public async Task Kitchen_verdict_explicit_legacy_override_and_paused()
    {
        var (_, withKitchen) = await PublishedPlanAsync("PRO", 2000m, kitchen: true);
        var (_, withoutKitchen) = await PublishedPlanAsync("BASIC", 1000m, kitchen: false);

        var t1 = Guid.NewGuid();
        await ActivateAsync(t1, withKitchen, "k1");
        Assert.Equal("included", (await _reader.GetKitchenBoardAccessAsync(t1)).State);

        var t2 = Guid.NewGuid();
        await ActivateAsync(t2, withoutKitchen, "k2");
        Assert.Equal("not_included", (await _reader.GetKitchenBoardAccessAsync(t2)).State);

        // Legacy: pinned version with no explicit kitchen value.
        // Raw delete: published-version immutability guard would
        // refuse the EF path; legacy rows predate the key.
        // Quoted, schema-qualified on Postgres: unquoted identifiers
        // fold to lowercase there (42P01 in CI); SQLite has no schema.
        await _db.Database.ExecuteSqlRawAsync(
            _testDb.IsPostgres
                ? "DELETE FROM subscription.\"SUB_PlanEntitlements\" " +
                  "WHERE \"PlanVersionId\" = {0} AND \"FeatureKey\" = {1}"
                : "DELETE FROM \"SUB_PlanEntitlements\" " +
                  "WHERE \"PlanVersionId\" = {0} AND \"FeatureKey\" = {1}",
            withoutKitchen, KnownEntitlementKeys.KitchenDisplay);
        _db.ChangeTracker.Clear();
        Assert.Equal("legacy_included", (await _reader.GetKitchenBoardAccessAsync(t2)).State);

        // Explicit override wins over legacy.
        _tenant.Id = t2;
        var overridden = await _service.SetOverridesAsync(t2,
            new[] { new EntitlementInput(KnownEntitlementKeys.KitchenDisplay, false) },
            new ChangeSubscriptionRequest("no board"));
        Assert.True(overridden.IsSuccess, overridden.Failure?.Message);
        Assert.Equal("not_included", (await _reader.GetKitchenBoardAccessAsync(t2)).State);

        // No subscription / Pending = paused.
        Assert.Equal("paused",
            (await _reader.GetKitchenBoardAccessAsync(Guid.NewGuid())).State);
        var t3 = Guid.NewGuid();
        _tenant.Id = t3;
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            t3, withKitchen, BillingCycle.Monthly, TrialDays: 0))).IsSuccess);
        Assert.Equal("paused", (await _reader.GetKitchenBoardAccessAsync(t3)).State);
    }

    [Fact]
    public async Task Kitchen_feature_cannot_be_mandatory()
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("kitchen.display", "Kitchen board", null,
                EntitlementType.Boolean, Mandatory: true)));
        Assert.False(created.IsSuccess);
        Assert.Equal("subscription.feature_mandatory_not_allowed", created.Failure!.Code);
    }

    // ---------------- plan change policies ----------------

    [Fact]
    public async Task Upgrade_prorated_difference_current_plan_unrestricted_then_applies_preserving_renewal()
    {
        var (_, basic) = await PublishedPlanAsync("BASIC", 1000m, kitchen: false);
        var (_, pro) = await PublishedPlanAsync("PRO", 2000m, kitchen: true);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "up1");
        var before = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        var renewal = before.CurrentPeriodEndsAtUtc;

        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(PendingChangeKinds.Upgrade, change.Value!.PendingChangeKind);
        Assert.NotNull(change.Value.PendingChangeInvoiceId);
        // FE reconciliation fields on the pending-change payload.
        Assert.Equal("Upgrade", change.Value.PendingChangeDirection);
        Assert.Equal(2000m, change.Value.PendingChangePrice);
        Assert.False(change.Value.OperationsRestricted);
        Assert.Null(change.Value.RestrictionReason);
        // Calculation facts: full cycle left, difference due.
        Assert.Equal(1000m, change.Value.PendingChangeCurrentPrice);
        Assert.Equal(2000m, change.Value.PendingChangeNewPrice);
        Assert.Equal(30, change.Value.PendingChangeDaysLeft);
        Assert.Equal(30, change.Value.PendingChangeDaysInPeriod);
        Assert.Equal(1000m, change.Value.PendingChangeAmountDue);
        Assert.Equal(1000m, change.Value.PendingChangeAmountOutstanding);
        Assert.False(change.Value.PendingChangeAwaitingAdminAcceptance);
        Assert.Equal(renewal, change.Value.CurrentPeriodEndsAtUtc);
        Assert.Equal(basic, change.Value.PlanVersionId); // not yet applied

        var invoice = await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == change.Value.PendingChangeInvoiceId);
        Assert.Equal(1000m, invoice.Total); // prorated difference, not full price
        Assert.Equal("PlanChange", invoice.Purpose);
        Assert.Equal(renewal, invoice.PeriodEndUtc);

        // Not restricted: current (Basic) entitlements answer,
        // kitchen stays Basic's explicit off, operations entitled.
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
        Assert.Equal("not_included", (await _reader.GetKitchenBoardAccessAsync(tenantId)).State);
        var ops = await _service.GetOperationsEntitledAsync();
        Assert.True(ops.Value!.IsEntitled);
        Assert.Equal("entitled", ops.Value.ReasonCode);
        // Billing read preserved.
        Assert.True((await _service.ListTenantInvoicesAsync(1, 10)).Items.Count >= 2);

        // Second pending change refused.
        var second = await _service.RequestChangeAsync(
            new ChangePlanRequest(basic, BillingCycle.Monthly));
        Assert.False(second.IsSuccess);
        Assert.Equal("subscription.plan_change_pending", second.Failure!.Code);

        // Pay + verify: applies, restriction lifts, renewal preserved.
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "REF-up1-upgrade", _time.Now.UtcDateTime,
            invoice.Total, null, "up1-pay", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Message);
        // Awaiting verification: still Basic, still working.
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
        Assert.Equal("not_included", (await _reader.GetKitchenBoardAccessAsync(tenantId)).State);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        _db.ChangeTracker.Clear();
        var after = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(pro, after.PlanVersionId);
        Assert.Equal(2000m, after.AgreedPrice);
        Assert.Equal(renewal, after.CurrentPeriodEndsAtUtc);
        Assert.Null(after.PendingPlanVersionId);
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
        Assert.Equal("included", (await _reader.GetKitchenBoardAccessAsync(tenantId)).State);
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
            x.TenantId == tenantId && x.Operation == "subscription.plan_changed"
            && x.Reason != null && x.Reason.Contains("Upgrade took effect")));
    }

    [Fact]
    public async Task Upgrade_rejected_payment_never_applies_and_cancel_voids_bill()
    {
        var (_, basic) = await PublishedPlanAsync("BASIC", 1000m);
        var (_, pro) = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "up2");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        var invoiceId = change.Value!.PendingChangeInvoiceId!.Value;
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoiceId, "BankTransfer", "REF-up2-upgrade", _time.Now.UtcDateTime,
            1000m, null, "up2-pay", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Message);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, false,
            new VerifyManualPaymentRequest("wrong reference"))).IsSuccess);
        _db.ChangeTracker.Clear();
        var row = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(basic, row.PlanVersionId);
        Assert.Equal(PendingChangeKinds.Upgrade, row.PendingChangeKind);
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
        // Cancel now: invoice voided, current plan untouched.
        var cancelled = await _service.CancelPendingPlanChangeAsync();
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Message);
        _db.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Void, (await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == invoiceId)).Status);
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
    }

    [Fact]
    public async Task Downgrade_scheduled_current_until_renewal_then_snapshot_applies()
    {
        var (_, pro) = await PublishedPlanAsync("PRO", 2000m, kitchen: true);
        var (_, basic) = await PublishedPlanAsync("BASIC", 1000m, kitchen: false);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, pro, "down1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(basic, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(PendingChangeKinds.Downgrade, change.Value!.PendingChangeKind);
        Assert.NotNull(change.Value.PendingChangeAtUtc);
        Assert.Null(change.Value.PendingChangeInvoiceId);
        Assert.Equal("Downgrade", change.Value.PendingChangeDirection);
        Assert.Equal(1000m, change.Value.PendingChangePrice);
        Assert.False(change.Value.OperationsRestricted);
        Assert.Null(change.Value.RestrictionReason);
        // Current entitlements until renewal; no restriction.
        Assert.Equal("included", (await _reader.GetKitchenBoardAccessAsync(tenantId)).State);
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
        // Next invoice priced at target snapshot.
        var renewalInvoice = await _service.RenewAsync();
        Assert.True(renewalInvoice.IsSuccess, renewalInvoice.Failure?.Message);
        Assert.Equal(1000m, renewalInvoice.Value!.Total);
        // Sweep past renewal applies the snapshot.
        _time.Now = _time.Now.AddDays(31);
        await _service.ProcessDueAsync(50);
        _db.ChangeTracker.Clear();
        var after = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(basic, after.PlanVersionId);
        Assert.Equal(1000m, after.AgreedPrice);
        Assert.Null(after.PendingPlanVersionId);
    }

    [Fact]
    public async Task Cycle_change_rejected_and_change_before_first_payment_plain()
    {
        var (_, basic) = await PublishedPlanAsync("BASIC", 1000m);
        var (_, pro) = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "cyc1");
        _tenant.Id = tenantId;
        var cycle = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Annual));
        Assert.False(cycle.IsSuccess);
        Assert.Equal("subscription.cycle_change_not_allowed", cycle.Failure!.Code);

        var pendingTenant = Guid.NewGuid();
        _tenant.Id = pendingTenant;
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            pendingTenant, basic, BillingCycle.Monthly, TrialDays: 0))).IsSuccess);
        var early = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.False(early.IsSuccess);
        Assert.Contains("Pay the first bill first", early.Failure!.Message);
        Assert.Contains("contact support", early.Failure.Message);
    }

    // ---------------- fix cycle 1 (independent review P1/P2) ----------------

    [Fact]
    public async Task Cancel_upgrade_voids_its_bill_and_future_renewal_was_superseded()
    {
        var (_, basic) = await PublishedPlanAsync("BASIC", 1000m);
        var (_, pro) = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "p11");
        var row = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        // A pre-existing open PlanChange renewal bill, issued before
        // the upgrade was ever requested (P1-1: cancelling the
        // upgrade used to void this unrelated bill too).
        var preexisting = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = tenantId, SubscriptionId = row.Id,
            Number = "INV-PREEXISTING", OperationKey = $"preexisting:{row.Id:N}",
            Purpose = "PlanChange",
            IssuedAtUtc = _time.Now.UtcDateTime.AddDays(-2),
            DueAtUtc = row.CurrentPeriodEndsAtUtc!.Value,
            PeriodStartUtc = row.CurrentPeriodEndsAtUtc.Value,
            PeriodEndUtc = row.CurrentPeriodEndsAtUtc.Value.AddDays(30),
            Currency = "PKR", Subtotal = 1000m, Total = 1000m, Paid = 0m,
            Status = InvoiceStatus.Issued,
        };
        _db.Invoices.Add(preexisting);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        var upgradeInvoiceId = change.Value!.PendingChangeInvoiceId!.Value;

        var cancelled = await _service.CancelPendingPlanChangeAsync();
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Message);
        _db.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Void, (await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == upgradeInvoiceId)).Status);
        // The future-period bill was superseded at upgrade
        // request (priced from the old plan beside the change it
        // would undercharge); renewal reissues at the right price.
        var survivor = await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == preexisting.Id);
        Assert.Equal(InvoiceStatus.Void, survivor.Status);
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
    }

    [Fact]
    public async Task Pending_change_target_plan_cannot_be_paused_or_archived()
    {
        var (basicPlan, basic) = await PublishedPlanAsync("BASIC", 1000m);
        var (proPlan, pro) = await PublishedPlanAsync("PRO", 2000m);

        // Upgrade target.
        var upTenant = Guid.NewGuid();
        await ActivateAsync(upTenant, basic, "p12a");
        _tenant.Id = upTenant;
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);
        foreach (var status in new[] { PlanStatus.Inactive, PlanStatus.Archived })
        {
            var refused = await _service.SetPlanStatusAsync(proPlan, status);
            Assert.False(refused.IsSuccess);
            Assert.Equal("subscription.plan_pending_change_target", refused.Failure!.Code);
        }
        Assert.True((await _service.CancelPendingPlanChangeAsync()).IsSuccess);

        // Scheduled-downgrade target.
        var downTenant = Guid.NewGuid();
        await ActivateAsync(downTenant, pro, "p12b");
        _tenant.Id = downTenant;
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(basic, BillingCycle.Monthly))).IsSuccess);
        foreach (var status in new[] { PlanStatus.Inactive, PlanStatus.Archived })
        {
            var refused = await _service.SetPlanStatusAsync(basicPlan, status);
            Assert.False(refused.IsSuccess);
            Assert.Equal("subscription.plan_pending_change_target", refused.Failure!.Code);
        }
    }

    [Fact]
    public async Task Verified_upgrade_converts_to_held_credit_when_target_archived_despite_guard()
    {
        var (_, basic) = await PublishedPlanAsync("BASIC", 1000m);
        var (proPlan, pro) = await PublishedPlanAsync("PRO", 2000m, kitchen: true);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "p12c");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        var invoiceId = change.Value!.PendingChangeInvoiceId!.Value;
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));

        // Archive lands despite the guard (legacy row / direct data /
        // race): flip the stored status behind the service's back.
        var plan = await _db.Plans.SingleAsync(x => x.Id == proPlan);
        plan.Status = PlanStatus.Archived;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoiceId, "BankTransfer", "REF-p12c-upgrade", _time.Now.UtcDateTime,
            2000m, null, "p12c-pay", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Message);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        _db.ChangeTracker.Clear();

        // Never stranded: still on Basic, pending cleared,
        // bill voided at Paid 0.
        var row = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(basic, row.PlanVersionId);
        Assert.Null(row.PendingPlanVersionId);
        Assert.Null(row.PendingChangeKind);
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
        var invoice = await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == invoiceId);
        Assert.Equal(InvoiceStatus.Void, invoice.Status);
        Assert.Equal(0m, invoice.Paid);
        // The verified 2000 (1000 difference + 1000 overpay) is
        // held credit sourced to the payment.
        var credit = await _db.MoneyCorrections.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId
                && x.Kind == MoneyCorrectionKind.OverpaymentCredit)
            .ToListAsync();
        Assert.Equal(2000m, credit.Sum(x => x.Amount));
        Assert.All(credit, x => Assert.Equal(payment.Value.Id, x.PaymentId));
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
            x.TenantId == tenantId
            && x.Operation == "subscription.plan_change_cancelled"
            && x.Reason != null && x.Reason.Contains("held as tenant credit")));
        // And the credit is spendable: the next renewal bill is
        // settled from it.
        _tenant.Id = tenantId;
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Message);
        Assert.Equal(1000m, renewal.Value!.Total);
        Assert.Equal(1000m, renewal.Value.Paid);
        Assert.Equal(InvoiceStatus.Paid, renewal.Value.Status);
    }

    [Fact]
    public async Task Onboarding_heal_never_rejoins_ended_episode_explicit_retry_does()
    {
        var (planId, versionId) = await PublishedPlanAsync("BASIC", 0m);
        await SetDefaultAsync(planId, versionId);

        foreach (var endedStatus in new[]
                 { SubscriptionStatus.Cancelled, SubscriptionStatus.Expired })
        {
            var tenantId = Guid.NewGuid();
            var assigned = await _service.AssignDefaultPlanAsync(tenantId);
            Assert.Equal("assigned", assigned.AssignmentState);
            var row = await _db.Subscriptions.IgnoreQueryFilters()
                .SingleAsync(x => x.TenantId == tenantId);
            row.Status = endedStatus;
            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();

            // Business-creation re-run (AlreadyExisted heal): no rejoin.
            var heal = await _service.AssignDefaultPlanAsync(tenantId);
            Assert.Equal("setup_pending", heal.AssignmentState);
            Assert.False(heal.SubscriptionStarted);
            Assert.Equal(endedStatus.ToString(), heal.SubscriptionStatus);
            Assert.Single(await _db.Subscriptions.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId).ToListAsync());

            // The explicit retry is the rejoin.
            _tenant.Id = tenantId;
            var rejoined = await _service.RetryDefaultAssignmentAsync();
            Assert.True(rejoined.IsSuccess, rejoined.Failure?.Message);
            Assert.Equal("assigned", rejoined.Value!.AssignmentState);
            Assert.Equal(2, await _db.Subscriptions.IgnoreQueryFilters()
                .CountAsync(x => x.TenantId == tenantId));
        }
    }

    [Fact]
    public async Task Dearer_but_smaller_upgrade_warns_over_limit_and_unknown_usage_never_says_try_again()
    {
        var (_, bigCheap) = await PublishedPlanAsync("BIG", 1000m, branches: 5);
        var (_, smallDear) = await PublishedPlanAsync("SMALL", 2000m, branches: 1);
        var (_, bigDear) = await PublishedPlanAsync("BIGPRO", 3000m, branches: 5);
        _usage.ActiveBranches = 3;

        // Price up, branch limit down: still an upgrade, still warns.
        var upTenant = Guid.NewGuid();
        await ActivateAsync(upTenant, bigCheap, "warn1");
        _tenant.Id = upTenant;
        var upgrade = await _service.RequestChangeAsync(
            new ChangePlanRequest(smallDear, BillingCycle.Monthly));
        Assert.True(upgrade.IsSuccess, upgrade.Failure?.Message);
        Assert.Equal(PendingChangeKinds.Upgrade, upgrade.Value!.PendingChangeKind);
        var upgradeWarnings = string.Join(" ", upgrade.Value.PlanChangeWarnings ?? []);
        Assert.Contains("when the upgrade takes effect", upgradeWarnings);
        Assert.Contains("3 active branch", upgradeWarnings);
        Assert.DoesNotContain("try again", upgradeWarnings);

        // Usage cannot be checked: the scheduled downgrade still
        // schedules, and its warning never says try again.
        _usage.ReturnNull = true;
        var downTenant = Guid.NewGuid();
        await ActivateAsync(downTenant, bigDear, "warn2");
        _tenant.Id = downTenant;
        var downgrade = await _service.RequestChangeAsync(
            new ChangePlanRequest(smallDear, BillingCycle.Monthly));
        Assert.True(downgrade.IsSuccess, downgrade.Failure?.Message);
        Assert.Equal(PendingChangeKinds.Downgrade, downgrade.Value!.PendingChangeKind);
        var downgradeWarnings = string.Join(" ", downgrade.Value.PlanChangeWarnings ?? []);
        Assert.Contains("could not be checked", downgradeWarnings);
        Assert.DoesNotContain("try again", downgradeWarnings);
    }

    [Fact]
    public async Task Downgrade_snapshot_price_beats_agreement_at_lifecycle_renewal()
    {
        var (planId, v1) = await PublishedPlanAsync("BASIC", 2000m);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        // Explicit KeepAgreedPrice agreement at 1500 on this plan.
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, v1, BillingCycle.Monthly, TrialDays: 0, AgreedPrice: 1500m,
            AgreementTerms: "Agreed 1500 while on this plan.",
            AgreementRenewalBehaviour: AgreementRenewalBehaviour.KeepAgreedPrice));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Message);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "REF-agree1", _time.Now.UtcDateTime,
            invoice.Total, null, "agree1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Message);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        _db.ChangeTracker.Clear();

        // Same plan, cheaper v2: a scheduled downgrade to the v2
        // snapshot (1000) — the agreement (1500, same plan id) must
        // not override the snapshot at renewal.
        Assert.True((await _service.CreateNextDraftAsync(planId)).IsSuccess);
        var updated = await _service.UpdateDraftAsync(planId, new UpdateDraftPlanRequest(
            "Plan BASIC", null, PlanVisibility.Public, 1, false, 1000m, 10000m,
            "PKR", 0, 3, PlanFixture.Complete(new[]
            {
                new EntitlementInput("store.digital_menu", true),
                new EntitlementInput(KnownEntitlementKeys.StoreMaxBranches, NumericValue: 3),
            })));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        var v2 = await _service.PublishAsync(planId,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(v2.IsSuccess, v2.Failure?.Message);

        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(new ChangePlanRequest(
            v2.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(PendingChangeKinds.Downgrade, change.Value!.PendingChangeKind);

        _time.Now = _time.Now.AddDays(31);
        await _service.ProcessDueAsync(50);
        _db.ChangeTracker.Clear();
        var after = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(v2.Value.PublishedVersionId, after.PlanVersionId);
        Assert.Equal(1000m, after.AgreedPrice);
    }

    // ---------------- tenant-UI audit mismatches ----------------

    [Fact]
    public async Task Renewal_expires_unpaid_pending_upgrade_and_bills_current_plan()
    {
        var (_, basic) = await PublishedPlanAsync("BASIC", 1000m);
        var (_, pro) = await PublishedPlanAsync("PRO", 2000m, kitchen: true);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "roll1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        var upgradeInvoiceId = change.Value!.PendingChangeInvoiceId!.Value;

        // Renewal rolls while the upgrade difference is unpaid:
        // the pending upgrade expires, its bill voids, renewal
        // bills the current (Basic) plan, Basic keeps working.
        _time.Now = _time.Now.AddDays(31);
        await _service.ProcessDueAsync(50);
        _db.ChangeTracker.Clear();
        var rolled = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(basic, rolled.PlanVersionId);
        Assert.Null(rolled.PendingPlanVersionId);
        Assert.Null(rolled.PendingChangeKind);
        Assert.Equal(InvoiceStatus.Void, (await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == upgradeInvoiceId)).Status);
        var renewalBill = await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.SubscriptionId == rolled.Id && x.Purpose == "Renewal")
            .SingleAsync();
        Assert.Equal(1000m, renewalBill.Total);
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
            x.TenantId == tenantId
            && x.Operation == "subscription.plan_change_expired"));
        // PastDue inside grace: Basic entitlements still answer.
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
        _tenant.Id = tenantId;
        var ops = await _service.GetOperationsEntitledAsync();
        Assert.True(ops.Value!.IsEntitled);

        // The expired upgrade bill can no longer be paid.
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            upgradeInvoiceId, "BankTransfer", "REF-roll1-upgrade",
            _time.Now.UtcDateTime, 1000m, null, "roll1-pay", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.False(payment.IsSuccess);
        Assert.Equal("subscription.invoice_settled", payment.Failure!.Code);
    }

    [Fact]
    public async Task Platform_assign_omitting_trial_days_grants_no_trial_explicit_trial_honoured()
    {
        var (_, versionId) = await PublishedPlanAsync("BASIC", 1000m, trialDays: 14);

        var omittedTenant = Guid.NewGuid();
        _tenant.Id = omittedTenant;
        var omitted = await _service.AssignAsync(new AssignSubscriptionRequest(
            omittedTenant, versionId, BillingCycle.Monthly));
        Assert.True(omitted.IsSuccess, omitted.Failure?.Message);
        Assert.Equal(SubscriptionStatus.Pending, omitted.Value!.Status);
        Assert.Null(omitted.Value.TrialEndsAtUtc);
        _db.ChangeTracker.Clear();
        var omittedRow = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == omittedTenant);
        Assert.Null(omittedRow.TrialStartedAtUtc);

        var explicitTenant = Guid.NewGuid();
        _tenant.Id = explicitTenant;
        var explicitTrial = await _service.AssignAsync(new AssignSubscriptionRequest(
            explicitTenant, versionId, BillingCycle.Monthly, TrialDays: 7));
        Assert.True(explicitTrial.IsSuccess, explicitTrial.Failure?.Message);
        Assert.Equal(SubscriptionStatus.Trialing, explicitTrial.Value!.Status);
        Assert.NotNull(explicitTrial.Value.TrialEndsAtUtc);
    }

    [Fact]
    public async Task Verify_and_cash_and_agreement_replays_are_idempotent()
    {
        var (_, basic) = await PublishedPlanAsync("BASIC", 1000m);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, basic, BillingCycle.Monthly, TrialDays: 0))).IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "REF-idem1", _time.Now.UtcDateTime,
            invoice.Total, null, "idem1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Message);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        _db.ChangeTracker.Clear();
        var auditsAfterFirst = await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.TenantId == tenantId);
        // Same decision replayed: success, no re-settlement/audit.
        var replay = await _service.VerifyPaymentAsync(payment.Value.Id, true,
            new VerifyManualPaymentRequest());
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Equal(payment.Value.Id, replay.Value!.Id);
        _db.ChangeTracker.Clear();
        Assert.Equal(auditsAfterFirst, await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.TenantId == tenantId));
        Assert.Equal(1000m, (await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == invoice.Id)).Paid);
        // Opposite decision still conflicts.
        var opposite = await _service.VerifyPaymentAsync(payment.Value.Id, false,
            new VerifyManualPaymentRequest("changed my mind"));
        Assert.False(opposite.IsSuccess);
        Assert.Equal("subscription.payment_reviewed", opposite.Failure!.Code);

        // Exact-full cash recording replayed returns the same payment.
        var cashTenant = Guid.NewGuid();
        _tenant.Id = cashTenant;
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            cashTenant, basic, BillingCycle.Monthly, TrialDays: 0))).IsSuccess);
        var cashInvoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var cash = await _service.RecordCashPaymentAsync(cashTenant,
            new RecordCashPaymentRequest(cashInvoice.Id, cashInvoice.Total, "cash"));
        Assert.True(cash.IsSuccess, cash.Failure?.Message);
        var cashReplay = await _service.RecordCashPaymentAsync(cashTenant,
            new RecordCashPaymentRequest(cashInvoice.Id, cashInvoice.Total, "cash"));
        Assert.True(cashReplay.IsSuccess, cashReplay.Failure?.Message);
        Assert.Equal(cash.Value!.Id, cashReplay.Value!.Id);
        _db.ChangeTracker.Clear();
        Assert.Single(await _db.Payments.IgnoreQueryFilters()
            .Where(x => x.TenantId == cashTenant).ToListAsync());

        // Identical agreement re-recorded: same record, no supersede.
        var agreementRequest = new RecordAgreementRequest(
            900m, "Agreed 900.", "owner deal");
        var agreement = await _service.RecordAgreementAsync(tenantId, agreementRequest);
        Assert.True(agreement.IsSuccess, agreement.Failure?.Message);
        var agreementReplay = await _service.RecordAgreementAsync(tenantId, agreementRequest);
        Assert.True(agreementReplay.IsSuccess, agreementReplay.Failure?.Message);
        Assert.Equal(agreement.Value!.Id, agreementReplay.Value!.Id);
        _db.ChangeTracker.Clear();
        Assert.Single(await _db.Agreements.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ToListAsync());
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id; Id = tenantId;
            return new Restore(this, previous);
        }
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
