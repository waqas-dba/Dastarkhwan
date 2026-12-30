using System.Data.Common;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// Plan &amp; Bills B1/B2 (owner-approved 2026-12-11): the two tenant escape
/// hatches — DELETE /subscription/plan-change (CancelPendingPlanChangeAsync)
/// clears a scheduled plan change before it applies, and
/// POST /subscription/cancellation/undo (UndoScheduledCancellationAsync)
/// clears a cancellation still scheduled in the future. Both resolve the
/// caller's OWN current subscription only, re-check subscription.manage in
/// the service (fresh, like the sibling tenant writes), audit, and never
/// resurrect a Cancelled/Expired episode. Invoice interaction: cancelling
/// a change voids its pre-issued PlanChange bill (refusing while a payment
/// for it is under review), and a bill voided by a since-undone
/// cancellation is reissued fresh on renewal, never handed back void.
/// </summary>
public sealed class SubscriptionPlanBillsEscapeTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionPlanBillsEscapeTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    // ---------------- B1: cancel pending plan change ----------------

    [Fact]
    public async Task Cancelling_a_pending_change_clears_every_marker_and_changes_nothing_else()
    {
        var (basic, pro) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        var before = await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-change");
        var scheduled = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly, Reason: "moving up"));
        Assert.True(scheduled.IsSuccess);
        Assert.Equal("Pending", scheduled.Value!.PendingPlanChangeStatus);
        Assert.Equal(pro, scheduled.Value.PendingPlanVersionId);
        Assert.NotNull(scheduled.Value.PendingPlanName);
        Assert.Equal(BillingCycle.Monthly, scheduled.Value.PendingBillingCycle);
        // D-175 upgrade: effective on verified payment, no date.
        Assert.Equal(PendingChangeKinds.Upgrade, scheduled.Value.PendingChangeKind);
        Assert.NotNull(scheduled.Value.PendingChangeInvoiceId);
        Assert.Null(scheduled.Value.PendingChangeAtUtc);
        Assert.NotNull(scheduled.Value.PendingChangeRequestedAtUtc);

        var cancelled = await _service.CancelPendingPlanChangeAsync();

        Assert.True(cancelled.IsSuccess);
        // The summary reflects the cleared markers…
        Assert.Null(cancelled.Value!.PendingPlanVersionId);
        Assert.Null(cancelled.Value.PendingPlanName);
        Assert.Null(cancelled.Value.PendingBillingCycle);
        Assert.Null(cancelled.Value.PendingChangeAtUtc);
        Assert.Null(cancelled.Value.PendingChangeRequestedAtUtc);
        Assert.Null(cancelled.Value.PendingPlanChangeStatus);
        // …and nothing else moved: same episode, status, period, price, cycle
        // and entitlements as before the change was ever scheduled.
        Assert.Equal(before.Id, cancelled.Value.Id);
        Assert.Equal(before.Status, cancelled.Value.Status);
        Assert.Equal(before.PlanVersionId, cancelled.Value.PlanVersionId);
        Assert.Equal(before.BillingCycle, cancelled.Value.BillingCycle);
        Assert.Equal(before.AgreedPrice, cancelled.Value.AgreedPrice);
        Assert.Equal(before.CurrentPeriodEndsAtUtc, cancelled.Value.CurrentPeriodEndsAtUtc);
        Assert.Equal(
            before.Entitlements.Select(x => (x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited)),
            cancelled.Value.Entitlements.Select(x => (x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited)));
        Assert.Null(cancelled.Value.CancelAtUtc);

        // The stored row agrees, and exactly one audit entry records the escape.
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Null(row.PendingPlanVersionId);
        Assert.Null(row.PendingBillingCycle);
        Assert.Null(row.PendingChangeAtUtc);
        Assert.Null(row.PendingChangeRequestedAtUtc);
        Assert.Null(row.TermsReason); // the withdrawn change's reason goes with it
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "subscription.plan_change_cancelled").ToListAsync();
        var entry = Assert.Single(audit);
        Assert.Equal(tenantId, entry.TenantId);
        Assert.Equal("subscription", entry.EntityType);
        Assert.Equal(row.Id.ToString("N"), entry.EntityId);

        // A second cancel has nothing left to cancel.
        var again = await _service.CancelPendingPlanChangeAsync();
        Assert.False(again.IsSuccess);
        Assert.Equal("subscription.no_pending_change", again.Failure!.Code);
        Assert.Equal(409, again.Failure.HttpStatus);
    }

    [Fact]
    public async Task Cancelling_with_no_pending_change_is_a_conflict_and_writes_no_audit()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-nochange");

        var result = await _service.CancelPendingPlanChangeAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.no_pending_change", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        Assert.Empty(await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "subscription.plan_change_cancelled").ToListAsync());
    }

    [Fact]
    public async Task Cancelling_a_pending_change_without_a_current_subscription_is_not_found()
    {
        await CreatePlansAsync();
        _tenant.Id = Guid.NewGuid(); // never subscribed

        var result = await _service.CancelPendingPlanChangeAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Cancelling_a_pending_change_never_touches_an_ended_episode()
    {
        var (basic, pro) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-ended-change");
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);
        // The episode ends with the markers still recorded (direct row edit:
        // the cancellation path clears them, so only legacy/direct data — or
        // an expiry the sweep finalised first — reaches this state).
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        row.Status = SubscriptionStatus.Expired;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var result = await _service.CancelPendingPlanChangeAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
        var after = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.Expired, after.Status);
        Assert.Equal(pro, after.PendingPlanVersionId); // untouched, not resurrected
    }

    // ---------------- B2: undo scheduled cancellation ----------------

    [Fact]
    public async Task Undoing_a_scheduled_cancellation_clears_it_and_the_subscription_continues()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        var before = await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-undo");
        var scheduled = await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true, Reason: "closing down"));
        Assert.True(scheduled.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, scheduled.Value!.Status);
        Assert.NotNull(scheduled.Value.CancelAtUtc);
        // A stale CancelledAtUtc (legacy/direct data) must not survive the
        // undo claiming the continuing episode already ended.
        var stale = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        stale.CancelledAtUtc = _time.Now.UtcDateTime;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var undone = await _service.UndoScheduledCancellationAsync();

        Assert.True(undone.IsSuccess);
        Assert.Null(undone.Value!.CancelAtUtc);
        Assert.Equal(before.Id, undone.Value.Id);
        Assert.Equal(SubscriptionStatus.Active, undone.Value.Status);
        Assert.Equal(before.CurrentPeriodEndsAtUtc, undone.Value.CurrentPeriodEndsAtUtc);
        Assert.Equal(before.AgreedPrice, undone.Value.AgreedPrice);

        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Null(row.CancelAtUtc);
        Assert.Null(row.CancellationReason); // no stale reason for a later cancellation
        Assert.Null(row.CancelledAtUtc);
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "subscription.cancellation_undone").ToListAsync();
        var entry = Assert.Single(audit);
        Assert.Equal(tenantId, entry.TenantId);
        Assert.Equal("subscription", entry.EntityType);
        Assert.Equal(row.Id.ToString("N"), entry.EntityId);

        // The subscription renews again — the scheduled-cancellation bar is gone.
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess);

        // A second undo has nothing left to undo.
        var again = await _service.UndoScheduledCancellationAsync();
        Assert.False(again.IsSuccess);
        Assert.Equal("subscription.no_scheduled_cancellation", again.Failure!.Code);
        Assert.Equal(409, again.Failure.HttpStatus);
    }

    [Fact]
    public async Task Undoing_with_no_scheduled_cancellation_is_a_conflict_and_writes_no_audit()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-nocancel");

        var result = await _service.UndoScheduledCancellationAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.no_scheduled_cancellation", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        Assert.Empty(await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "subscription.cancellation_undone").ToListAsync());
    }

    [Fact]
    public async Task Undoing_without_a_current_subscription_is_not_found()
    {
        await CreatePlansAsync();
        _tenant.Id = Guid.NewGuid(); // never subscribed

        var result = await _service.UndoScheduledCancellationAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Undo_is_refused_once_the_cancellation_date_has_been_reached()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-reached");
        Assert.True((await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true))).IsSuccess);
        // Time passes the cancellation date before the sweep finalises the
        // episode: the row is still in the current set, but the date is no
        // longer in the future, so the undo must refuse rather than revive.
        _time.Now = _time.Now.AddDays(31);

        var result = await _service.UndoScheduledCancellationAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.no_scheduled_cancellation", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.NotNull(row.CancelAtUtc); // untouched; the sweep still finalises it
    }

    [Fact]
    public async Task Undo_never_resurrects_a_cancelled_or_expired_episode()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-final");
        Assert.True((await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: false))).IsSuccess);

        var cancelled = await _service.UndoScheduledCancellationAsync();
        Assert.False(cancelled.IsSuccess);
        Assert.Equal("subscription.not_found", cancelled.Failure!.Code);
        Assert.Equal(404, cancelled.Failure.HttpStatus);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.Cancelled, row.Status);
        Assert.NotNull(row.CancelledAtUtc);

        // Same for an Expired episode carrying a (legacy/direct-data) future
        // CancelAtUtc: outside the current set, never revived.
        row.Status = SubscriptionStatus.Expired;
        row.CancelAtUtc = _time.Now.UtcDateTime.AddDays(10);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var expired = await _service.UndoScheduledCancellationAsync();
        Assert.False(expired.IsSuccess);
        Assert.Equal("subscription.not_found", expired.Failure!.Code);
        var after = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.Expired, after.Status);
        Assert.NotNull(after.CancelAtUtc);
    }

    // -------- invoice interaction: voided bills must not strand the tenant --------

    [Fact]
    public async Task Cancelling_a_change_voids_its_preissued_bill_and_renewal_reissues_at_the_current_price()
    {
        var (basic, pro) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-void-change");
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);
        // Renewing early pre-issues the next period's bill priced from the
        // pending (Pro) plan.
        var preIssued = await _service.RenewAsync();
        Assert.True(preIssued.IsSuccess);
        Assert.Equal(2000m, preIssued.Value!.Total);
        Assert.Equal(InvoiceStatus.Issued, preIssued.Value.Status);
        var preIssuedRow = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == preIssued.Value.Id);
        Assert.Equal("PlanChange", preIssuedRow.Purpose);

        Assert.True((await _service.CancelPendingPlanChangeAsync()).IsSuccess);

        // The Pro-priced bill is void (and audited as such), not left payable.
        _db.ChangeTracker.Clear();
        var voided = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == preIssued.Value.Id);
        Assert.Equal(InvoiceStatus.Void, voided.Status);
        Assert.Contains(await _db.AuditLogs.IgnoreQueryFilters()
                .Where(x => x.Operation == "invoice.voided").ToListAsync(),
            x => x.EntityId == preIssued.Value.Id.ToString("N"));

        // Renewing again reissues a fresh payable bill at the CURRENT
        // (Basic) plan's price — new id and number, not the void row.
        var reissued = await _service.RenewAsync();
        Assert.True(reissued.IsSuccess);
        Assert.NotEqual(preIssued.Value.Id, reissued.Value!.Id);
        Assert.NotEqual(preIssued.Value.Number, reissued.Value.Number);
        Assert.Equal(1000m, reissued.Value.Total);
        Assert.Equal(InvoiceStatus.Issued, reissued.Value.Status);
        var reissuedRow = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == reissued.Value.Id);
        Assert.Equal("Renewal", reissuedRow.Purpose);
        // D-175: the voided bill was the upgrade invoice (its own
        // operation key), so the renewal bill is a fresh cycle bill,
        // not a reissue of the upgrade key.

        // Idempotency preserved: renewing once more returns the same live
        // bill rather than minting another.
        var again = await _service.RenewAsync();
        Assert.True(again.IsSuccess);
        Assert.Equal(reissued.Value.Id, again.Value!.Id);
    }

    [Fact]
    public async Task Cancelling_a_change_is_refused_while_a_payment_for_its_bill_is_being_checked()
    {
        var (basic, pro) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-pending-pay");
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);
        var preIssued = await _service.RenewAsync();
        Assert.True(preIssued.IsSuccess);
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            preIssued.Value!.Id, "BankTransfer", "REF-escape-pending-pay-2",
            _time.Now.UtcDateTime, preIssued.Value.Total, null, "escape-pending-pay-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);

        var result = await _service.CancelPendingPlanChangeAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.payment_pending", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        // Nothing moved: markers intact, bill still payable, payment still
        // awaiting its decision (not expired by a void).
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(pro, row.PendingPlanVersionId);
        Assert.Equal(PendingChangeKinds.Upgrade, row.PendingChangeKind);
        var invoice = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == preIssued.Value.Id);
        Assert.Equal(InvoiceStatus.Issued, invoice.Status);
        var storedPayment = await _db.Payments.IgnoreQueryFilters().SingleAsync(x => x.Id == payment.Value!.Id);
        Assert.Equal(ManualPaymentStatus.PendingReview, storedPayment.Status);
        Assert.Empty(await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "subscription.plan_change_cancelled").ToListAsync());
    }

    [Fact]
    public async Task Undoing_a_cancellation_lets_renewal_reissue_the_bill_the_cancellation_voided()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-undo-reissue");
        // Pre-issue the renewal bill, then schedule cancellation at period
        // end: the cancellation voids that bill.
        var preIssued = await _service.RenewAsync();
        Assert.True(preIssued.IsSuccess);
        Assert.Equal(1000m, preIssued.Value!.Total);
        Assert.True((await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true))).IsSuccess);
        _db.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Void,
            (await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == preIssued.Value.Id)).Status);

        Assert.True((await _service.UndoScheduledCancellationAsync()).IsSuccess);

        // The void bill is not restored and not handed back: renewal issues
        // a fresh payable bill for the same period.
        var reissued = await _service.RenewAsync();
        Assert.True(reissued.IsSuccess);
        Assert.NotEqual(preIssued.Value.Id, reissued.Value!.Id);
        Assert.NotEqual(preIssued.Value.Number, reissued.Value.Number);
        Assert.Equal(1000m, reissued.Value.Total);
        Assert.Equal(InvoiceStatus.Issued, reissued.Value.Status);
        Assert.Equal(preIssued.Value.PeriodStartUtc, reissued.Value.PeriodStartUtc);
        _db.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Void,
            (await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == preIssued.Value.Id)).Status);
    }

    [Fact]
    public async Task Cancelling_a_change_leaves_a_renewal_purpose_bill_standing()
    {
        var (basic, pro) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-renewal-stands");
        // Renew first (a Renewal-purpose bill at the current price), then
        // schedule and cancel a plan change: only PlanChange bills void.
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess);
        Assert.Equal(1000m, renewal.Value!.Total);
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);

        Assert.True((await _service.CancelPendingPlanChangeAsync()).IsSuccess);

        _db.ChangeTracker.Clear();
        var invoice = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == renewal.Value.Id);
        Assert.Equal("Renewal", invoice.Purpose);
        Assert.Equal(InvoiceStatus.Issued, invoice.Status);
        Assert.DoesNotContain(await _db.AuditLogs.IgnoreQueryFilters()
                .Where(x => x.Operation == "invoice.voided").ToListAsync(),
            x => x.EntityId == renewal.Value.Id.ToString("N"));
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Null(row.PendingPlanVersionId);
    }

    // ---------------- guard + tenant isolation ----------------

    [Fact]
    public async Task Both_escapes_are_denied_without_subscription_manage()
    {
        var (basic, pro) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-guard");
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);

        // View + pay, but not manage: both escapes refuse and change nothing.
        var underPrivileged = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.View, SubscriptionPermissionNames.SubmitPayment
            }));

        var changeDenied = await underPrivileged.CancelPendingPlanChangeAsync();
        Assert.False(changeDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", changeDenied.Failure!.Code);
        Assert.Equal(403, changeDenied.Failure.HttpStatus);

        // Schedule the cancellation as the owner, then the same denial on undo.
        Assert.True((await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true))).IsSuccess);
        var undoDenied = await underPrivileged.UndoScheduledCancellationAsync();
        Assert.False(undoDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", undoDenied.Failure!.Code);
        Assert.Equal(403, undoDenied.Failure.HttpStatus);

        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.NotNull(row.CancelAtUtc); // still scheduled; the denial changed nothing
    }

    [Fact]
    public async Task Each_escape_touches_only_the_callers_own_subscription()
    {
        var (basic, pro) = await CreatePlansAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantA, basic, "escape-iso-a");
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);
        await ActivatePaidSubscriptionAsync(tenantB, basic, "escape-iso-b");
        Assert.True((await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true))).IsSuccess);

        // As B (no pending change of its own): the cancel-change escape
        // conflicts on B's row and leaves A's pending change standing.
        _tenant.Id = tenantB;
        var asB = await _service.CancelPendingPlanChangeAsync();
        Assert.False(asB.IsSuccess);
        Assert.Equal("subscription.no_pending_change", asB.Failure!.Code);

        // As A (no scheduled cancellation of its own): the undo escape
        // conflicts on A's row and leaves B's cancellation standing.
        _tenant.Id = tenantA;
        var asA = await _service.UndoScheduledCancellationAsync();
        Assert.False(asA.IsSuccess);
        Assert.Equal("subscription.no_scheduled_cancellation", asA.Failure!.Code);

        var rowA = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantA);
        var rowB = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantB);
        Assert.Equal(pro, rowA.PendingPlanVersionId);
        Assert.Null(rowA.CancelAtUtc);
        Assert.NotNull(rowB.CancelAtUtc);
        Assert.Null(rowB.PendingPlanVersionId);

        // A tenant with no subscription at all gets not_found even while
        // other tenants hold pending/scheduled state — no existence oracle.
        _tenant.Id = Guid.NewGuid();
        Assert.Equal("subscription.not_found",
            (await _service.CancelPendingPlanChangeAsync()).Failure!.Code);
        Assert.Equal("subscription.not_found",
            (await _service.UndoScheduledCancellationAsync()).Failure!.Code);
    }


    // -------- Phase 6 review fixes (2026-12-11): M1/M2/H1 --------

    [Fact]
    public async Task Cancelling_a_zero_price_change_whose_bill_was_born_paid_is_refused()
    {
        var (basic, _) = await CreatePlansAsync();
        var free = await CreatePublishedPlanAsync("FREE", 0m);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-zero-paid");
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(free, BillingCycle.Monthly))).IsSuccess);
        // The pre-issued PlanChange bill is zero-price, so it is born Paid
        // while the change markers remain — paid-but-unapplied.
        var preIssued = await _service.RenewAsync();
        Assert.True(preIssued.IsSuccess);
        Assert.Equal(0m, preIssued.Value!.Total);
        Assert.Equal(InvoiceStatus.Paid, preIssued.Value.Status);

        var result = await _service.CancelPendingPlanChangeAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.plan_change_paid", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        // Markers and bill untouched for support to reconcile; no audit.
        _db.ChangeTracker.Clear();
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(free, row.PendingPlanVersionId);
        Assert.NotNull(row.PendingChangeAtUtc);
        Assert.Equal(InvoiceStatus.Paid,
            (await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == preIssued.Value.Id)).Status);
        Assert.Empty(await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "subscription.plan_change_cancelled").ToListAsync());
    }

    [Fact]
    public async Task Cancelling_a_change_paid_but_not_applied_is_refused()
    {
        // D-175 fix cycle 1 (P1-2) supersedes the paid-but-unapplied
        // strand this test originally pinned: the pending target
        // cannot be archived through the service at all, and if it
        // is archived behind the guard the verified payment converts
        // to held credit and clears the pending change — so there is
        // never a paid-but-unapplied change left to refuse cancelling.
        var (basic, pro) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-paid-unapplied");
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);
        var preIssued = await _service.RenewAsync();
        Assert.True(preIssued.IsSuccess);
        Assert.Equal(2000m, preIssued.Value!.Total);
        var proPlanId = await _db.PlanVersions.AsNoTracking()
            .Where(x => x.Id == pro).Select(x => x.PlanId).SingleAsync();
        var archive = await _service.SetPlanStatusAsync(proPlanId, PlanStatus.Archived);
        Assert.False(archive.IsSuccess);
        Assert.Equal("subscription.plan_pending_change_target", archive.Failure!.Code);
        // Archive lands behind the guard (legacy/direct data).
        var proPlan = await _db.Plans.SingleAsync(x => x.Id == proPlanId);
        proPlan.Status = PlanStatus.Archived;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            preIssued.Value.Id, "BankTransfer", "REF-escape-paid-unapplied-2",
            _time.Now.UtcDateTime, preIssued.Value.Total, null, "escape-paid-unapplied-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        _db.ChangeTracker.Clear();
        var settled = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(basic, settled.PlanVersionId); // upgrade never applied
        Assert.Null(settled.PendingPlanVersionId); // converted, not stranded
        Assert.Equal(InvoiceStatus.Void,
            (await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == preIssued.Value.Id)).Status);
        Assert.Equal(2000m, await _db.MoneyCorrections.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId
                && x.Kind == MoneyCorrectionKind.OverpaymentCredit)
            .SumAsync(x => x.Amount));

        var result = await _service.CancelPendingPlanChangeAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.no_pending_change", result.Failure!.Code);
    }

    [Fact]
    public async Task Submitting_payment_for_a_bill_voided_by_cancelling_the_change_is_refused()
    {
        // The M2 serialization's cancel-first ordering, pinned sequentially
        // (the SQLite harness has no advisory lock to race truly in
        // parallel; PostgreSQL serializes the two operations on the
        // per-tenant lock both now take): withdraw wins, the bill is void,
        // and a later submission against it refuses instead of leaving a
        // PendingReview payment on a Void invoice. The submit-first
        // ordering is Cancelling_a_change_is_refused_while_a_payment_for_
        // its_bill_is_being_checked above.
        var (basic, pro) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-void-submit");
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);
        var preIssued = await _service.RenewAsync();
        Assert.True(preIssued.IsSuccess);
        Assert.True((await _service.CancelPendingPlanChangeAsync()).IsSuccess);

        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            preIssued.Value!.Id, "BankTransfer", "REF-escape-void-submit-2",
            _time.Now.UtcDateTime, preIssued.Value.Total, null, "escape-void-submit-2", SenderName: "Test Sender", SenderMobile: "03001234567"));

        Assert.False(payment.IsSuccess);
        Assert.Equal("subscription.invoice_settled", payment.Failure!.Code);
        Assert.Equal(409, payment.Failure.HttpStatus);
        _db.ChangeTracker.Clear();
        Assert.Empty(await _db.Payments.IgnoreQueryFilters()
            .Where(x => x.InvoiceId == preIssued.Value.Id).ToListAsync());
    }

    [Fact]
    public async Task Lifecycle_sweep_skips_a_row_suspended_after_candidate_selection()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-sweep-suspended");
        var periodEnd = _time.Now.UtcDateTime.AddDays(-1);
        await MutateSubscriptionAsync(tenantId, row => row.CurrentPeriodEndsAtUtc = periodEnd);
        // The platform suspends the row after the sweep selected it as due
        // but before the per-row transaction processes it.
        var interceptor = new MutateAfterSelectionInterceptor
        {
            Mutate = () => MutateSubscriptionAsync(tenantId,
                row => row.Status = SubscriptionStatus.Suspended)
        };
        interceptor.Armed = true;

        var processed = await LifecycleServiceWith(interceptor).ProcessDueAsync(50);

        Assert.Equal(0, processed);
        _db.ChangeTracker.Clear();
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.Suspended, row.Status); // not resurrected
        Assert.Equal(periodEnd, row.CurrentPeriodEndsAtUtc);
        Assert.Empty(await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId
                && (x.Operation == "subscription.expired"
                    || x.Operation == "subscription.renewal_invoice_issued"
                    || x.Operation == "subscription.renewal_blocked")).ToListAsync());
    }

    [Fact]
    public async Task Lifecycle_sweep_skips_a_row_whose_grace_was_extended_after_candidate_selection()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "escape-sweep-grace");
        await MutateSubscriptionAsync(tenantId, row =>
        {
            row.Status = SubscriptionStatus.PastDue;
            row.CurrentPeriodEndsAtUtc = _time.Now.UtcDateTime.AddDays(-4);
            row.GraceEndsAtUtc = _time.Now.UtcDateTime.AddHours(-1);
        });
        var extendedGraceEnd = _time.Now.UtcDateTime.AddDays(30);
        var interceptor = new MutateAfterSelectionInterceptor
        {
            Mutate = () => MutateSubscriptionAsync(tenantId,
                row => row.GraceEndsAtUtc = extendedGraceEnd)
        };
        interceptor.Armed = true;

        var processed = await LifecycleServiceWith(interceptor).ProcessDueAsync(50);

        Assert.Equal(0, processed);
        _db.ChangeTracker.Clear();
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.PastDue, row.Status); // not expired
        Assert.Equal(extendedGraceEnd, row.GraceEndsAtUtc);
        Assert.Empty(await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.Operation == "subscription.expired").ToListAsync());
    }

    // -------- Plan & Bills follow-ups (2026-12-16): summary identity fields --------

    [Fact]
    public async Task Pending_change_summary_carries_the_target_plan_id_and_withdraw_clears_it()
    {
        var (basic, pro) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        var before = await ActivatePaidSubscriptionAsync(tenantId, basic, "summary-pending-id");
        Assert.Null(before.PendingPlanId); // nothing scheduled yet
        Assert.Null(before.CancellationReason);
        var proPlanId = await PlanIdOfAsync(pro);
        Assert.NotEqual(before.PlanId, proPlanId);

        var scheduled = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly, Reason: "moving up"));
        Assert.True(scheduled.IsSuccess);
        // The mutation response identifies the target PLAN, not just its
        // version/name, so readers never match a scheduled change by name.
        Assert.Equal(proPlanId, scheduled.Value!.PendingPlanId);
        Assert.Equal(pro, scheduled.Value.PendingPlanVersionId);
        // TermsReason still records the change reason (unchanged behaviour).
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal("moving up", row.TermsReason);

        // The plain read and both list projections (platform list, tenant
        // history) carry the same identity.
        var current = await _service.GetCurrentAsync();
        Assert.True(current.IsSuccess);
        Assert.Equal(proPlanId, current.Value!.PendingPlanId);
        var listed = Assert.Single((await _service.ListSubscriptionsAsync(tenantId, null, 1, 10)).Items);
        Assert.Equal(proPlanId, listed.PendingPlanId);
        var history = Assert.Single((await _service.ListTenantSubscriptionHistoryAsync(1, 10)).Items);
        Assert.Equal(proPlanId, history.PendingPlanId);

        var withdrawn = await _service.CancelPendingPlanChangeAsync();
        Assert.True(withdrawn.IsSuccess);
        Assert.Null(withdrawn.Value!.PendingPlanId);
        Assert.Null(withdrawn.Value.PendingPlanVersionId);
        var after = await _service.GetCurrentAsync();
        Assert.True(after.IsSuccess);
        Assert.Null(after.Value!.PendingPlanId);
    }

    [Fact]
    public async Task Cycle_only_change_is_refused_cycle_is_preserved()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        var before = await ActivatePaidSubscriptionAsync(tenantId, basic, "summary-cycle-only");
        Assert.Equal(BillingCycle.Monthly, before.BillingCycle);

        // D-175 owner extension: no implicit monthly/annual switch
        // through plan change — plain conflict, nothing recorded.
        var scheduled = await _service.RequestChangeAsync(
            new ChangePlanRequest(basic, BillingCycle.Annual));
        Assert.False(scheduled.IsSuccess);
        Assert.Equal("subscription.cycle_change_not_allowed", scheduled.Failure!.Code);
        Assert.Equal(409, scheduled.Failure.HttpStatus);
        var current = await _service.GetCurrentAsync();
        Assert.True(current.IsSuccess);
        Assert.Null(current.Value!.PendingPlanVersionId);
        Assert.Equal(BillingCycle.Monthly, current.Value.BillingCycle);
    }

    [Fact]
    public async Task Cancellation_reason_is_stored_cleaned_exposed_and_cleared_by_undo()
    {
        var (basic, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "summary-cancel-reason");

        // Trimmed on the way in, exposed on the mutation response, the
        // plain read and the stored row alike.
        var scheduled = await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true, Reason: "  closing down  "));
        Assert.True(scheduled.IsSuccess);
        Assert.Equal("closing down", scheduled.Value!.CancellationReason);
        var current = await _service.GetCurrentAsync();
        Assert.True(current.IsSuccess);
        Assert.Equal("closing down", current.Value!.CancellationReason);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal("closing down", row.CancellationReason);

        // Undo clears it everywhere — no stale reason rides the summary.
        var undone = await _service.UndoScheduledCancellationAsync();
        Assert.True(undone.IsSuccess);
        Assert.Null(undone.Value!.CancellationReason);
        Assert.Null(undone.Value.CancelAtUtc);

        // Whitespace-only is no reason at all (CleanReason), never "".
        var blank = await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true, Reason: "   "));
        Assert.True(blank.IsSuccess);
        Assert.Null(blank.Value!.CancellationReason);
        Assert.True((await _service.UndoScheduledCancellationAsync()).IsSuccess);

        // Over-long reasons truncate to the stored 500, never reject.
        var longReason = new string('x', 600);
        var truncated = await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true, Reason: longReason));
        Assert.True(truncated.IsSuccess);
        Assert.Equal(new string('x', 500), truncated.Value!.CancellationReason);
        row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(new string('x', 500), row.CancellationReason);
    }

    private async Task<Guid> PlanIdOfAsync(Guid planVersionId)
        => await _db.PlanVersions.AsNoTracking()
            .Where(x => x.Id == planVersionId).Select(x => x.PlanId).SingleAsync();

    // A lifecycle service on its own context carrying the interceptor, so
    // candidate selection and the concurrent mutation are separate
    // trackers exactly as two real callers would be.
    private SubscriptionService LifecycleServiceWith(MutateAfterSelectionInterceptor interceptor)
    {
        var db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).AddInterceptors(interceptor).Options, _tenant);
        return new SubscriptionService(db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    private async Task MutateSubscriptionAsync(Guid tenantId, Action<TenantSubscription> mutate)
    {
        await using var db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        var row = await db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        mutate(row);
        row.ConcurrencyStamp = Guid.NewGuid();
        await db.SaveChangesAsync();
    }

    // Fires once, at the overdue-invoice selection that immediately
    // follows the due-candidate selection in ProcessDueAsync (the first
    // Invoices reader after arming — by then the candidate list is
    // materialized), and commits a concurrent change through a second
    // context before the sweep's per-row transaction re-reads the row.
    private sealed class MutateAfterSelectionInterceptor : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public Func<Task>? Mutate { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Armed && Mutate is not null && command.CommandText.Contains("Invoices"))
            {
                Armed = false;
                await Mutate();
            }
            return result;
        }
    }

    // ---------------- helpers ----------------

    private async Task<(Guid BasicVersionId, Guid ProVersionId)> CreatePlansAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        var basic = await CreatePublishedPlanAsync("BASIC", 1000m);
        var pro = await CreatePublishedPlanAsync("PRO", 2000m);
        return (basic, pro);
    }

    private async Task<Guid> CreatePublishedPlanAsync(string code, decimal monthlyPrice)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null,
            PlanVisibility.Public, 1, false, monthlyPrice, monthlyPrice * 10, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true) })));
        Assert.True(created.IsSuccess);
        var published = await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);
        return published.Value!.PublishedVersionId!.Value;
    }

    private async Task<SubscriptionSummaryDto> ActivatePaidSubscriptionAsync(Guid tenantId, Guid planVersionId, string key)
    {
        _tenant.Id = tenantId;
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, planVersionId, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", $"REF-{key}", _time.Now.UtcDateTime, invoice.Total, null, key, SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        var current = await _service.GetCurrentAsync();
        Assert.True(current.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, current.Value!.Status);
        return current.Value;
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
