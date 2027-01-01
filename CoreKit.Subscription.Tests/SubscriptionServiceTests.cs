using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Subscription.Tests.Support;

namespace CoreKit.Subscription.Tests;

public sealed class SubscriptionServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly SubscriptionEntitlementReader _entitlements;
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionServiceTests()
    {
        _connection.Open();
        // The context gets the same TestTenant the service uses, so the tenant query filters
        // (D-030) follow the tenant each test sets — exactly as DI wires ICurrentTenant in the host.
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        var accessor = new TestHttpContextAccessor(_actor);
        // The harness actor is a fully privileged operator: since the service-layer guard
        // (D-030), an actor-driven call without a checker fails closed, so the harness passes
        // an allow-all checker. Denial behaviour is covered in SubscriptionIsolationAndGuardTests.
        _service = new SubscriptionService(_db, _tenant, accessor, _time, permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
        _entitlements = new SubscriptionEntitlementReader(_db, _time);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Published_plan_versions_are_immutable_and_new_versions_preserve_history()
    {
        await AddFeaturesAsync();
        var created = await CreatePublishedPlanAsync("STARTER", trialDays: 5);
        Assert.True(created.IsSuccess);
        var planId = created.Value!.Id;
        var v1 = created.Value.PublishedVersionId!.Value;

        var draft = await _service.CreateNextDraftAsync(planId);
        Assert.True(draft.IsSuccess);
        Assert.Equal(2, draft.Value!.DraftVersion!.VersionNumber);
        var updated = await _service.UpdateDraftAsync(planId, DraftRequest(price: 1500));
        Assert.True(updated.IsSuccess);
        Assert.Equal(1500m, updated.Value!.DraftVersion!.MonthlyPrice);
        var publicPlans = await _service.ListPlansAsync(false, 1, 10);
        Assert.All(publicPlans.Items, x => Assert.Null(x.DraftVersion));
        var adminPlans = await _service.ListPlansAsync(true, 1, 10);
        Assert.Contains(adminPlans.Items, x => x.Id == planId && x.DraftVersion?.VersionNumber == 2);
        var published = await _service.PublishAsync(planId, new PublishPlanRequest(_time.Now.AddMinutes(1).UtcDateTime));

        Assert.True(published.IsSuccess);
        Assert.Equal(v1, await _db.PlanVersions.Where(x => x.VersionNumber == 1).Select(x => x.Id).SingleAsync());
        Assert.Equal(1000m, await _db.PlanVersions.Where(x => x.Id == v1).Select(x => x.MonthlyPrice).SingleAsync());
        Assert.Equal(1500m, published.Value!.MonthlyPrice);
        var versions = await _service.ListPlanVersionsAsync(planId);
        Assert.Equal(new[] { 2, 1 }, versions.Select(x => x.VersionNumber));
        Assert.All(versions, x => Assert.Equal(PlanStatus.Published, x.Status));
    }

    [Fact]
    public async Task Public_plan_listing_does_not_advertise_a_future_dated_version()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("SCHEDULED", trialDays: 0);
        Assert.True(plan.IsSuccess);
        var planId = plan.Value!.Id;
        var v1 = plan.Value.PublishedVersionId!.Value;

        var draft = await _service.CreateNextDraftAsync(planId);
        Assert.True(draft.IsSuccess);
        var updated = await _service.UpdateDraftAsync(planId, DraftRequest(price: 1500));
        Assert.True(updated.IsSuccess);
        // Publishes v2 effective in 7 days: the purchase path already refuses it
        // until then, so the public listing must not advertise it as current.
        var future = await _service.PublishAsync(planId, new PublishPlanRequest(_time.Now.AddDays(7).UtcDateTime));
        Assert.True(future.IsSuccess);

        var publicPlans = await _service.ListPlansAsync(false, 1, 10);
        var listed = Assert.Single(publicPlans.Items, x => x.Id == planId);
        Assert.Equal(v1, listed.PublishedVersionId);
        Assert.Equal(1000m, listed.MonthlyPrice);

        // Once effective, the public listing switches to v2 like the purchase path.
        _time.Now = _time.Now.AddDays(7);
        publicPlans = await _service.ListPlansAsync(false, 1, 10);
        listed = Assert.Single(publicPlans.Items, x => x.Id == planId);
        Assert.Equal(future.Value!.PublishedVersionId, listed.PublishedVersionId);
    }

    // D-058 (ARCH-3): GetCurrentPlanVersionAsync is the single source of the
    // effective-version resolution rule that onboarding's trial auto-start used
    // to re-derive by hand. The cases below are exactly the ones the duplicated
    // copy distinguished: newest published version wins once effective; a
    // future-dated newest version does NOT shadow the currently effective one
    // (F-05); a plan that is no longer Published — and an unknown plan — have
    // no current version.
    [Fact]
    public async Task Current_plan_version_is_the_newest_effective_published_version()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CURRENT", trialDays: 0);
        Assert.True(plan.IsSuccess);
        var planId = plan.Value!.Id;
        var v1 = plan.Value.PublishedVersionId!.Value;

        var current = await _service.GetCurrentPlanVersionAsync(planId);
        Assert.NotNull(current);
        Assert.Equal(v1, current!.Id);
        Assert.Equal(1, current.VersionNumber);

        // Publish v2 future-dated: v1 stays current until v2 takes effect.
        var draft = await _service.CreateNextDraftAsync(planId);
        Assert.True(draft.IsSuccess);
        var future = await _service.PublishAsync(planId, new PublishPlanRequest(_time.Now.AddDays(7).UtcDateTime));
        Assert.True(future.IsSuccess);
        current = await _service.GetCurrentPlanVersionAsync(planId);
        Assert.NotNull(current);
        Assert.Equal(v1, current!.Id);

        // At v2's effective moment, v2 becomes current.
        _time.Now = _time.Now.AddDays(7);
        current = await _service.GetCurrentPlanVersionAsync(planId);
        Assert.NotNull(current);
        Assert.Equal(2, current!.VersionNumber);
        Assert.Equal(future.Value!.PublishedVersionId!.Value, current.Id);

        // A deactivated plan has no current version; neither does an unknown id.
        var deactivated = await _service.SetPlanStatusAsync(planId, PlanStatus.Inactive);
        Assert.True(deactivated.IsSuccess);
        Assert.Null(await _service.GetCurrentPlanVersionAsync(planId));
        Assert.Null(await _service.GetCurrentPlanVersionAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Tenant_trial_resolves_features_and_limit_then_expiry_fails_closed()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("TRIAL", trialDays: 2);
        _tenant.Id = Guid.NewGuid();

        // MVP-18: trial is opt-in (StartTrial defaults false, D-146F) —
        // trial tests request it explicitly, including the second requests
        // in the trial-once tests below, so "no second trial" proves the
        // trial-once rule rather than passing trivially from the default.
        var result = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 2));

        Assert.True(result.IsSuccess);
        Assert.Equal(SubscriptionStatus.Trialing, result.Value!.Status);
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "store.digital_menu"));
        Assert.Equal(10m, await _entitlements.GetNumericLimitAsync(_tenant.Id.Value, "store.max_employees_per_branch"));
        _time.Now = _time.Now.AddDays(2);
        Assert.Equal(SubscriptionStatus.PastDue, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "store.digital_menu"));
        _time.Now = _time.Now.AddDays(3);
        Assert.False(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "store.digital_menu"));
    }

    [Fact]
    public async Task Manual_payment_requires_admin_verification_to_activate_and_settle_invoice()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("PAID", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = await _service.ListTenantInvoicesAsync(1, 10);
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Items.Single().Id,
            "BankTransfer", "TXN-001", _time.Now.UtcDateTime, 1000m, "Paid", "request-1", SenderName: "Test Sender", SenderMobile: "03001234567"));

        Assert.True(requested.IsSuccess);
        Assert.True(submitted.IsSuccess);
        Assert.Equal(ManualPaymentStatus.PendingReview, submitted.Value!.Status);
        Assert.False(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "store.digital_menu"));

        var verified = await _service.VerifyPaymentAsync(submitted.Value.Id, approve: true, new VerifyManualPaymentRequest("checked"));
        Assert.True(verified.IsSuccess);
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "store.digital_menu"));
        var paidInvoice = await _service.ListTenantInvoicesAsync(1, 10);
        Assert.Equal(InvoiceStatus.Paid, paidInvoice.Items.Single().Status);
        Assert.Equal(0m, paidInvoice.Items.Single().Outstanding);
    }

    [Fact]
    public async Task Payment_key_replay_is_payload_bound_including_paid_at_and_remarks()
    {
        // P1: same key + identical payload replays the original; same
        // key with a changed paid-at or remarks (previously outside the
        // comparison) conflicts.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("IDEM", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var request = new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "TXN-IDEM-1", _time.Now.UtcDateTime, 1000m, "Paid", "idem-1", SenderName: "Test Sender", SenderMobile: "03001234567");
        var submitted = await _service.SubmitPaymentAsync(request);
        Assert.True(submitted.IsSuccess, submitted.Failure?.Code);
        var replay = await _service.SubmitPaymentAsync(request);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(submitted.Value!.Id, replay.Value!.Id);
        var changedDate = await _service.SubmitPaymentAsync(request with { PaidAtUtc = _time.Now.UtcDateTime.AddHours(-2) });
        Assert.False(changedDate.IsSuccess);
        Assert.Equal("subscription.idempotency_conflict", changedDate.Failure!.Code);
        var changedRemarks = await _service.SubmitPaymentAsync(request with { Remarks = "Different" });
        Assert.False(changedRemarks.IsSuccess);
        Assert.Equal("subscription.idempotency_conflict", changedRemarks.Failure!.Code);
        Assert.Single(await _db.Payments.ToListAsync());
    }

    [Fact]
    public async Task Tenant_cannot_submit_a_reference_in_the_reserved_cash_namespace()
    {
        // D-035: CASH-<invoice number> is the operator recorder's reference shape (D-029).
        // A tenant submission using that prefix — in any casing — is rejected before any
        // payment row exists, so it can never squat the reference and block cash recording.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CASHNS", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var invoice = await _service.ListTenantInvoicesAsync(1, 10);

        var reserved = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Items.Single().Id,
            "Cash", "CASH-DK-20261203-0001", _time.Now.UtcDateTime, 1000m, "Paid", "cash-ns-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.False(reserved.IsSuccess);
        Assert.Equal("subscription.payment_reference_reserved", reserved.Failure!.Code);

        var reservedLower = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Items.Single().Id,
            "Cash", "cash-DK-20261203-0001", _time.Now.UtcDateTime, 1000m, "Paid", "cash-ns-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.False(reservedLower.IsSuccess);
        Assert.Equal("subscription.payment_reference_reserved", reservedLower.Failure!.Code);

        Assert.False(await _db.Payments.AnyAsync());
    }

    [Fact]
    public async Task Tenant_payment_method_is_controlled_and_stored_canonically()
    {
        // D-037: methods are a controlled vocabulary, not free text. An unknown method
        // and Cash (operator-only — it enters through RecordCashPaymentAsync) are both
        // rejected with the dedicated code, and an accepted method is stored under its
        // canonical enum spelling whatever casing the tenant typed, so the (method,
        // reference) uniqueness rule always compares one spelling per method.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("METHODS", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();

        var unknown = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "Cheque", "REF-M1", _time.Now.UtcDateTime, 1000m, null, "method-key-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.False(unknown.IsSuccess);
        Assert.Equal("subscription.payment_method_not_allowed", unknown.Failure!.Code);

        var cash = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "Cash", "REF-M2", _time.Now.UtcDateTime, 1000m, null, "method-key-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.False(cash.IsSuccess);
        Assert.Equal("subscription.payment_method_not_allowed", cash.Failure!.Code);

        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "jazzcash", "REF-M3", _time.Now.UtcDateTime, 1000m, null, "method-key-3", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);
        Assert.Equal("JazzCash", submitted.Value!.Method);
        Assert.Equal("JazzCash", await _db.Payments.Select(x => x.Method).SingleAsync());
    }

    [Fact]
    public async Task Rejected_payment_shows_the_rejection_reason_to_the_tenant()
    {
        // D-037: the operator's rejection reason is tenant-visible on the payment, so
        // the tenant knows what to correct instead of resubmitting blind.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("REJECTWHY", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "REF-REJ", _time.Now.UtcDateTime, 1000m, null, "reject-key", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);
        Assert.Null(submitted.Value!.RejectionReason);

        var rejected = await _service.VerifyPaymentAsync(submitted.Value.Id, approve: false,
            new VerifyManualPaymentRequest("Reference does not match the bank statement."));
        Assert.True(rejected.IsSuccess);
        Assert.Equal(ManualPaymentStatus.Rejected, rejected.Value!.Status);
        Assert.Equal("Reference does not match the bank statement.", rejected.Value.RejectionReason);

        var mine = await _service.ListTenantPaymentsAsync(1, 10);
        var item = Assert.Single(mine.Items);
        Assert.Equal(ManualPaymentStatus.Rejected, item.Status);
        Assert.Equal("Reference does not match the bank statement.", item.RejectionReason);
    }

    [Fact]
    public async Task Rejecting_a_payment_without_a_reason_is_refused_and_changes_nothing()
    {
        // B8: the rejection reason is tenant-visible (D-037) and the UI
        // already requires it — the backend now requires it too, so a
        // reasonless rejection can never leave the tenant guessing.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("REJECTNOREASON", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "REF-NOREASON", _time.Now.UtcDateTime, 1000m, null, "reject-noreason-key", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);

        foreach (var reason in new string?[] { null, "", "   " })
        {
            var refused = await _service.VerifyPaymentAsync(submitted.Value!.Id, approve: false,
                new VerifyManualPaymentRequest(reason));
            Assert.False(refused.IsSuccess);
            Assert.Equal("subscription.validation", refused.Failure!.Code);
        }

        // Still pending and reviewable: the refusal touched nothing.
        var pending = await _service.ListPendingPaymentsAsync(1, 10);
        Assert.Equal(ManualPaymentStatus.PendingReview, Assert.Single(pending.Items).Status);

        // With a reason the same rejection succeeds.
        var rejected = await _service.VerifyPaymentAsync(submitted.Value.Id, approve: false,
            new VerifyManualPaymentRequest("Proof image is unreadable."));
        Assert.True(rejected.IsSuccess);
        Assert.Equal("Proof image is unreadable.", rejected.Value!.RejectionReason);
    }

    [Fact]
    public async Task Pending_payment_expires_and_frees_the_invoice_and_its_reference()
    {
        // D-037: a PendingReview payment older than the review window (7 days by
        // default) expires in the lifecycle sweep. Expiry frees the invoice for a fresh
        // submission and releases the reference for reuse — the same release a
        // rejection gives. (The database side of the release is the unique index's
        // predicate, PostgreSQL-only and untestable in this SQLite harness.)
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("EXPIRE", trialDays: 0);
        var tenantA = Guid.NewGuid();
        _tenant.Id = tenantA;
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoiceA = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoiceA.Id,
            "Easypaisa", "EXP-1", _time.Now.UtcDateTime, 1000m, null, "expiry-key-a", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);

        // Age the submission past the window by moving its stored timestamp; the
        // clock itself stays put so no subscription rollover interferes.
        var row = await _db.Payments.SingleAsync(x => x.Id == submitted.Value!.Id);
        row.SubmittedAtUtc = _time.Now.AddDays(-8).UtcDateTime;
        await _db.SaveChangesAsync();

        await _service.ProcessDueAsync(50);
        var after = await _service.ListTenantPaymentsAsync(1, 10);
        Assert.Equal(ManualPaymentStatus.Expired, Assert.Single(after.Items).Status);
        Assert.Contains(await _db.AuditLogs.IgnoreQueryFilters().ToListAsync(), x => x.Operation == "payment.expired");

        // The invoice accepts a fresh submission now that the expired one no longer
        // occupies its pending slot.
        var fresh = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoiceA.Id,
            "BankTransfer", "EXP-2", _time.Now.UtcDateTime, 1000m, null, "expiry-key-a2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(fresh.IsSuccess);

        // And the expired payment's reference is free for another tenant's invoice —
        // before expiry this exact submission returns subscription.payment_reference_used.
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoiceB = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var reused = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoiceB.Id,
            "Easypaisa", "EXP-1", _time.Now.UtcDateTime, 1000m, null, "expiry-key-b", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(reused.IsSuccess);
    }

    [Fact]
    public async Task Pending_payment_sla_warning_fires_before_expiry_and_only_once()
    {
        // N-09: the SLA warning window is the stretch BEFORE expiry (default
        // expiry 7 days, warning 2 days → warn once the submission is 5–7 days
        // old), the reported days-until-expiry is the real remainder, and the
        // warning is written even when the sweep has no expiries or overdues.
        // The previous set named submissions aged 7–9 days — all already
        // expired by Step 1 of the same sweep — so no warning ever fired.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("SLAWARN", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "SLA-1", _time.Now.UtcDateTime, 1000m, null, "sla-key-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);

        // Age the submission into the warning window (6 of 7 days elapsed);
        // the clock stays put so no subscription rollover interferes.
        var row = await _db.Payments.SingleAsync(x => x.Id == submitted.Value!.Id);
        row.SubmittedAtUtc = _time.Now.AddDays(-6).UtcDateTime;
        await _db.SaveChangesAsync();

        await _service.ProcessDueAsync(50);

        var warnings = (await _db.AuditLogs.IgnoreQueryFilters().ToListAsync())
            .Where(x => x.Operation == "payment.sla_warning").ToList();
        var warning = Assert.Single(warnings);
        Assert.Contains("expires in 1 day(s)", warning.Reason);
        // Warned, not expired: the payment is still awaiting review.
        Assert.Equal(ManualPaymentStatus.PendingReview,
            (await _service.ListTenantPaymentsAsync(1, 10)).Items.Single().Status);

        // A repeated sweep inside the window does not warn twice.
        await _service.ProcessDueAsync(50);
        Assert.Single((await _db.AuditLogs.IgnoreQueryFilters().ToListAsync())
            .Where(x => x.Operation == "payment.sla_warning").ToList());

        // Past the window the payment expires as before, with no further warning.
        row = await _db.Payments.SingleAsync(x => x.Id == submitted.Value!.Id);
        row.SubmittedAtUtc = _time.Now.AddDays(-8).UtcDateTime;
        await _db.SaveChangesAsync();
        await _service.ProcessDueAsync(50);
        Assert.Equal(ManualPaymentStatus.Expired,
            (await _service.ListTenantPaymentsAsync(1, 10)).Items.Single().Status);
        Assert.Single((await _db.AuditLogs.IgnoreQueryFilters().ToListAsync())
            .Where(x => x.Operation == "payment.sla_warning").ToList());
    }

    [Fact]
    public async Task Payment_instructions_are_maintained_by_the_platform_and_listed_for_tenants()
    {
        // D-037: the platform maintains one instruction row per payment method;
        // tenants see only the active ones so they know where to send payment.
        var upserted = await _service.UpsertPaymentInstructionAsync(new UpsertPaymentInstructionRequest(
            "jazzcash", "Dastarkhwan (Pvt) Ltd", "0300-1234567", "Send to this wallet and submit the transaction id."));
        Assert.True(upserted.IsSuccess);
        Assert.Equal("JazzCash", upserted.Value!.Method);

        var tenantView = await _service.ListTenantPaymentInstructionsAsync();
        var visible = Assert.Single(tenantView);
        Assert.Equal("0300-1234567", visible.AccountNumber);
        Assert.True(visible.Active);

        // Re-upserting the same method updates the one row; it never adds a second.
        var updated = await _service.UpsertPaymentInstructionAsync(new UpsertPaymentInstructionRequest(
            "JazzCash", "Dastarkhwan (Pvt) Ltd", "0300-7654321", null, Active: false));
        Assert.True(updated.IsSuccess);
        Assert.Equal(upserted.Value.Id, updated.Value!.Id);

        // Deactivated instructions disappear for tenants but stay in the platform list.
        Assert.Empty(await _service.ListTenantPaymentInstructionsAsync());
        var platformView = await _service.ListPaymentInstructionsAsync();
        var all = Assert.Single(platformView);
        Assert.False(all.Active);
        Assert.Equal("0300-7654321", all.AccountNumber);
    }

    [Fact]
    public async Task Tenant_specific_override_is_separate_and_effective()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("OVERRIDE", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));

        var changed = await _service.SetOverridesAsync(_tenant.Id.Value,
            new[] { new EntitlementInput("store.max_employees_per_branch", NumericValue: 25) }, new ChangeSubscriptionRequest("contract"));

        Assert.True(assigned.IsSuccess);
        Assert.True(changed.IsSuccess);
        Assert.Equal(10m, await _db.PlanEntitlements.Where(x => x.FeatureKey == "store.max_employees_per_branch").Select(x => x.NumericValue).SingleAsync());
        Assert.Equal(25m, await _entitlements.GetNumericLimitAsync(_tenant.Id.Value, "store.max_employees_per_branch"));
    }

    [Fact]
    public async Task IsWithinLimit_enforces_the_configured_numeric_limit_and_fails_closed()
    {
        // D-045 pin (QA: the entitlement reader's limit semantics were untested —
        // precisely the API Store will consume for store.max_branches): usage is
        // within the limit only while strictly below it, and everything that is not
        // a configured numeric entitlement fails closed.
        await AddFeaturesAsync();
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_branches", "Extra seats", null, EntitlementType.Numeric, "seats")))).IsSuccess);
        var plan = await CreatePublishedPlanAsync("LIMITS", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(_tenant.Id.Value, plan.Value!.PublishedVersionId!.Value, "limits");

        // Plan-configured staff_limit is 10: 9 is within, at-limit and above are not.
        Assert.True(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "store.max_employees_per_branch", 9));
        Assert.False(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "store.max_employees_per_branch", 10));
        Assert.False(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "store.max_employees_per_branch", 11));
        Assert.False(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "store.max_employees_per_branch", -1));

        // J-07: a published plan states every key explicitly, so the
        // branch limit here is a stated 0 — configured, and still
        // zero-with-no-room (fails closed at any usage).
        var unconfigured = await _entitlements.GetEntitlementAsync(_tenant.Id.Value, "store.max_branches");
        Assert.True(unconfigured.Configured);
        Assert.Equal(0m, unconfigured.NumericValue);
        Assert.False(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "store.max_branches", 0));

        // An unknown key and a boolean feature are not numeric limits either.
        Assert.False(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "no_such_feature", 0));
        Assert.False(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "store.digital_menu", 0));
    }

    [Fact]
    public async Task Unlimited_entitlement_short_circuits_the_limit()
    {
        // D-045 pin: Unlimited is a distinct state from any large number — the
        // entitlement reports Unlimited with no numeric value (GetNumericLimitAsync
        // therefore returns null, its documented trap), and IsWithinLimitAsync
        // short-circuits to true at any usage.
        await AddFeaturesAsync();
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_branches", "Branch limit", null, EntitlementType.Numeric, "branches", UnlimitedAllowed: true)))).IsSuccess);
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest("BRANCHES", "Plan BRANCHES", null,
            PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            PlanFixture.Complete(new[]
            {
                new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10),
                new EntitlementInput("store.max_branches", NumericValue: 2)
            })));
        Assert.True(created.IsSuccess);
        var published = await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);
        _tenant.Id = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(_tenant.Id.Value, published.Value!.PublishedVersionId!.Value, "branches");

        // Configured at 2: the second branch is the last one allowed.
        Assert.True(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "store.max_branches", 1));
        Assert.False(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "store.max_branches", 2));

        var changed = await _service.SetOverridesAsync(_tenant.Id.Value,
            new[] { new EntitlementInput("store.max_branches", Unlimited: true) }, new ChangeSubscriptionRequest("contract"));
        Assert.True(changed.IsSuccess);

        var entitlement = await _entitlements.GetEntitlementAsync(_tenant.Id.Value, "store.max_branches");
        Assert.True(entitlement.Configured);
        Assert.True(entitlement.Unlimited);
        Assert.Null(entitlement.NumericValue);
        Assert.Null(await _entitlements.GetNumericLimitAsync(_tenant.Id.Value, "store.max_branches"));
        Assert.True(await _entitlements.IsWithinLimitAsync(_tenant.Id.Value, "store.max_branches", 1_000_000));
    }

    [Fact]
    public async Task ListAudit_returns_the_requested_tenants_rows_in_the_recorded_shape()
    {
        // D-045 pin (QA: ListAuditAsync had no test): the platform audit view is
        // tenant-scoped when a tenant is given, cross-tenant when it is not, newest
        // first, paged, and carries the recorded DTO shape.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("AUDITLIST", trialDays: 0);
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantA, plan.Value!.PublishedVersionId!.Value, "audit-a");
        await ActivatePaidSubscriptionAsync(tenantB, plan.Value!.PublishedVersionId!.Value, "audit-b");

        // One more audited action for tenant A, two hours later, so the newest-first
        // ordering has a distinct newest row to observe.
        _time.Now = _time.Now.AddHours(2);
        _tenant.Id = tenantA;
        Assert.True((await _service.RenewAsync()).IsSuccess);

        var forA = await _service.ListAuditAsync(tenantA, 1, 100);
        Assert.NotEmpty(forA.Items);
        Assert.Equal(forA.TotalCount, forA.Items.Count);
        Assert.All(forA.Items, x => Assert.Equal(tenantA, x.TenantId));
        Assert.All(forA.Items, x => Assert.False(string.IsNullOrEmpty(x.Operation)));
        Assert.Equal(_time.Now.UtcDateTime, forA.Items[0].OccurredAtUtc);
        Assert.True(forA.Items.Zip(forA.Items.Skip(1)).All(pair => pair.First.OccurredAtUtc >= pair.Second.OccurredAtUtc));

        var firstPage = await _service.ListAuditAsync(tenantA, 1, 1);
        var secondPage = await _service.ListAuditAsync(tenantA, 2, 1);
        Assert.Single(firstPage.Items);
        Assert.Single(secondPage.Items);
        Assert.Equal(forA.TotalCount, firstPage.TotalCount);
        Assert.NotEqual(firstPage.Items[0].Id, secondPage.Items[0].Id);

        var all = await _service.ListAuditAsync(null, 1, 100);
        Assert.Contains(all.Items, x => x.TenantId == tenantA);
        Assert.Contains(all.Items, x => x.TenantId == tenantB);
        Assert.True(all.TotalCount > forA.TotalCount);
    }

    [Fact]
    public async Task Renewal_is_idempotent_and_expiry_worker_is_retry_safe()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("RENEW", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        var first = await _service.RenewAsync();
        var second = await _service.RenewAsync();
        Assert.Equal(first.Value!.Id, second.Value!.Id);

        _time.Now = _time.Now.AddMonths(1);
        Assert.Equal(1, await _service.ProcessDueAsync(50));
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        Assert.True(assigned.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, await _entitlements.GetStatusAsync(_tenant.Id.Value));
    }

    [Fact]
    public async Task Payment_idempotency_key_cannot_be_reused_with_changed_details()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("IDEMPOTENT", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var request = new SubmitManualPaymentRequest(invoice.Id, "BankTransfer", "REF-A", _time.Now.UtcDateTime, 1000m, null, "same-key", SenderName: "Test Sender", SenderMobile: "03001234567");
        Assert.True((await _service.SubmitPaymentAsync(request)).IsSuccess);
        var conflict = await _service.SubmitPaymentAsync(request with { Reference = "REF-B" });
        Assert.False(conflict.IsSuccess);
        Assert.Equal("subscription.idempotency_conflict", conflict.Failure!.Code);
    }

    [Fact]
    public async Task Payment_idempotency_key_cannot_be_reused_with_a_different_method()
    {
        // BL-5 (D-066): the replay comparison covers Method — the same key, same
        // invoice, same amount and same reference but a DIFFERENT method is a
        // different payment, not a replay of the first submission.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("IDEMPOTENTMETHOD", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var request = new SubmitManualPaymentRequest(invoice.Id, "BankTransfer", "REF-M", _time.Now.UtcDateTime, 1000m, null, "method-key", SenderName: "Test Sender", SenderMobile: "03001234567");
        var first = await _service.SubmitPaymentAsync(request);
        Assert.True(first.IsSuccess);

        // An exact replay still returns the original payment.
        var replay = await _service.SubmitPaymentAsync(request);
        Assert.True(replay.IsSuccess);
        Assert.Equal(first.Value!.Id, replay.Value!.Id);

        var conflict = await _service.SubmitPaymentAsync(request with { Method = "JazzCash" });
        Assert.False(conflict.IsSuccess);
        Assert.Equal("subscription.idempotency_conflict", conflict.Failure!.Code);
        Assert.Equal(409, conflict.Failure.HttpStatus);
    }

    [Fact]
    public async Task Renew_does_not_resurrect_an_older_row_behind_a_newer_suspended_row()
    {
        // B5 (2026-12-11, supersedes BL-3/D-066): the latest episode governs
        // renewal. BL-3 widened resolution to the newest RENEWABLE row, which
        // let this older Expired episode resurrect behind the newer Suspended
        // one, bypassing the platform's suspension. Renewal now refuses.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("MASKEDRENEW", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "maskedrenew");
        var older = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);

        // The older row expires (its period has run out); a NEWER row exists but
        // is Suspended — not a state RenewAsync accepts.
        older.Status = SubscriptionStatus.Expired;
        _db.Subscriptions.Add(new CoreKit.Subscription.Domain.TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = older.PlanId, PlanVersionId = older.PlanVersionId,
            Status = SubscriptionStatus.Suspended, BillingCycle = older.BillingCycle,
            AgreedPrice = older.AgreedPrice, Currency = older.Currency, PlanNameSnapshot = older.PlanNameSnapshot,
            PlanVersionNumber = older.PlanVersionNumber, GracePeriodDays = older.GracePeriodDays,
            StartsAtUtc = older.StartsAtUtc.AddDays(1), CurrentPeriodStartsAtUtc = older.StartsAtUtc.AddDays(1),
            CurrentPeriodEndsAtUtc = older.CurrentPeriodEndsAtUtc!.Value.AddDays(1),
            CreatedBy = _actor, ConcurrencyStamp = Guid.NewGuid()
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        _tenant.Id = tenantId;
        _time.Now = _time.Now.AddDays(31); // past the older row's period end
        var renewal = await _service.RenewAsync();
        Assert.False(renewal.IsSuccess);
        Assert.Equal("subscription.not_found", renewal.Failure!.Code);
    }

    [Fact]
    public async Task Renew_still_reports_not_found_when_no_row_is_renewable()
    {
        // BL-3 (D-066) companion: the widened resolution changes nothing when no
        // row is in an accepted state — a tenant whose only row is Suspended
        // still gets the same not_found as before the fix.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ONLYMASKED", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "onlymasked");
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        row.Status = SubscriptionStatus.Suspended;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        _tenant.Id = tenantId;
        var renewal = await _service.RenewAsync();
        Assert.False(renewal.IsSuccess);
        Assert.Equal("subscription.not_found", renewal.Failure!.Code);
        Assert.Equal(404, renewal.Failure.HttpStatus);
    }

    [Fact]
    public async Task Platform_reactivate_refuses_an_expired_row_whose_period_has_ended()
    {
        // BL-6 (D-066): Expired + past period end must not land on plain Active —
        // the sweep never assigns Active to an ended period, so the platform
        // lever refuses with the transition error and the row stays Expired.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("EXPIREDREACT", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "expiredreact");
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        row.Status = SubscriptionStatus.Expired;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        _time.Now = _time.Now.AddDays(31); // the period has ended
        var reactivated = await _service.ReactivateAsync(tenantId, new ChangeSubscriptionRequest("operator revival"));
        Assert.False(reactivated.IsSuccess);
        Assert.Equal("subscription.transition", reactivated.Failure!.Code);
        Assert.Equal(409, reactivated.Failure.HttpStatus);
        var after = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.Expired, after.Status);
    }

    [Fact]
    public async Task Platform_suspend_and_reactivate_still_work_for_a_live_row()
    {
        // BL-6 (D-066) companion: the refusal is scoped to Expired-with-ended-
        // period; the ordinary Suspended → Active reactivation is unchanged.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("LIVEREACT", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "livereact");

        var suspended = await _service.SuspendAsync(tenantId, new ChangeSubscriptionRequest("operator hold"));
        Assert.True(suspended.IsSuccess);
        Assert.Equal(SubscriptionStatus.Suspended, suspended.Value!.Status);
        var reactivated = await _service.ReactivateAsync(tenantId, new ChangeSubscriptionRequest("operator release"));
        Assert.True(reactivated.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, reactivated.Value!.Status);
    }

    [Fact]
    public async Task Platform_reactivate_succeeds_for_an_expired_row_whose_period_is_still_live()
    {
        // D-069 regression: Expired sits outside the current-subscription set the
        // platform status change resolves in, so before the fallback existed this
        // row answered not_found and NO Expired row could ever be reactivated —
        // the BL-6 refusal above was unreachable for the same reason. Here the
        // period has NOT ended (the zero-grace case the BL-6 comment sanctions),
        // so resolution must admit the row and reactivation must succeed.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("LIVEEXPIRED", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "liveexpired");
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        row.Status = SubscriptionStatus.Expired;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var reactivated = await _service.ReactivateAsync(tenantId, new ChangeSubscriptionRequest("operator revival"));
        Assert.True(reactivated.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, reactivated.Value!.Status);
    }

    [Fact]
    public async Task Platform_reactivate_reports_not_found_when_the_tenant_has_no_subscription()
    {
        // D-069 companion: the Expired fallback changed nothing for a tenant with
        // no subscription row at all — the answer stays the plain not_found.
        var reactivated = await _service.ReactivateAsync(Guid.NewGuid(), new ChangeSubscriptionRequest("operator revival"));
        Assert.False(reactivated.IsSuccess);
        Assert.Equal("subscription.not_found", reactivated.Failure!.Code);
        Assert.Equal(404, reactivated.Failure.HttpStatus);
    }

    [Fact]
    public async Task Platform_reactivate_reports_not_found_for_a_cancelled_row()
    {
        // D-069 companion: the fallback is narrowed to Expired, the one
        // non-current status the reactivation transition table admits. A
        // Cancelled row is final and keeps answering not_found, exactly as
        // before the fallback existed.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CANCELLEDREACT", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "cancelledreact");
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        row.Status = SubscriptionStatus.Cancelled;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var reactivated = await _service.ReactivateAsync(tenantId, new ChangeSubscriptionRequest("operator revival"));
        Assert.False(reactivated.IsSuccess);
        Assert.Equal("subscription.not_found", reactivated.Failure!.Code);
        Assert.Equal(404, reactivated.Failure.HttpStatus);
    }

    [Fact]
    public async Task Banked_grace_extension_extends_entitlement_past_the_period_end_until_it_is_spent()
    {
        // BL-4 (D-066): the entitlement reader's not-yet-swept window used to
        // compute the grace end from the plan's grace days alone, ignoring a
        // banked GraceExtensionDays — an extended Active tenant read Expired
        // (and lost entitlement) for the length of the extension until the
        // lifecycle sweep stamped GraceEndsAtUtc. Plan grace is 3 days; the
        // platform banks 5 more while the row is Active.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("BANKEDGRACE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "bankedgrace");
        var extended = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(5, "Owner asked for more time."));
        Assert.True(extended.IsSuccess);
        Assert.Equal(5, extended.Value!.GraceExtensionDays);

        // Period end + 4 days: past the plan's 3 grace days, inside the
        // extension — still entitled, and the derived status is PastDue.
        _time.Now = _time.Now.AddDays(34);
        Assert.True(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));
        Assert.Equal(SubscriptionStatus.PastDue, await _entitlements.GetStatusAsync(tenantId));

        // Period end + 9 days: past grace + extension (3 + 5) — entitlement gone.
        _time.Now = _time.Now.AddDays(5);
        Assert.False(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));
        Assert.Equal(SubscriptionStatus.Expired, await _entitlements.GetStatusAsync(tenantId));
    }

    [Fact]
    public async Task Tenant_cannot_read_or_pay_another_tenants_invoice()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ISOLATION", trialDays: 0);
        var owner = Guid.NewGuid();
        _tenant.Id = owner;
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();

        _tenant.Id = Guid.NewGuid();
        var read = await _service.GetTenantInvoiceAsync(invoice.Id);
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "TXN-FOREIGN", _time.Now.UtcDateTime, 1000m, null, "foreign-key", SenderName: "Test Sender", SenderMobile: "03001234567"));

        Assert.False(read.IsSuccess);
        Assert.Equal("subscription.invoice_not_found", read.Failure!.Code);
        Assert.False(payment.IsSuccess);
        Assert.Equal("subscription.invoice_not_found", payment.Failure!.Code);
    }

    [Fact]
    public async Task Grace_period_and_expiry_are_enforced_before_lifecycle_worker_runs()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("EXPIRE", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        _time.Now = _time.Now.AddMonths(1);

        Assert.Equal(SubscriptionStatus.PastDue, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "store.digital_menu"));
        _time.Now = _time.Now.AddDays(3);
        Assert.Equal(SubscriptionStatus.Expired, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.False(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "store.digital_menu"));
    }

    [Fact]
    public async Task Scheduled_subscription_does_not_grant_entitlements_before_its_start()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("SCHEDULED", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        var start = _time.Now.AddDays(1).UtcDateTime;
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, StartsAtUtc: start));

        Assert.True(assigned.IsSuccess);
        Assert.Equal(SubscriptionStatus.Pending, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.False(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "store.digital_menu"));
        _time.Now = _time.Now.AddDays(1);
        Assert.Equal(SubscriptionStatus.Active, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "store.digital_menu"));
    }

    [Fact]
    public async Task Invalid_enum_values_and_null_entitlement_keys_are_rejected()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("VALIDATION", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        var invalidCycle = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, (BillingCycle)77, TrialDays: 0));
        var invalidFeatureType = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("invalid_type", "Invalid type", null, (EntitlementType)77)));
        var nullEntitlementKey = await _service.CreatePlanAsync(new CreatePlanRequest("NULLKEY", "Null key",
            null, PlanVisibility.Public, 1, false, 1, 10, "PKR", 0, 0,
            new[] { new EntitlementInput(null!) }));

        Assert.False(invalidCycle.IsSuccess);
        Assert.False(invalidFeatureType.IsSuccess);
        Assert.False(nullEntitlementKey.IsSuccess);
        Assert.Equal(0, await _db.Subscriptions.CountAsync());
        Assert.False(await _db.Plans.AnyAsync(x => x.Code == "NULLKEY"));
        Assert.False(await _db.Features.AnyAsync(x => x.Key == "invalid_type"));
    }

    [Fact]
    public async Task Plan_creation_with_batched_entitlement_validation_succeeds_and_unknown_feature_still_fails()
    {
        await AddFeaturesAsync();
        // Several valid entitlements, keys deliberately un-normalized (case/whitespace):
        // the batched lookup (D-031) must resolve them exactly as the per-key queries did.
        var created = await _service.CreatePlanAsync(new CreatePlanRequest("BATCHED", "Batched",
            null, PlanVisibility.Public, 1, false, 1000, 10000, "PKR", 0, 3,
            new[]
            {
                new EntitlementInput(" Store.Digital_Menu ", true),
                new EntitlementInput("STORE.MAX_EMPLOYEES_PER_BRANCH", NumericValue: 25)
            }));
        Assert.True(created.IsSuccess);
        var entitlements = created.Value!.DraftVersion!.Entitlements;
        Assert.Equal(2, entitlements.Count);
        Assert.Contains(entitlements, x => x.FeatureKey == "store.digital_menu" && x.BooleanValue == true);
        Assert.Contains(entitlements, x => x.FeatureKey == "store.max_employees_per_branch" && x.NumericValue == 25m);

        // An unknown feature returns the same error as before the batching.
        var unknown = await _service.CreatePlanAsync(new CreatePlanRequest("BATCHBAD", "Batched bad",
            null, PlanVisibility.Public, 1, false, 1000, 10000, "PKR", 0, 3,
            new[]
            {
                new EntitlementInput("store.digital_menu", true),
                new EntitlementInput("no_such_feature", true)
            }));
        Assert.False(unknown.IsSuccess);
        Assert.Equal("subscription.invalid_entitlement", unknown.Failure!.Code);
        Assert.Equal("Unknown or inactive feature 'no_such_feature'.", unknown.Failure.Message);
        Assert.False(await _db.Plans.AnyAsync(x => x.Code == "BATCHBAD"));

        // The new per-version cap (D-031) rejects more than 100 entitlements up front.
        var overCap = await _service.CreatePlanAsync(new CreatePlanRequest("OVERCAP", "Over cap",
            null, PlanVisibility.Public, 1, false, 1000, 10000, "PKR", 0, 3,
            Enumerable.Range(0, 101).Select(i => new EntitlementInput($"feature_{i}", true)).ToArray()));
        Assert.False(overCap.IsSuccess);
        Assert.Equal("A plan version cannot have more than 100 entitlements.", overCap.Failure!.Message);
    }

    [Fact]
    public async Task Superseded_plan_version_cannot_start_a_new_subscription()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("VERSIONED", trialDays: 0);
        var v1 = plan.Value!.PublishedVersionId!.Value;
        var planId = plan.Value.Id;

        await _service.CreateNextDraftAsync(planId);
        await _service.UpdateDraftAsync(planId, DraftRequest(price: 1500));
        var republished = await _service.PublishAsync(planId, new PublishPlanRequest(_time.Now.AddMinutes(1).UtcDateTime));
        Assert.True(republished.IsSuccess);
        _time.Now = _time.Now.AddMinutes(2);

        _tenant.Id = Guid.NewGuid();
        var oldVersion = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, v1, BillingCycle.Monthly, TrialDays: 0));
        Assert.False(oldVersion.IsSuccess);
        Assert.Equal("subscription.plan_unavailable", oldVersion.Failure!.Code);

        var current = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, republished.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(current.IsSuccess);
        Assert.Equal(1500m, current.Value!.AgreedPrice);
    }

    [Fact]
    public async Task Trial_is_granted_only_once_per_tenant()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ONETRIAL", trialDays: 5);
        _tenant.Id = Guid.NewGuid();

        var first = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 5));
        Assert.Equal(SubscriptionStatus.Trialing, first.Value!.Status);

        var cancelled = await _service.RequestCancellationAsync(new CancelSubscriptionRequest(AtPeriodEnd: false));
        Assert.True(cancelled.IsSuccess);
        Assert.Equal(SubscriptionStatus.Cancelled, cancelled.Value!.Status);

        var second = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: null));
        Assert.True(second.IsSuccess);
        Assert.NotEqual(SubscriptionStatus.Trialing, second.Value!.Status);
        Assert.Null(second.Value.TrialEndsAtUtc);
    }

    [Fact]
    public async Task Trial_is_not_granted_again_after_it_converts_to_paid()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CONVERTED", trialDays: 5);
        _tenant.Id = Guid.NewGuid();
        await ConvertTrialViaPaymentAsync(plan.Value!.PublishedVersionId!.Value);
        Assert.NotNull(await _db.Subscriptions.Where(x => x.TenantId == _tenant.Id.Value).Select(x => x.TrialStartedAtUtc).SingleAsync());

        var cancelled = await _service.RequestCancellationAsync(new CancelSubscriptionRequest(AtPeriodEnd: false));
        Assert.True(cancelled.IsSuccess);
        Assert.Equal(SubscriptionStatus.Cancelled, cancelled.Value!.Status);

        // Conversion cleared TrialEndsAtUtc, but the durable marker still suppresses a
        // second plan-default trial (F-01).
        var second = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: null));
        Assert.True(second.IsSuccess);
        Assert.NotEqual(SubscriptionStatus.Trialing, second.Value!.Status);
        Assert.Null(second.Value.TrialEndsAtUtc);
    }

    [Fact]
    public async Task Trial_is_not_granted_again_after_the_trial_period_rolls_over()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ROLLOVER", trialDays: 5);
        _tenant.Id = Guid.NewGuid();
        var first = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 5));
        Assert.Equal(SubscriptionStatus.Trialing, first.Value!.Status);

        // The lifecycle worker rolls the trial into the first paid period, which also
        // clears TrialEndsAtUtc; the durable marker must survive it (F-01).
        _time.Now = _time.Now.AddDays(5);
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var rolled = await _db.Subscriptions.SingleAsync(x => x.TenantId == _tenant.Id.Value);
        Assert.Null(rolled.TrialEndsAtUtc);
        Assert.NotNull(rolled.TrialStartedAtUtc);

        var cancelled = await _service.RequestCancellationAsync(new CancelSubscriptionRequest(AtPeriodEnd: false));
        Assert.True(cancelled.IsSuccess);

        var second = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: null));
        Assert.True(second.IsSuccess);
        Assert.NotEqual(SubscriptionStatus.Trialing, second.Value!.Status);
        Assert.Null(second.Value.TrialEndsAtUtc);
    }

    [Fact]
    public async Task Operator_assigned_trial_remains_available_after_a_converted_trial()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("OPERATORTRIAL", trialDays: 5);
        _tenant.Id = Guid.NewGuid();
        await ConvertTrialViaPaymentAsync(plan.Value!.PublishedVersionId!.Value);
        Assert.True((await _service.RequestCancellationAsync(new CancelSubscriptionRequest(AtPeriodEnd: false))).IsSuccess);

        // D-027: an explicit operator TrialDays is a deliberate, audited exception to
        // trial-once and stays available even after a converted trial (F-01).
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 7, Reason: "Goodwill exception"));
        Assert.True(assigned.IsSuccess);
        Assert.Equal(SubscriptionStatus.Trialing, assigned.Value!.Status);
        Assert.NotNull(assigned.Value.TrialEndsAtUtc);
    }

    private async Task ConvertTrialViaPaymentAsync(Guid planVersionId)
    {
        var first = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, planVersionId, BillingCycle.Monthly, TrialDays: 5));
        Assert.Equal(SubscriptionStatus.Trialing, first.Value!.Status);
        // A trialing subscription has no invoice yet — by design nothing is charged during a
        // free trial. The conversion path is RenewAsync: it issues the first paid period's
        // invoice for a trialing subscription (period starting at the trial end), and paying
        // it settles through VerifyPayment, which activates the subscription and clears
        // TrialEndsAtUtc — the F-01 clearing site this helper exists to exercise.
        var invoice = await _service.RenewAsync();
        Assert.True(invoice.IsSuccess);
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Value!.Id,
            "BankTransfer", "REF-CONVERT", _time.Now.UtcDateTime, 1000m, null, "key-convert", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
        var converted = await _service.GetCurrentAsync();
        Assert.Equal(SubscriptionStatus.Active, converted.Value!.Status);
        // Conversion clears the current-state trial end; the durable marker must remain.
        Assert.Null(converted.Value.TrialEndsAtUtc);
    }

    [Fact]
    public async Task Upgrade_is_priced_as_prorated_difference_and_applies_when_verified()
    {
        await AddFeaturesAsync();
        var basic = await CreatePublishedPlanAsync("BASIC", trialDays: 0);
        var pro = await CreatePublishedPlanAsync("PRO", trialDays: 0, monthlyPrice: 2000m);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, basic.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice1 = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var pay1 = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice1.Id, "BankTransfer", "REF-BASIC", _time.Now.UtcDateTime, 1000m, null, "key-basic", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True((await _service.VerifyPaymentAsync(pay1.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);

        var change = await _service.RequestChangeAsync(new ChangePlanRequest(pro.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, AtNextRenewal: true));
        Assert.True(change.IsSuccess);
        // Still on the old plan until the difference is verified;
        // renewal billing refuses beside the pending upgrade.
        Assert.Equal(basic.Value.PublishedVersionId, change.Value!.PlanVersionId);
        Assert.Equal(1000m, change.Value.PendingChangeAmountDue);
        var renew = await _service.RenewAsync();
        Assert.False(renew.IsSuccess);
        Assert.Equal("subscription.plan_change_pending", renew.Failure!.Code);

        var pay2 = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(change.Value.PendingChangeInvoiceId!.Value, "BankTransfer", "REF-PRO", _time.Now.UtcDateTime, 1000m, null, "key-pro", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(pay2.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(pay2.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
        var current = await _service.GetCurrentAsync();
        Assert.Equal(pro.Value.PublishedVersionId, current.Value!.PlanVersionId);
        Assert.Equal(2000m, current.Value.AgreedPrice);

        // Renewal then bills the full new price.
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess);
        Assert.Equal(2000m, renewal.Value!.Total);
    }

    [Fact]
    public async Task Plan_change_is_not_applied_by_paying_an_invoice_issued_before_the_change()
    {
        await AddFeaturesAsync();
        var basic = await CreatePublishedPlanAsync("EARLYBASIC", trialDays: 0);
        var pro = await CreatePublishedPlanAsync("EARLYPRO", trialDays: 0, monthlyPrice: 2000m);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, basic.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice1 = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var pay1 = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice1.Id, "BankTransfer", "REF-EARLY-1", _time.Now.UtcDateTime, 1000m, null, "key-early-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True((await _service.VerifyPaymentAsync(pay1.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);

        // The renewal invoice for the next period is issued — priced from the old plan —
        // BEFORE the plan change is requested.
        var earlyRenewal = await _service.RenewAsync();
        Assert.True(earlyRenewal.IsSuccess);
        Assert.Equal(1000m, earlyRenewal.Value!.Total);

        _time.Now = _time.Now.AddMinutes(1);
        var change = await _service.RequestChangeAsync(new ChangePlanRequest(pro.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, AtNextRenewal: true));
        Assert.True(change.IsSuccess);

        // The pre-change renewal bill was superseded by the plan
        // change (priced from the old plan, it must not apply the
        // new plan at the old price — F-03): it is void and no
        // longer payable; renewal reissues at the new price.
        var payEarly = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(earlyRenewal.Value.Id, "BankTransfer", "REF-EARLY-2", _time.Now.UtcDateTime, 1000m, null, "key-early-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.False(payEarly.IsSuccess);
        var afterEarly = await _service.GetCurrentAsync();
        Assert.Equal(basic.Value.PublishedVersionId, afterEarly.Value!.PlanVersionId);
        Assert.Equal(1000m, afterEarly.Value.AgreedPrice);
        Assert.Equal(pro.Value.PublishedVersionId, afterEarly.Value.PendingPlanVersionId);

        // Paying the prorated difference bill applies the upgrade.
        var pay2 = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(change.Value!.PendingChangeInvoiceId!.Value, "BankTransfer", "REF-EARLY-3", _time.Now.UtcDateTime, change.Value.PendingChangeAmountDue!.Value, null, "key-early-3", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(pay2.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(pay2.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
        var current = await _service.GetCurrentAsync();
        Assert.Equal(pro.Value.PublishedVersionId, current.Value!.PlanVersionId);
        Assert.Equal(2000m, current.Value.AgreedPrice);
    }

    [Fact]
    public async Task Renewal_moves_the_subscriber_to_the_plans_current_terms()
    {
        // D-042 (Project Owner's renewal-terms rule): publishing a new version of the
        // SAME plan changes nothing mid-cycle, but at renewal the subscriber moves to
        // the plan's current terms — the newest version's price and default grace —
        // staying on the same plan. The renewal invoice carries the new price.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CURRENT", trialDays: 0);
        var planId = plan.Value!.Id;
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "current");

        var v2 = await PublishNewVersionAsync(planId, price: 1500m, graceDays: 7);

        _time.Now = _time.Now.AddMonths(1);
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(planId, row.PlanId);
        Assert.Equal(v2, row.PlanVersionId);
        Assert.Equal(2, row.PlanVersionNumber);
        Assert.Equal(1500m, row.AgreedPrice);
        Assert.Equal(7, row.GracePeriodDays);
        Assert.Equal(SubscriptionStatus.PastDue, row.Status);
        // Grace runs from the period start with the NEW default grace (D-042), not the
        // purchased version's 3 days.
        Assert.Equal(row.CurrentPeriodStartsAtUtc.AddDays(7), row.GraceEndsAtUtc);

        var renewal = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Purpose == "Renewal");
        Assert.Equal(1500m, renewal.Total);
        // The audit keeps the renewal action; the version move is noted in its reason.
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.Operation == "subscription.renewal_invoice_issued").ToListAsync();
        Assert.Contains(audit, x => x.Reason != null && x.Reason.Contains("version 1 to version 2"));
    }

    [Fact]
    public async Task Publishing_a_new_version_does_not_change_a_subscriber_mid_cycle()
    {
        // D-042: the other half of the rule — a new version published while a
        // subscription is running changes nothing about it until its renewal:
        // price, grace and entitlements stay on the purchased version's snapshot.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("MIDCYCLE", trialDays: 0);
        var planId = plan.Value!.Id;
        var v1 = plan.Value.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, v1, "midcycle");

        await PublishNewVersionAsync(planId, price: 1500m, graceDays: 7, staffLimit: 20);

        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(v1, row.PlanVersionId);
        Assert.Equal(1000m, row.AgreedPrice);
        Assert.Equal(3, row.GracePeriodDays);
        Assert.Equal(10m, await _entitlements.GetNumericLimitAsync(tenantId, "store.max_employees_per_branch"));
    }

    [Fact]
    public async Task Renewal_without_a_newer_version_keeps_the_purchased_terms()
    {
        // D-042: with no newer version published, the renewal re-snapshot is a no-op —
        // same version, same price, same grace, invoice at the purchased price.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("STEADY", trialDays: 0);
        var v1 = plan.Value!.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, v1, "steady");

        _time.Now = _time.Now.AddMonths(1);
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(v1, row.PlanVersionId);
        Assert.Equal(1000m, row.AgreedPrice);
        Assert.Equal(3, row.GracePeriodDays);
        var renewal = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Purpose == "Renewal");
        Assert.Equal(1000m, renewal.Total);
    }

    [Fact]
    public async Task Renewal_still_issues_on_a_paused_plan()
    {
        // Deliberate (Lane D recheck, allowPausedPlan): pausing a plan
        // (PlanStatus.Inactive) stops NEW sales, not existing subscribers —
        // renewal resolves the newest published effective version of the
        // paused plan and issues the renewal invoice on the purchased
        // terms instead of renewal_blocked/PastDue-with-no-invoice.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("PAUSED", trialDays: 0);
        var v1 = plan.Value!.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, v1, "paused");

        var paused = await _service.SetPlanStatusAsync(plan.Value.Id, PlanStatus.Inactive);
        Assert.True(paused.IsSuccess);

        _time.Now = _time.Now.AddMonths(1);
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(v1, row.PlanVersionId);
        Assert.Equal(1000m, row.AgreedPrice);
        var renewal = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Purpose == "Renewal");
        Assert.Equal(1000m, renewal.Total);
        var audits = await _db.AuditLogs.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ToListAsync();
        Assert.Contains(audits, x => x.Operation == "subscription.renewal_invoice_issued");
        Assert.DoesNotContain(audits, x => x.Operation == "subscription.renewal_blocked");
    }

    [Fact]
    public async Task Banked_grace_extension_survives_the_version_move_and_applies_on_the_new_default_grace()
    {
        // D-042 + D-041: the renewal re-snapshot replaces GracePeriodDays with the new
        // version's default, but the platform extension is not a plan term — a grant
        // banked while Active survives the version move untouched and still applies on
        // top of the NEW default when grace begins.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("BANKEDEXT", trialDays: 0);
        var planId = plan.Value!.Id;
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "bankedext");

        var extended = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(5, "Festival season cash-flow cover."));
        Assert.True(extended.IsSuccess);

        var v2 = await PublishNewVersionAsync(planId, price: 1500m, graceDays: 7);

        _time.Now = _time.Now.AddMonths(1);
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(v2, row.PlanVersionId);
        Assert.Equal(7, row.GracePeriodDays);
        Assert.Equal(5, row.GraceExtensionDays);
        Assert.Equal(SubscriptionStatus.PastDue, row.Status);
        // Period start + new default grace 7 + banked extension 5.
        Assert.Equal(row.CurrentPeriodStartsAtUtc.AddDays(12), row.GraceEndsAtUtc);
    }

    [Fact]
    public async Task Manual_renewal_is_priced_from_current_terms_and_settling_moves_the_row()
    {
        // D-042: the tenant-initiated renewal (RenewAsync) is the second renewal entry
        // point and follows the same rule — its invoice is priced from the plan's
        // current terms, and when that invoice settles, the settlement moves the row
        // to the newest version, so paying before the lifecycle worker runs does not
        // leave the subscriber on the old terms for an extra cycle.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("MANUAL", trialDays: 0);
        var planId = plan.Value!.Id;
        var v1 = plan.Value.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, v1, "manual");

        var v2 = await PublishNewVersionAsync(planId, price: 1500m, graceDays: 7);

        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess);
        Assert.Equal(1500m, renewal.Value!.Total);
        // The row itself still shows the purchased version until the renewal is paid.
        Assert.Equal(v1, (await _service.GetCurrentAsync()).Value!.PlanVersionId);

        var pay = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(renewal.Value.Id,
            "BankTransfer", "REF-MAN-2", _time.Now.UtcDateTime, 1500m, null, "key-man-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(pay.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(pay.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);

        var current = await _service.GetCurrentAsync();
        Assert.Equal(v2, current.Value!.PlanVersionId);
        Assert.Equal(1500m, current.Value.AgreedPrice);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(7, row.GracePeriodDays);
    }

    [Fact]
    public async Task Settling_a_stale_priced_renewal_invoice_does_not_move_the_row()
    {
        // D-042 settle guard, the REJECTING branch (pinned in D-045; the guard was
        // verified in source by two reviews but this branch had no test): the renewal
        // invoice was issued at the PURCHASED version's price before the newer version
        // was published. Paying it settles the invoice and advances the period, but
        // the row must stay on the purchased version's terms — the settle move applies
        // only when the invoice total equals the current terms' price (1500), and this
        // invoice carries the stale price (1000).
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("STALEPRICE", trialDays: 0);
        var planId = plan.Value!.Id;
        var v1 = plan.Value!.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, v1, "staleprice");

        // Renewal invoice issued now, priced from v1 — the only version that exists.
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess);
        Assert.Equal(1000m, renewal.Value!.Total);

        // The plan's terms move on: v2 at 1500 with 7 default grace days.
        await PublishNewVersionAsync(planId, price: 1500m, graceDays: 7);

        var pay = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(renewal.Value.Id,
            "BankTransfer", "REF-STALEPRICE-2", _time.Now.UtcDateTime, 1000m, null, "key-staleprice-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(pay.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(pay.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);

        // Settled and Active for the invoice's own period — but still on v1's terms.
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.Active, row.Status);
        Assert.Equal(renewal.Value.PeriodStartUtc, row.CurrentPeriodStartsAtUtc);
        Assert.Equal(v1, row.PlanVersionId);
        Assert.Equal(1000m, row.AgreedPrice);
        Assert.Equal(3, row.GracePeriodDays);
    }

    [Fact]
    public async Task Custom_agreement_keeps_its_negotiated_price_at_renewal_but_takes_the_new_default_grace()
    {
        // D-042: a platform custom agreement (Assign with an explicit AgreedPrice) is
        // exempt from the PRICE re-snapshot — the negotiated price is the agreement,
        // and the renewal invoice is priced at it — while the version identity and
        // the plan's default grace still move to the current terms like everyone
        // else's. The agreement is recognised from the agreement fields themselves:
        // the stored price differs from the subscribed version's catalogue price.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CUSTOM", trialDays: 0);
        var planId = plan.Value!.Id;
        var v1 = plan.Value.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(tenantId, v1,
            BillingCycle.Monthly, AgreedPrice: 800m, Reason: "Negotiated launch deal"));
        Assert.True(assigned.IsSuccess);
        Assert.Equal(800m, assigned.Value!.AgreedPrice);

        _tenant.Id = tenantId;
        var invoice1 = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(800m, invoice1.Total);
        var pay1 = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice1.Id,
            "BankTransfer", "REF-CUSTOM-1", _time.Now.UtcDateTime, 800m, null, "key-custom-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(pay1.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(pay1.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);

        var v2 = await PublishNewVersionAsync(planId, price: 1500m, graceDays: 7);

        _time.Now = _time.Now.AddMonths(1);
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(800m, row.AgreedPrice);
        Assert.Equal(v2, row.PlanVersionId);
        Assert.Equal(7, row.GracePeriodDays);
        var renewal = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Purpose == "Renewal");
        Assert.Equal(800m, renewal.Total);
    }

    [Fact]
    public async Task Approving_a_stale_invoice_does_not_rewind_the_current_period()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("STALE", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        var invoice1 = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var pay1 = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice1.Id, "BankTransfer", "REF-1", _time.Now.UtcDateTime, 1000m, null, "key-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True((await _service.VerifyPaymentAsync(pay1.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
        var renewal = await _service.RenewAsync();
        var pay2 = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(renewal.Value!.Id, "BankTransfer", "REF-2", _time.Now.UtcDateTime, 1000m, null, "key-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True((await _service.VerifyPaymentAsync(pay2.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
        var periodBefore = (await _service.GetCurrentAsync()).Value!.CurrentPeriodEndsAtUtc;

        // A stale invoice from two periods ago gets settled late (e.g. an offline reconciliation).
        var stale = new CoreKit.Subscription.Domain.SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = _tenant.Id.Value, SubscriptionId = assigned.Value!.Id,
            Number = "DK-STALE-1", OperationKey = "manual:stale-1", Purpose = "Renewal",
            IssuedAtUtc = _time.Now.AddMonths(-2).UtcDateTime, DueAtUtc = _time.Now.AddMonths(-2).UtcDateTime,
            PeriodStartUtc = _time.Now.AddMonths(-2).UtcDateTime, PeriodEndUtc = _time.Now.AddMonths(-1).UtcDateTime,
            Currency = "PKR", Subtotal = 1000m, Total = 1000m, Paid = 0m, Status = InvoiceStatus.Issued
        };
        stale.Lines.Add(new CoreKit.Subscription.Domain.SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = stale.Id, Description = "Stale period", Quantity = 1, UnitPrice = 1000m, Amount = 1000m
        });
        _db.Invoices.Add(stale);
        await _db.SaveChangesAsync();

        var payStale = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(stale.Id, "BankTransfer", "REF-STALE", _time.Now.UtcDateTime, 1000m, null, "key-stale", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payStale.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payStale.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);

        var current = await _service.GetCurrentAsync();
        Assert.Equal(periodBefore, current.Value!.CurrentPeriodEndsAtUtc);
        Assert.Equal(SubscriptionStatus.Active, current.Value.Status);
    }

    [Fact]
    public async Task Payment_reference_cannot_be_reused_for_another_invoice()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("REFUSE", trialDays: 0);
        var tenantA = Guid.NewGuid();
        _tenant.Id = tenantA;
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoiceA = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.True((await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoiceA.Id,
            "Easypaisa", "EFT-123", _time.Now.UtcDateTime, 1000m, null, "key-a", SenderName: "Test Sender", SenderMobile: "03001234567"))).IsSuccess);

        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoiceB = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var reused = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoiceB.Id,
            "Easypaisa", "EFT-123", _time.Now.UtcDateTime, 1000m, null, "key-b", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.False(reused.IsSuccess);
        Assert.Equal("subscription.payment_reference_used", reused.Failure!.Code);
    }

    [Fact]
    public async Task Payment_reference_reuse_is_rejected_regardless_of_case()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("REFCASE", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoiceA = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.True((await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoiceA.Id,
            "Easypaisa", "EFT-123", _time.Now.UtcDateTime, 1000m, null, "key-case-a", SenderName: "Test Sender", SenderMobile: "03001234567"))).IsSuccess);

        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoiceB = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        // Same real-world payment, re-typed in different case (F-02).
        var reused = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoiceB.Id,
            "easypaisa", "eft-123", _time.Now.UtcDateTime, 1000m, null, "key-case-b", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.False(reused.IsSuccess);
        Assert.Equal("subscription.payment_reference_used", reused.Failure!.Code);
    }

    [Fact]
    public async Task Admin_recorded_cash_payment_activates_plan_and_settles_invoice()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CASH", trialDays: 0);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.False(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));

        // One operator action: record the cash received in person (D-029).
        var recorded = await _service.RecordCashPaymentAsync(tenantId,
            new RecordCashPaymentRequest(invoice.Id, 1000m, "Paid at the counter"));

        Assert.True(recorded.IsSuccess);
        Assert.Equal(ManualPaymentStatus.Approved, recorded.Value!.Status);
        Assert.Equal(PaymentSource.PlatformRecorded, recorded.Value.Source);
        Assert.Equal("Cash", recorded.Value.Method);
        Assert.Equal($"CASH-{invoice.Number}", recorded.Value.Reference);
        Assert.Equal("Paid at the counter", recorded.Value.Remarks);
        Assert.Equal(tenantId, recorded.Value.TenantId);
        Assert.Equal(invoice.Number, recorded.Value.InvoiceNumber);
        Assert.Equal("Plan CASH", recorded.Value.PlanName);
        // The acting admin is stamped as the payment's verifier.
        var row = await _db.Payments.SingleAsync(x => x.Id == recorded.Value.Id);
        Assert.Equal(_actor, row.VerifiedBy);
        Assert.NotNull(row.VerifiedAtUtc);
        // The invoice is settled and the plan is active for the invoice's period.
        var paidInvoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(InvoiceStatus.Paid, paidInvoice.Status);
        Assert.Equal(0m, paidInvoice.Outstanding);
        Assert.Equal(SubscriptionStatus.Active, await _entitlements.GetStatusAsync(tenantId));
        Assert.True(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));
        var current = await _service.GetCurrentAsync();
        Assert.Equal(invoice.PeriodEndUtc, current.Value!.CurrentPeriodEndsAtUtc);
    }

    [Fact]
    public async Task Admin_recorded_cash_part_payment_settles_part_and_keeps_rest_owed()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CASHAMT", trialDays: 0);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();

        // MVP-05: exact-amount-only refusal is gone — 999 of 1000 is a
        // recorded part payment; 1 stays owed and nothing activates yet.
        var recorded = await _service.RecordCashPaymentAsync(tenantId, new RecordCashPaymentRequest(invoice.Id, 999m));

        Assert.True(recorded.IsSuccess, recorded.Failure?.Code);
        var after = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(999m, after.Paid);
        Assert.Equal(1m, after.Outstanding);
        Assert.Equal(SubscriptionStatus.Pending, await _entitlements.GetStatusAsync(tenantId));
    }

    [Fact]
    public async Task Admin_recorded_cash_payment_rejects_a_settled_invoice_and_another_tenants_invoice()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CASHDONE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.True((await _service.RecordCashPaymentAsync(tenantId, new RecordCashPaymentRequest(invoice.Id, 1000m))).IsSuccess);

        // Repeating the exact-full recording is an idempotent
        // replay of the recorded payment, never a duplicate.
        var again = await _service.RecordCashPaymentAsync(tenantId, new RecordCashPaymentRequest(invoice.Id, 1000m));
        Assert.True(again.IsSuccess, again.Failure?.Code);
        Assert.Single(await _db.Payments.Where(x => x.TenantId == tenantId).ToListAsync());
        // A different amount on the settled invoice still rejects.
        var different = await _service.RecordCashPaymentAsync(tenantId, new RecordCashPaymentRequest(invoice.Id, 500m));
        Assert.False(different.IsSuccess);
        Assert.Equal("subscription.invoice_settled", different.Failure!.Code);

        // An invoice id quoted under a different tenant is simply not found.
        var stranger = await _service.RecordCashPaymentAsync(Guid.NewGuid(), new RecordCashPaymentRequest(invoice.Id, 1000m));
        Assert.False(stranger.IsSuccess);
        Assert.Equal("subscription.invoice_not_found", stranger.Failure!.Code);
    }

    [Fact]
    public async Task Admin_recorded_cash_payment_does_not_bypass_a_pending_tenant_payment()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("CASHPEND", trialDays: 0);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "TXN-PENDING", _time.Now.UtcDateTime, 1000m, null, "key-cash-pending", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);

        var recorded = await _service.RecordCashPaymentAsync(tenantId, new RecordCashPaymentRequest(invoice.Id, 1000m));

        Assert.False(recorded.IsSuccess);
        Assert.Equal("subscription.payment_pending", recorded.Failure!.Code);
        // The pending submission is untouched and still verifies through the normal path.
        Assert.True((await _service.VerifyPaymentAsync(submitted.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
    }

    [Fact]
    public async Task Pending_review_queue_identifies_the_payer_and_payment_sources_are_stamped()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("QUEUE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "Easypaisa", "EFT-QUEUE", _time.Now.UtcDateTime, 1000m, null, "key-queue", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);
        Assert.Equal(PaymentSource.TenantSubmitted, submitted.Value!.Source);

        // G-1: the operator queue shows whose payment it is, for which invoice and plan.
        var pending = await _service.ListPendingPaymentsAsync(1, 10);
        var item = pending.Items.Single();
        Assert.Equal(tenantId, item.TenantId);
        Assert.Equal(invoice.Number, item.InvoiceNumber);
        Assert.Equal("Plan QUEUE", item.PlanName);
        Assert.Equal(PaymentSource.TenantSubmitted, item.Source);
    }

    // D-040: the platform payments-due report. Invoices are created through the normal
    // tenant flow, then their due date / paid amount / status are adjusted directly on
    // the row so each scenario is exact — the report itself is read-only.
    private async Task<InvoiceDto> CreateInvoiceForTenantAsync(Guid tenantId, Guid planVersionId)
    {
        _tenant.Id = tenantId;
        var result = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, planVersionId, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(result.IsSuccess);
        return (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
    }

    private async Task SetInvoiceAsync(Guid invoiceId, DateTime dueAtUtc, decimal paid, InvoiceStatus status)
    {
        var row = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == invoiceId);
        row.DueAtUtc = dueAtUtc; row.Paid = paid; row.Status = status;
        await _db.SaveChangesAsync();
    }

    // D-041 setup: a paid-up Active subscription for the tenant — plan requested, the
    // initial invoice submitted and operator-verified (the D-029 activation path).
    private async Task ActivatePaidSubscriptionAsync(Guid tenantId, Guid planVersionId, string key)
    {
        _tenant.Id = tenantId;
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, planVersionId, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", $"REF-{key}", _time.Now.UtcDateTime, 1000m, null, $"key-{key}", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
        var current = await _service.GetCurrentAsync();
        Assert.Equal(SubscriptionStatus.Active, current.Value!.Status);
    }

    [Fact]
    public async Task Due_payments_report_lists_open_invoices_across_tenants()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("DUEALL", trialDays: 0);
        var versionId = plan.Value!.PublishedVersionId!.Value;
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var invoiceA = await CreateInvoiceForTenantAsync(tenantA, versionId);
        var invoiceB = await CreateInvoiceForTenantAsync(tenantB, versionId);
        var now = _time.Now.UtcDateTime;
        await SetInvoiceAsync(invoiceA.Id, now.AddDays(-5), 0m, InvoiceStatus.Overdue);
        await SetInvoiceAsync(invoiceB.Id, now.AddDays(3), 0m, InvoiceStatus.Issued);

        var due = await _service.ListDuePaymentsAsync(1, 10);

        Assert.Equal(2, due.TotalCount);
        var a = due.Items.Single(x => x.TenantId == tenantA);
        Assert.Equal(invoiceA.Id, a.InvoiceId);
        Assert.Equal(invoiceA.Number, a.InvoiceNumber);
        Assert.Equal(1000m, a.Total);
        Assert.Equal(0m, a.Paid);
        Assert.Equal(1000m, a.AmountDue);
        Assert.True(a.IsOverdue);
        Assert.Equal(5, a.DaysOverdue);
        var b = due.Items.Single(x => x.TenantId == tenantB);
        Assert.Equal(1000m, b.AmountDue);
        Assert.False(b.IsOverdue);
        Assert.Equal(0, b.DaysOverdue);
    }

    [Fact]
    public async Task Due_payments_report_excludes_settled_void_and_draft_invoices()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("DUEEXC", trialDays: 0);
        var versionId = plan.Value!.PublishedVersionId!.Value;
        var now = _time.Now.UtcDateTime;
        var paidInvoice = await CreateInvoiceForTenantAsync(Guid.NewGuid(), versionId);
        var voidInvoice = await CreateInvoiceForTenantAsync(Guid.NewGuid(), versionId);
        var draftInvoice = await CreateInvoiceForTenantAsync(Guid.NewGuid(), versionId);
        await SetInvoiceAsync(paidInvoice.Id, now.AddDays(-2), 1000m, InvoiceStatus.Paid);
        await SetInvoiceAsync(voidInvoice.Id, now.AddDays(-2), 0m, InvoiceStatus.Void);
        await SetInvoiceAsync(draftInvoice.Id, now.AddDays(-2), 0m, InvoiceStatus.Draft);

        var due = await _service.ListDuePaymentsAsync(1, 10);

        Assert.Equal(0, due.TotalCount);
        Assert.Empty(due.Items);
    }

    [Fact]
    public async Task Due_payments_report_shows_the_partial_balance_as_amount_due()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("DUEPART", trialDays: 0);
        var invoice = await CreateInvoiceForTenantAsync(Guid.NewGuid(), plan.Value!.PublishedVersionId!.Value);
        // Partial fixture is Paid=100 of Total=1000 (not 400): EF Core stores SQLite
        // decimals as TEXT, so the CK_SUB_Invoices_Balance comparison is lexicographic
        // in this harness — "400" sorts after "1000" and trips the check, while "100"
        // orders correctly under both text and numeric semantics. On PostgreSQL the
        // columns are numeric and any partial value is fine (D-047).
        await SetInvoiceAsync(invoice.Id, _time.Now.UtcDateTime.AddDays(-1), 100m, InvoiceStatus.Overdue);

        var due = await _service.ListDuePaymentsAsync(1, 10);

        var item = due.Items.Single();
        Assert.Equal(1000m, item.Total);
        Assert.Equal(100m, item.Paid);
        Assert.Equal(900m, item.AmountDue);
        Assert.True(item.IsOverdue);
        Assert.Equal(1, item.DaysOverdue);
    }

    [Fact]
    public async Task Due_payments_report_orders_most_overdue_first()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("DUEORD", trialDays: 0);
        var versionId = plan.Value!.PublishedVersionId!.Value;
        var now = _time.Now.UtcDateTime;
        var latest = await CreateInvoiceForTenantAsync(Guid.NewGuid(), versionId);
        var earliest = await CreateInvoiceForTenantAsync(Guid.NewGuid(), versionId);
        var middle = await CreateInvoiceForTenantAsync(Guid.NewGuid(), versionId);
        await SetInvoiceAsync(latest.Id, now.AddDays(7), 0m, InvoiceStatus.Issued);
        await SetInvoiceAsync(earliest.Id, now.AddDays(-10), 0m, InvoiceStatus.Overdue);
        await SetInvoiceAsync(middle.Id, now.AddDays(-2), 0m, InvoiceStatus.Overdue);

        var due = await _service.ListDuePaymentsAsync(1, 10);

        Assert.Equal(new[] { earliest.Id, middle.Id, latest.Id }, due.Items.Select(x => x.InvoiceId).ToArray());
    }

    [Fact]
    public async Task Grace_extension_while_past_due_shifts_the_grace_end_and_accumulates()
    {
        // D-041: extending a subscription that is already in grace moves its grace end
        // by the granted days, and repeated grants accumulate on GraceExtensionDays.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACEPAST", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "gracepast");

        _time.Now = _time.Now.AddMonths(1).AddDays(1); // 2027-01-04: first period over, unpaid
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var pastDue = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.PastDue, pastDue.Status);
        // Period start 2027-01-02 (D-043 fixed 30-day cycle from 2026-12-03) + the plan's 3 grace days.
        Assert.Equal(new DateTime(2027, 1, 5, 10, 0, 0, DateTimeKind.Utc), pastDue.GraceEndsAtUtc);

        var extended = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(5, "Owner is travelling; give the store more time."));
        Assert.True(extended.IsSuccess);
        Assert.Equal(5, extended.Value!.GraceExtensionDays);
        Assert.Equal(new DateTime(2027, 1, 10, 10, 0, 0, DateTimeKind.Utc), extended.Value.GraceEndsAtUtc);

        var extendedAgain = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(2, "Still arranging the transfer."));
        Assert.True(extendedAgain.IsSuccess);
        Assert.Equal(7, extendedAgain.Value!.GraceExtensionDays);
        Assert.Equal(new DateTime(2027, 1, 12, 10, 0, 0, DateTimeKind.Utc), extendedAgain.Value.GraceEndsAtUtc);

        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.Operation == "subscription.grace_extended").ToListAsync();
        Assert.Equal(2, audit.Count);
        Assert.Contains(audit, x => x.Reason != null && x.Reason.Contains("accumulated extension is now 7"));
    }

    [Fact]
    public async Task Grace_extension_while_active_applies_when_grace_next_begins()
    {
        // D-041: an extension granted while Active has no grace end to shift; the days
        // wait on the subscription and the lifecycle adds them when grace begins.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACEACT", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "graceact");

        var extended = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(4, "Festival season cash-flow cover."));
        Assert.True(extended.IsSuccess);
        Assert.Equal(4, extended.Value!.GraceExtensionDays);
        Assert.Null(extended.Value.GraceEndsAtUtc);

        _time.Now = _time.Now.AddMonths(1).AddDays(1);
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var pastDue = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.PastDue, pastDue.Status);
        // Period start 2027-01-02 (D-043 fixed 30-day cycle) + plan grace 3 + extension 4.
        Assert.Equal(new DateTime(2027, 1, 9, 10, 0, 0, DateTimeKind.Utc), pastDue.GraceEndsAtUtc);
    }

    [Fact]
    public async Task Entitlement_reader_honours_the_extended_grace()
    {
        // D-041: inside the extended window — past the ORIGINAL grace end — the reader
        // still reports the subscription entitled; past the extended end it does not.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACEREAD", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "graceread");

        _time.Now = _time.Now.AddMonths(1).AddDays(1); // PastDue; original grace ends 2027-01-06
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var extended = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(5, "More time granted by the platform."));
        Assert.True(extended.IsSuccess); // grace now ends 2027-01-11

        _time.Now = new DateTimeOffset(2027, 1, 8, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(SubscriptionStatus.PastDue, await _entitlements.GetStatusAsync(tenantId));
        Assert.True(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));

        _time.Now = new DateTimeOffset(2027, 1, 12, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(SubscriptionStatus.Expired, await _entitlements.GetStatusAsync(tenantId));
        Assert.False(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));
    }

    [Fact]
    public async Task Grace_extension_rejects_a_cancelled_subscription()
    {
        // D-041: cancellation is final for this lever — it is the one status that stays
        // rejected now that expired subscriptions may be extended.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACECXL", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var cancelled = await _service.RequestCancellationAsync(new CancelSubscriptionRequest(AtPeriodEnd: false));
        Assert.True(cancelled.IsSuccess);
        Assert.Equal(SubscriptionStatus.Cancelled, cancelled.Value!.Status);

        var rejected = await _service.ExtendGracePeriodAsync(_tenant.Id.Value,
            new ExtendGracePeriodRequest(10, "Please reopen grace."));
        Assert.False(rejected.IsSuccess);
        Assert.Equal("subscription.grace_extension_not_allowed", rejected.Failure!.Code);
        Assert.Equal(409, rejected.Failure.HttpStatus);
    }

    [Fact]
    public async Task Grace_extension_revives_an_expired_subscription_into_grace()
    {
        // D-041 (owner's decision): an extension granted to an EXPIRED subscription
        // revives it into grace — PastDue with a fresh window of the granted days from
        // the grant moment — instead of adding days to a grace end that is long past.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACEREV", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "gracerev");

        _time.Now = _time.Now.AddMonths(1).AddDays(1); // PastDue; grace ends 2027-01-06
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        _time.Now = new DateTimeOffset(2027, 1, 7, 10, 0, 0, TimeSpan.Zero); // grace over
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var expired = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.Expired, expired.Status);
        Assert.False(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));

        var revived = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(6, "Owner returned; reopen the store's grace."));
        Assert.True(revived.IsSuccess);
        Assert.Equal(SubscriptionStatus.PastDue, revived.Value!.Status);
        Assert.Equal(6, revived.Value.GraceExtensionDays);
        Assert.Equal(_time.Now.AddDays(6).UtcDateTime, revived.Value.GraceEndsAtUtc);

        // The reader treats the revived subscription as in-grace, and the lifecycle
        // sweep leaves it alone while the fresh window is running.
        Assert.True(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        var still = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.PastDue, still.Status);
    }

    [Fact]
    public async Task Grace_extension_is_consumed_when_a_past_due_subscription_pays()
    {
        // D-041 consume-once (owner's decision after the independent review): paying
        // out of grace ends the episode that used the extension, so the accumulated
        // days are spent — the counter resets instead of lengthening every future
        // grace window forever.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACEPAY", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "gracepay");

        _time.Now = _time.Now.AddMonths(1).AddDays(1); // PastDue; grace ends 2027-01-05 (D-043 cycle)
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var extended = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(5, "Give the store time to arrange the transfer."));
        Assert.True(extended.IsSuccess);
        Assert.Equal(5, extended.Value!.GraceExtensionDays);

        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single(x => x.Status == InvoiceStatus.Issued);
        // Distinct reference + idempotency key from the activation payment (D-047):
        // reusing them on a different invoice is a correct idempotency conflict.
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "REF-GRACEPAY-RENEWAL", _time.Now.UtcDateTime, invoice.Total, null, "key-gracepay-renewal", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);

        var current = await _service.GetCurrentAsync();
        Assert.Equal(SubscriptionStatus.Active, current.Value!.Status);
        Assert.Equal(0, current.Value.GraceExtensionDays);
    }

    [Fact]
    public async Task Revived_grace_lapsing_expires_the_subscription_and_resets_the_extension()
    {
        // D-041 consume-once: a revived subscription whose fresh grace window runs out
        // unpaid is expired by the sweep, and the revival grant is spent with the
        // episode — the row rests at zero, ready for any future grant to start fresh.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACELAPSE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "gracelapse");

        _time.Now = _time.Now.AddMonths(1).AddDays(1); // PastDue; grace ends 2027-01-06
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        _time.Now = new DateTimeOffset(2027, 1, 7, 10, 0, 0, TimeSpan.Zero); // grace over
        Assert.True(await _service.ProcessDueAsync(50) > 0); // Expired

        var revived = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(6, "Owner returned; reopen the store's grace."));
        Assert.True(revived.IsSuccess);
        Assert.Equal(6, revived.Value!.GraceExtensionDays); // revived window ends 2027-01-13

        _time.Now = _time.Now.AddDays(7); // 2027-01-14: the revived window has lapsed
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.Expired, row.Status);
        Assert.Equal(0, row.GraceExtensionDays);
    }

    [Fact]
    public async Task Banked_extension_survives_an_on_time_renewal_and_applies_at_the_first_grace()
    {
        // D-041 consume-once: a grant banked while Active is NOT spent by an ordinary
        // renewal that never enters grace (settlement runs with prior status Active);
        // it persists and is picked up when the first grace episode actually begins.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACEBANK", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "gracebank");

        var granted = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(4, "Banked cover for a hard month ahead."));
        Assert.True(granted.IsSuccess);
        Assert.Equal(4, granted.Value!.GraceExtensionDays);

        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess);
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(renewal.Value!.Id,
            "BankTransfer", "REF-GRACEBANK-RENEWAL", _time.Now.UtcDateTime, renewal.Value.Total, null, "key-gracebank-renewal", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
        var current = await _service.GetCurrentAsync();
        Assert.Equal(SubscriptionStatus.Active, current.Value!.Status);
        Assert.Equal(4, current.Value.GraceExtensionDays); // untouched by the on-time renewal

        // Run past the renewed period's end (2027-02-01, D-043 fixed 30-day cycles)
        // unpaid: the first grace episode begins and the banked days join the
        // plan's grace days.
        _time.Now = new DateTimeOffset(2027, 2, 4, 10, 0, 0, TimeSpan.Zero);
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var pastDue = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.PastDue, pastDue.Status);
        // Period start 2027-02-01 + plan grace 3 + banked extension 4.
        Assert.Equal(new DateTime(2027, 2, 8, 10, 0, 0, DateTimeKind.Utc), pastDue.GraceEndsAtUtc);
        Assert.Equal(4, pastDue.GraceExtensionDays); // episode running — not yet consumed
    }

    [Fact]
    public async Task New_grant_after_consumption_accumulates_from_zero()
    {
        // D-041 consume-once: once an episode has spent a grant, the next grant starts
        // from zero — it does not stack on top of the consumed total.
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACEFRESH", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "gracefresh");

        _time.Now = _time.Now.AddMonths(1).AddDays(1); // PastDue
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        var first = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(5, "First rescue."));
        Assert.True(first.IsSuccess);
        Assert.Equal(5, first.Value!.GraceExtensionDays);

        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single(x => x.Status == InvoiceStatus.Issued);
        // Distinct reference + idempotency key from the activation payment (D-047).
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "REF-GRACEFRESH-RENEWAL", _time.Now.UtcDateTime, invoice.Total, null, "key-gracefresh-renewal", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
        var settled = await _service.GetCurrentAsync();
        Assert.Equal(SubscriptionStatus.Active, settled.Value!.Status);
        Assert.Equal(0, settled.Value.GraceExtensionDays); // consumed by the ended episode

        var second = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(3, "A second, separate difficulty."));
        Assert.True(second.IsSuccess);
        Assert.Equal(3, second.Value!.GraceExtensionDays); // 3, not 5 + 3
    }

    [Fact]
    public async Task Grace_extension_validates_days_reason_and_existence()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("GRACEVAL", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "graceval");

        var zero = await _service.ExtendGracePeriodAsync(tenantId, new ExtendGracePeriodRequest(0, "Reason."));
        Assert.False(zero.IsSuccess);
        Assert.Equal("subscription.grace_extension_days_invalid", zero.Failure!.Code);

        var tooMany = await _service.ExtendGracePeriodAsync(tenantId, new ExtendGracePeriodRequest(91, "Reason."));
        Assert.False(tooMany.IsSuccess);
        Assert.Equal("subscription.grace_extension_days_invalid", tooMany.Failure!.Code);

        var noReason = await _service.ExtendGracePeriodAsync(tenantId, new ExtendGracePeriodRequest(10, "  "));
        Assert.False(noReason.IsSuccess);
        Assert.Equal("subscription.grace_extension_reason_required", noReason.Failure!.Code);

        var longReason = await _service.ExtendGracePeriodAsync(tenantId, new ExtendGracePeriodRequest(10, new string('x', 501)));
        Assert.False(longReason.IsSuccess);
        Assert.Equal("subscription.grace_extension_reason_required", longReason.Failure!.Code);

        var missing = await _service.ExtendGracePeriodAsync(Guid.NewGuid(), new ExtendGracePeriodRequest(10, "Nobody home."));
        Assert.False(missing.IsSuccess);
        Assert.Equal("subscription.not_found", missing.Failure!.Code);

        // None of the rejected calls touched the subscription.
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(0, row.GraceExtensionDays);
        Assert.Null(row.GraceEndsAtUtc);
    }

    [Fact]
    public async Task Plan_with_current_subscriptions_cannot_be_archived()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("INUSE", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));

        var archived = await _service.SetPlanStatusAsync(plan.Value.Id, PlanStatus.Archived);
        Assert.False(archived.IsSuccess);
        Assert.Equal("subscription.plan_in_use", archived.Failure!.Code);
    }

    [Fact]
    public async Task Plan_create_rejects_prices_with_more_than_two_decimal_places()
    {
        // The scale leg of the money standard (D-100): numeric(18,2) storage
        // would silently round 1000.001 to 1000.00 — the price entered would
        // not be the price stored. Rejected, never rounded.
        await AddFeaturesAsync();

        var created = await _service.CreatePlanAsync(new CreatePlanRequest("SCALEPRICE", "Scale price", null,
            PlanVisibility.Public, 1, false, 1000.001m, 10000m, "PKR", 0, 3,
            new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10) }));

        Assert.False(created.IsSuccess);
        Assert.Equal("subscription.validation", created.Failure!.Code);
        Assert.Equal("Prices must have at most two decimal places.", created.Failure.Message);
        Assert.Equal(0, await _db.Plans.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Assign_rejects_an_agreed_price_with_more_than_two_decimal_places()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("AGREEDSCALE", trialDays: 0);
        _tenant.Id = Guid.NewGuid();

        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, AgreedPrice: 999.999m));

        Assert.False(assigned.IsSuccess);
        Assert.Equal("subscription.validation", assigned.Failure!.Code);
        Assert.Equal("The agreed price must have at most two decimal places.", assigned.Failure.Message);
        Assert.Equal(0, await _db.Subscriptions.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Draft_update_rejects_prices_with_more_than_two_decimal_places()
    {
        // The draft-update path carries its own money-standard re-check
        // (D-100): an over-scale price is rejected there too, and the stored
        // draft keeps the prices it had — the rejection persists nothing.
        await AddFeaturesAsync();
        var created = await _service.CreatePlanAsync(new CreatePlanRequest("DRAFTSCALE", "Draft scale", null,
            PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10) }));
        Assert.True(created.IsSuccess);
        var planId = created.Value!.Id;

        var updated = await _service.UpdateDraftAsync(planId, DraftRequest(price: 1500.001m));

        Assert.False(updated.IsSuccess);
        Assert.Equal("subscription.validation", updated.Failure!.Code);
        Assert.Equal("Prices must have at most two decimal places.", updated.Failure.Message);
        var plan = await _db.Plans.IgnoreQueryFilters().Include(x => x.Versions)
            .SingleAsync(x => x.Id == planId);
        var draft = plan.Versions.Single(x => x.Status == PlanStatus.Draft);
        Assert.Equal(1000m, draft.MonthlyPrice);
        Assert.Equal(10000m, draft.AnnualPrice);
    }

    // Publishes the next version of an existing plan with the given monthly price and
    // grace days, effective immediately, and returns the new version's id (D-042 tests).
    private async Task<Guid> PublishNewVersionAsync(Guid planId, decimal price, int graceDays, decimal staffLimit = 10)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var draft = await _service.CreateNextDraftAsync(planId);
        Assert.True(draft.IsSuccess);
        var updated = await _service.UpdateDraftAsync(planId, new UpdateDraftPlanRequest(
            "Updated plan", null, PlanVisibility.Public, 1, false, price, price * 10,
            "PKR", 0, graceDays, PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: staffLimit) })));
        Assert.True(updated.IsSuccess);
        var published = await _service.PublishAsync(planId, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);
        return published.Value!.PublishedVersionId!.Value;
    }

    private async Task AddFeaturesAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("store.max_employees_per_branch", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
    }

    private async Task<SubscriptionResult<PlanDto>> CreatePublishedPlanAsync(string code, int trialDays, decimal monthlyPrice = 1000m)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null, PlanVisibility.Public,
            1, false, monthlyPrice, monthlyPrice * 10, "PKR", trialDays, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10) })));
        if (!created.IsSuccess) return created;
        return await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
    }

    private static UpdateDraftPlanRequest DraftRequest(decimal price)
        => new("Updated plan", null, PlanVisibility.Public, 1, false, price, price * 10,
            "PKR", 5, 3, PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10) }));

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
