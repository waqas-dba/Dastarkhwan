using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using CoreKit.Subscription.Tests.Support;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// Roadmap J backend (owner-approved 2026-12-28): J-07 publish
/// completeness + pinned-version counts, J-09 explicit agreement record
/// (equal-to-catalogue survives renewal, no cross-tenant leakage,
/// auditable history), J-08 downgrade loss warnings for deals/reports/
/// phone alerts. Same SQLite harness shape as the sibling suites.
/// </summary>
public sealed class RoadmapJBackendTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly ThrowingSaveInterceptor _race = new();
    private readonly Guid _actor = Guid.NewGuid();
    private int _planCount;

    public RoadmapJBackendTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).AddInterceptors(_race).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    // J-07: publish refuses incomplete entitlements, naming missing
    // keys; there is no acknowledgement bypass (fix cycle 1) — only
    // explicit values for every registry key publish, and explicit
    // off/0 is a complete answer.
    [Fact]
    public async Task Publish_incomplete_refused_naming_missing_keys_no_bypass()
    {
        await AddFeatureAsync("store.digital_menu", EntitlementType.Boolean);
        var created = await _service.CreatePlanAsync(PlanRequest("PARTIAL", 1000m,
            new EntitlementInput("store.digital_menu", true)));
        Assert.True(created.IsSuccess, created.Failure?.Code);

        var refused = await _service.PublishAsync(created.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.plan_incomplete", refused.Failure!.Code);
        Assert.Contains("delivery.max_zones_per_branch", refused.Failure.Message);
        Assert.Contains("Delivery areas per branch", refused.Failure.Message);
        Assert.Contains("catalog.deals", refused.Failure.Message);
        Assert.DoesNotContain("store.digital_menu", refused.Failure.Message);

        // Stating every remaining key explicitly (off/0) completes it.
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var completed = await _service.UpdateDraftAsync(created.Value.Id,
            new UpdateDraftPlanRequest(created.Value.Name, null, PlanVisibility.Public,
                1, false, 1000m, 10000m, "PKR", 0, 3,
                PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true) })));
        Assert.True(completed.IsSuccess, completed.Failure?.Code);
        var published = await _service.PublishAsync(created.Value.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);
    }

    // J-07: pinned counts show shops on older versions; publishing a new
    // version does not move them.
    [Fact]
    public async Task Pinned_counts_show_shops_on_older_versions()
    {
        await AddFeatureAsync("store.digital_menu", EntitlementType.Boolean);
        var plan = await CreatePublishedPlanAsync("PINNED", 1000m,
            new EntitlementInput("store.digital_menu", true));
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);

        Assert.True((await _service.CreateNextDraftAsync(plan.Id)).IsSuccess);
        var v2 = await _service.PublishAsync(plan.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(v2.IsSuccess, v2.Failure?.Code);

        var counts = await _service.ListPlanPinnedCountsAsync(plan.Id);
        Assert.True(counts.IsSuccess, counts.Failure?.Code);
        Assert.Equal(2, counts.Value!.Count);
        var current = Assert.Single(counts.Value, x => x.IsCurrentEffective);
        Assert.Equal(2, current.VersionNumber);
        Assert.Equal(0, current.SubscriptionCount);
        var pinned = Assert.Single(counts.Value, x => x.VersionNumber == 1);
        Assert.Equal(1, pinned.SubscriptionCount);
        Assert.False(pinned.IsCurrentEffective);
    }

    // J-09 acceptance: an equal-to-catalogue negotiated price survives
    // renewal as agreed, while a catalogue tenant reprices.
    [Fact]
    public async Task Equal_to_catalogue_agreement_survives_renewal_catalogue_tenant_reprices()
    {
        await AddFeatureAsync("store.digital_menu", EntitlementType.Boolean);
        var plan = await CreatePublishedPlanAsync("AGREE", 1000m,
            new EntitlementInput("store.digital_menu", true));

        var agreedTenant = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            agreedTenant, plan.PublishedVersionId!.Value, BillingCycle.Monthly,
            TrialDays: 0, AgreedPrice: 1000m, Reason: "Launch partner",
            AgreementTerms: "Rs. 1000/month fixed while agreement runs."));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);
        var agreement = await _service.GetAgreementAsync(agreedTenant);
        Assert.NotNull(agreement.Value);
        Assert.Equal(1000m, agreement.Value!.AgreedPrice);
        Assert.Equal(AgreementRenewalBehaviour.KeepAgreedPrice, agreement.Value.RenewalBehaviour);

        var catalogueTenant = Guid.NewGuid();
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            catalogueTenant, plan.PublishedVersionId.Value, BillingCycle.Monthly, TrialDays: 0))).IsSuccess);
        Assert.Null((await _service.GetAgreementAsync(catalogueTenant)).Value);

        // Catalogue price rises in v2; both renew.
        await PublishNextVersionAsync(plan.Id, 1500m);
        Assert.Equal(1000m, await RenewalInvoiceTotalAsync(agreedTenant));
        Assert.Equal(1500m, await RenewalInvoiceTotalAsync(catalogueTenant));
    }

    // J-09: no cross-tenant leakage; ending the agreement returns
    // renewal to catalogue terms; history + audit retain the record.
    [Fact]
    public async Task Agreement_is_tenant_scoped_and_ending_restores_catalogue_renewal()
    {
        await AddFeatureAsync("store.digital_menu", EntitlementType.Boolean);
        var plan = await CreatePublishedPlanAsync("SCOPE", 1000m,
            new EntitlementInput("store.digital_menu", true));
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantA, plan.PublishedVersionId!.Value, BillingCycle.Monthly,
            TrialDays: 0, AgreedPrice: 800m, AgreementTerms: "Partner price."))).IsSuccess);
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantB, plan.PublishedVersionId.Value, BillingCycle.Monthly, TrialDays: 0))).IsSuccess);

        _tenant.Id = tenantB;
        Assert.Null((await _service.GetMyAgreementAsync()).Value);
        _tenant.Id = tenantA;
        Assert.Equal(800m, (await _service.GetMyAgreementAsync()).Value!.AgreedPrice);
        _tenant.Id = null;
        Assert.Empty((await _service.ListAgreementHistoryAsync(tenantB)).Value!);
        Assert.Single((await _service.ListAgreementHistoryAsync(tenantA)).Value!);

        var ended = await _service.EndAgreementAsync(tenantA,
            new EndAgreementRequest("Partner term finished."));
        Assert.True(ended.IsSuccess, ended.Failure?.Code);
        Assert.Equal(AgreementStatus.Ended, ended.Value!.Status);
        Assert.Null((await _service.GetAgreementAsync(tenantA)).Value);
        Assert.Single((await _service.ListAgreementHistoryAsync(tenantA)).Value!);

        await PublishNextVersionAsync(plan.Id, 1500m);
        Assert.Equal(1500m, await RenewalInvoiceTotalAsync(tenantA));
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "subscription.agreement_ended").SingleAsync();
        Assert.Contains("800.00", audit.Reason);
    }

    // J-09: recording a replacement agreement supersedes (history kept)
    // and audits before/after.
    [Fact]
    public async Task Record_agreement_supersedes_and_audits_before_after()
    {
        await AddFeatureAsync("store.digital_menu", EntitlementType.Boolean);
        var plan = await CreatePublishedPlanAsync("REPLACE", 1000m,
            new EntitlementInput("store.digital_menu", true));
        var tenantId = Guid.NewGuid();
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0))).IsSuccess);

        var first = await _service.RecordAgreementAsync(tenantId, new RecordAgreementRequest(
            900m, "First deal.", "Negotiated at signup."));
        Assert.True(first.IsSuccess, first.Failure?.Code);
        var second = await _service.RecordAgreementAsync(tenantId, new RecordAgreementRequest(
            850m, "Renewed deal.", "Annual review.",
            ValidUntilUtc: _time.Now.AddYears(1).UtcDateTime));
        Assert.True(second.IsSuccess, second.Failure?.Code);

        var history = (await _service.ListAgreementHistoryAsync(tenantId)).Value!;
        Assert.Equal(2, history.Count);
        Assert.Equal(AgreementStatus.Active, history[0].Status);
        Assert.Equal(850m, history[0].AgreedPrice);
        Assert.Equal(AgreementStatus.Superseded, history[1].Status);
        var audits = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "subscription.agreement_recorded").ToListAsync();
        Assert.Contains(audits, a => a.Reason!.Contains("900.00") && a.Reason.Contains("850.00"));
    }

    // J-08: scheduling a downgrade that loses deals warns in plain words
    // on the response and in the audit; the change still schedules
    // (grandfathering, not a block).
    [Fact]
    public async Task Downgrade_losing_deals_warns_in_plain_words()
    {
        await AddFeatureAsync("catalog.deals", EntitlementType.Boolean);
        await AddFeatureAsync("notifications.push_alerts", EntitlementType.Boolean);
        var rich = await CreatePublishedPlanAsync("RICH", 2000m,
            new EntitlementInput("catalog.deals", true),
            new EntitlementInput("notifications.push_alerts", true));
        var basic = await CreatePublishedPlanAsync("BASICX", 1000m,
            new EntitlementInput("catalog.deals", false),
            new EntitlementInput("notifications.push_alerts", false));
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, rich.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 7));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);

        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(basic.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Code);
        Assert.NotNull(change.Value!.PlanChangeWarnings);
        Assert.Contains(change.Value.PlanChangeWarnings!, w => w.Contains("Deals"));
        Assert.Contains(change.Value.PlanChangeWarnings!, w => w.Contains("Phone alerts"));
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "subscription.plan_change_requested").SingleAsync();
        Assert.Contains("Deals are not included", audit.Reason);
    }


    // Fix cycle 1 (P1-1): the lifecycle sweep reprices to catalogue
    // after an agreement ends, even when the plan version does not
    // move (previously it invoiced the stored agreed price).
    [Fact]
    public async Task Sweep_renewal_after_agreement_end_reprices_to_catalogue_same_version()
    {
        var tenantId = await AssignWithAgreementAsync(800m);
        Assert.True((await _service.EndAgreementAsync(tenantId,
            new EndAgreementRequest("Partner term finished."))).IsSuccess);

        var (invoiceTotal, rowPrice) = await SweepRenewalAsync(tenantId);
        Assert.Equal(1000m, invoiceTotal);
        Assert.Equal(1000m, rowPrice);
    }

    // Fix cycle 1 (P1-1): same for an agreement that simply expires,
    // and the expired agreement is not presented as current.
    [Fact]
    public async Task Sweep_renewal_after_agreement_expiry_reprices_to_catalogue_same_version()
    {
        var tenantId = await AssignWithAgreementAsync(800m,
            validUntil: _time.Now.AddDays(10).UtcDateTime);
        _time.Now = _time.Now.AddDays(11);
        Assert.Null((await _service.GetAgreementAsync(tenantId)).Value);
        Assert.Single((await _service.ListAgreementHistoryAsync(tenantId)).Value!);

        var (invoiceTotal, rowPrice) = await SweepRenewalAsync(tenantId);
        Assert.Equal(1000m, invoiceTotal);
        Assert.Equal(1000m, rowPrice);
    }

    // P2: re-recording the identical agreement after it has expired
    // must not replay the expired row as success — it records fresh
    // (superseding the expired record, history kept), while an
    // identical re-record inside validity still replays.
    [Fact]
    public async Task Expired_identical_agreement_rerecord_records_fresh_not_replay()
    {
        var validFrom = _time.Now.UtcDateTime;
        var validUntil = _time.Now.AddDays(10).UtcDateTime;
        var tenantId = await AssignWithAgreementAsync(800m, validUntil: validUntil);
        var standing = Assert.Single((await _service.ListAgreementHistoryAsync(tenantId)).Value!);

        // Identical inside validity: replay, no churn.
        var replay = await _service.RecordAgreementAsync(tenantId, new RecordAgreementRequest(
            800m, "Partner price while the agreement runs.", "Retry.",
            ValidFromUtc: validFrom, ValidUntilUtc: validUntil));
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(standing.Id, replay.Value!.Id);
        Assert.Single((await _service.ListAgreementHistoryAsync(tenantId)).Value!);

        // After expiry the same request records a fresh agreement
        // instead of returning the expired one as success.
        _time.Now = _time.Now.AddDays(11);
        Assert.Null((await _service.GetAgreementAsync(tenantId)).Value);
        var fresh = await _service.RecordAgreementAsync(tenantId, new RecordAgreementRequest(
            800m, "Partner price while the agreement runs.", "Re-recorded after expiry.",
            ValidFromUtc: validFrom, ValidUntilUtc: validUntil));
        Assert.True(fresh.IsSuccess, fresh.Failure?.Code);
        Assert.NotEqual(standing.Id, fresh.Value!.Id);
        var history = (await _service.ListAgreementHistoryAsync(tenantId)).Value!;
        Assert.Equal(2, history.Count);
        Assert.Equal(fresh.Value.Id, history[0].Id);
        Assert.Equal(AgreementStatus.Active, history[0].Status);
        Assert.Equal(standing.Id, history[1].Id);
        Assert.Equal(AgreementStatus.Superseded, history[1].Status);
        // The fresh record carries the same (past) window, so it is
        // still not presented as current and the price is untouched.
        Assert.Null((await _service.GetAgreementAsync(tenantId)).Value);
    }

    // Fix cycle 1 (P1-1): FollowCatalogue reprices at sweep renewal
    // even when the catalogue version never moved.
    [Fact]
    public async Task Sweep_renewal_follow_catalogue_reprices_same_version()
    {
        var tenantId = await AssignWithAgreementAsync(800m,
            behaviour: AgreementRenewalBehaviour.FollowCatalogue);

        var (invoiceTotal, rowPrice) = await SweepRenewalAsync(tenantId);
        Assert.Equal(1000m, invoiceTotal);
        Assert.Equal(1000m, rowPrice);
    }

    // Fix cycle 1 (P1-1): a future-dated agreement does not write its
    // price early and is not presented as current; once validity
    // starts, renewal honours the agreed price.
    [Fact]
    public async Task Future_agreement_does_not_write_price_early_or_present_as_current()
    {
        await AddFeatureAsync("store.digital_menu", EntitlementType.Boolean);
        var plan = await CreatePublishedPlanAsync("FUTUREAGR", 1000m,
            new EntitlementInput("store.digital_menu", true));
        var tenantId = Guid.NewGuid();
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0))).IsSuccess);

        var recorded = await _service.RecordAgreementAsync(tenantId, new RecordAgreementRequest(
            700m, "Starts next week.", "Negotiated ahead.",
            ValidFromUtc: _time.Now.AddDays(7).UtcDateTime));
        Assert.True(recorded.IsSuccess, recorded.Failure?.Code);
        var row = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(1000m, row.AgreedPrice);
        Assert.Null((await _service.GetAgreementAsync(tenantId)).Value);
        _tenant.Id = tenantId;
        Assert.Null((await _service.GetMyAgreementAsync()).Value);
        _tenant.Id = null;
        Assert.Single((await _service.ListAgreementHistoryAsync(tenantId)).Value!);

        _time.Now = _time.Now.AddDays(8);
        Assert.Equal(700m, (await _service.GetAgreementAsync(tenantId)).Value!.AgreedPrice);
        var (invoiceTotal, rowPrice) = await SweepRenewalAsync(tenantId);
        Assert.Equal(700m, invoiceTotal);
        Assert.Equal(700m, rowPrice);
    }

    // Fix cycle 1 (P1-2): concurrent agreement records serialize under
    // the per-tenant lock in one transaction — exactly one Active
    // record survives and the subscription price matches it. On
    // SQLite (no advisory lock) the losing save is simulated with the
    // suite's interceptor pattern: the conflict answers 409 and the
    // rollback leaves the original agreement and price untouched.
    [Fact]
    public async Task Concurrent_record_agreement_is_atomic_and_conflicts_cleanly()
    {
        var tenantId = await AssignWithAgreementAsync(800m);

        if (_testDb.IsPostgres)
        {
            await using var otherDb = new SubscriptionDbContext(
                _testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
            var other = new SubscriptionService(otherDb, _tenant,
                new TestHttpContextAccessor(_actor), _time,
                permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
            var results = await Task.WhenAll(
                _service.RecordAgreementAsync(tenantId, new RecordAgreementRequest(
                    850m, "Deal A.", "Race A.")),
                other.RecordAgreementAsync(tenantId, new RecordAgreementRequest(
                    900m, "Deal B.", "Race B.")));
            Assert.All(results, r => Assert.True(r.IsSuccess, r.Failure?.Code));
            _db.ChangeTracker.Clear();
            var history = (await _service.ListAgreementHistoryAsync(tenantId)).Value!;
            var active = Assert.Single(history, x => x.Status == AgreementStatus.Active);
            var row = await _db.Subscriptions.IgnoreQueryFilters()
                .SingleAsync(x => x.TenantId == tenantId);
            Assert.Equal(active.AgreedPrice, row.AgreedPrice);
            return;
        }

        _race.Arm(new DbUpdateConcurrencyException("Simulated concurrent agreement write."));
        var conflicted = await _service.RecordAgreementAsync(tenantId, new RecordAgreementRequest(
            850m, "Replacement deal.", "Race loser."));
        Assert.False(conflicted.IsSuccess);
        Assert.Equal("subscription.concurrency_conflict", conflicted.Failure!.Code);
        Assert.Equal(409, conflicted.Failure.HttpStatus);
        _db.ChangeTracker.Clear();
        var current = (await _service.GetAgreementAsync(tenantId)).Value;
        Assert.NotNull(current);
        Assert.Equal(800m, current!.AgreedPrice);
        Assert.Single((await _service.ListAgreementHistoryAsync(tenantId)).Value!);
        var stored = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(800m, stored.AgreedPrice);
    }

    // P2: an override edit that loses deals warns in settings words,
    // never "the new plan".
    [Fact]
    public async Task Override_losing_deals_warns_without_new_plan_wording()
    {
        await AddFeatureAsync("catalog.deals", EntitlementType.Boolean);
        var plan = await CreatePublishedPlanAsync("OVRDEALS", 1000m,
            new EntitlementInput("catalog.deals", true));
        var tenantId = Guid.NewGuid();
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0,
            Overrides: new[] { new EntitlementInput("catalog.deals", true) }))).IsSuccess);

        var edited = await _service.SetOverridesAsync(tenantId,
            new[] { new EntitlementInput("catalog.deals", false) },
            new ChangeSubscriptionRequest("Support edit."));
        Assert.True(edited.IsSuccess, edited.Failure?.Code);
        Assert.NotNull(edited.Value!.PlanChangeWarnings);
        Assert.Contains(edited.Value.PlanChangeWarnings!,
            w => w.Contains("Deals are not included with these settings"));
        Assert.DoesNotContain(edited.Value.PlanChangeWarnings!,
            w => w.Contains("new plan"));
    }


    // P2: a held same-plan re-snapshot loses nothing this renewal, so
    // its audit must not name a deals loss; the block itself is audited.
    [Fact]
    public async Task Held_resnapshot_audit_names_no_loss()
    {
        await AddFeatureAsync("catalog.deals", EntitlementType.Boolean);
        await AddFeatureAsync("store.max_branches", EntitlementType.Numeric);
        var plan = await CreatePublishedPlanAsync("HELDLOSS", 1000m,
            new EntitlementInput("catalog.deals", true),
            new EntitlementInput("store.max_branches", NumericValue: 5));
        var tenantId = Guid.NewGuid();
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0))).IsSuccess);

        // v2 cuts branches (usage unanswerable here, so the move is
        // held) and would lose deals if it applied.
        Assert.True((await _service.CreateNextDraftAsync(plan.Id)).IsSuccess);
        var updated = await _service.UpdateDraftAsync(plan.Id, new UpdateDraftPlanRequest(
            plan.Name, null, PlanVisibility.Public, 1, false, 900m, 9000m, "PKR", 0, 3,
            PlanFixture.Complete(new[]
            {
                new EntitlementInput("catalog.deals", false),
                new EntitlementInput("store.max_branches", NumericValue: 1),
            })));
        Assert.True(updated.IsSuccess, updated.Failure?.Code);
        Assert.True((await _service.PublishAsync(plan.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime))).IsSuccess);

        var (invoiceTotal, _) = await SweepRenewalAsync(tenantId);
        Assert.Equal(1000m, invoiceTotal);
        var audits = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ToListAsync();
        Assert.Contains(audits, x => x.Operation == "subscription.plan_change_blocked");
        Assert.DoesNotContain(audits,
            x => x.Reason is not null && x.Reason.Contains("Deals are not included"));
        var row = await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(1, row.PlanVersionNumber);
    }

    // -------------------------------------------------------------------


    private async Task<Guid> AssignWithAgreementAsync(decimal agreedPrice,
        DateTime? validUntil = null,
        AgreementRenewalBehaviour behaviour = AgreementRenewalBehaviour.KeepAgreedPrice)
    {
        await AddFeatureAsync("store.digital_menu", EntitlementType.Boolean);
        var plan = await CreatePublishedPlanAsync("SWEEPAGR", 1000m,
            new EntitlementInput("store.digital_menu", true));
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, plan.PublishedVersionId!.Value, BillingCycle.Monthly,
            TrialDays: 0, AgreedPrice: agreedPrice, Reason: "Partner deal",
            AgreementTerms: "Partner price while the agreement runs.",
            AgreementValidUntilUtc: validUntil,
            AgreementRenewalBehaviour: behaviour));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);
        return tenantId;
    }

    // Settles the initial invoice, advances past the period end and
    // runs the lifecycle sweep; returns the renewal invoice total and
    // the subscription row's stored price after the rollover. No new
    // plan version is published — the version does not move.
    private async Task<(decimal InvoiceTotal, decimal RowPrice)> SweepRenewalAsync(Guid tenantId)
    {
        _tenant.Id = tenantId;
        var initial = Assert.Single((await _service.ListTenantInvoicesAsync(1, 10)).Items,
            x => x.Purpose == "Initial");
        if (initial.Status != InvoiceStatus.Paid)
        {
            var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
                initial.Id, "BankTransfer", $"PAY-{tenantId:N}", _time.Now.UtcDateTime,
                initial.Total, null, $"pay-{tenantId:N}", SenderName: "Test Sender", SenderMobile: "03001234567"));
            Assert.True(submitted.IsSuccess, submitted.Failure?.Code);
            var verified = await _service.VerifyPaymentAsync(
                submitted.Value!.Id, true, new VerifyManualPaymentRequest());
            Assert.True(verified.IsSuccess, verified.Failure?.Code);
        }
        _tenant.Id = null;
        _db.ChangeTracker.Clear();
        var periodEnd = await _db.Subscriptions.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .Select(x => x.CurrentPeriodEndsAtUtc).SingleAsync();
        _time.Now = new DateTimeOffset(periodEnd!.Value, TimeSpan.Zero).AddDays(1);
        await _service.ProcessDueAsync(50);
        _db.ChangeTracker.Clear();
        var renewal = await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.Purpose == "Renewal")
            .OrderByDescending(x => x.IssuedAtUtc).FirstAsync();
        var rowPrice = await _db.Subscriptions.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.AgreedPrice).SingleAsync();
        return (renewal.Total, rowPrice);
    }

    private async Task<decimal> RenewalInvoiceTotalAsync(Guid tenantId)
    {
        // Settle the initial invoice so RenewAsync prices a fresh renewal
        // instead of returning the open initial bill.
        _tenant.Id = tenantId;
        var initial = Assert.Single((await _service.ListTenantInvoicesAsync(1, 10)).Items,
            x => x.Purpose == "Initial");
        if (initial.Status != InvoiceStatus.Paid)
        {
            var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
                initial.Id, "BankTransfer", $"PAY-{tenantId:N}", _time.Now.UtcDateTime,
                initial.Total, null, $"pay-{tenantId:N}", SenderName: "Test Sender", SenderMobile: "03001234567"));
            Assert.True(submitted.IsSuccess, submitted.Failure?.Code);
            var verified = await _service.VerifyPaymentAsync(
                submitted.Value!.Id, true, new VerifyManualPaymentRequest());
            Assert.True(verified.IsSuccess, verified.Failure?.Code);
        }
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Code);
        _tenant.Id = null;
        return renewal.Value!.Total;
    }

    private async Task PublishNextVersionAsync(Guid planId, decimal monthlyPrice)
    {
        Assert.True((await _service.CreateNextDraftAsync(planId)).IsSuccess);
        var plan = await _db.Plans.IgnoreQueryFilters().SingleAsync(x => x.Id == planId);
        var draft = await _db.PlanVersions.IgnoreQueryFilters()
            .SingleAsync(x => x.PlanId == planId && x.Status == PlanStatus.Draft);
        var entitlements = await _db.PlanEntitlements.IgnoreQueryFilters()
            .Where(x => x.PlanVersionId == draft.Id)
            .Select(x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited))
            .ToListAsync();
        _db.ChangeTracker.Clear();
        var updated = await _service.UpdateDraftAsync(planId, new UpdateDraftPlanRequest(
            plan.Name, plan.Description, plan.Visibility, plan.DisplayOrder, plan.Recommended,
            monthlyPrice, monthlyPrice * 10, "PKR", 0, 3, entitlements));
        Assert.True(updated.IsSuccess, updated.Failure?.Code);
        var published = await _service.PublishAsync(planId,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);
    }

    private CreatePlanRequest PlanRequest(string code, decimal monthly,
        params EntitlementInput[] entitlements)
        => new(code, $"Plan {code} {++_planCount}", null, PlanVisibility.Public,
            1, false, monthly, monthly * 10, "PKR", 0, 3, entitlements);

    private async Task<PlanDto> CreatePublishedPlanAsync(string code, decimal monthly,
        params EntitlementInput[] entitlements)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(
            PlanRequest(code, monthly, PlanFixture.Complete(entitlements).ToArray()));
        Assert.True(created.IsSuccess, created.Failure?.Code);
        var published = await _service.PublishAsync(created.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);
        return published.Value!;
    }

    private async Task AddFeatureAsync(string key, EntitlementType type)
    {
        var result = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput(key, key, null, type)));
        Assert.True(result.IsSuccess, result.Failure?.Code);
    }


    /// <summary>Throws the armed exception from the next save, once —
    /// the suite's simulated-concurrency pattern.</summary>
    private sealed class ThrowingSaveInterceptor : SaveChangesInterceptor
    {
        private Exception? _armed;
        public void Arm(Exception exception) => _armed = exception;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_armed is { } exception)
            {
                _armed = null;
                throw exception;
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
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
