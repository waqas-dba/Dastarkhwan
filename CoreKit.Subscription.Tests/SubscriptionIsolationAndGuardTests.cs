using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Subscription.Tests.Support;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// D-030 coverage: the tenant query filters isolate tenants at the DbContext level and fail
/// closed with no resolved tenant; deliberate platform/system paths still work through
/// IgnoreQueryFilters; and the service-layer permission guard denies an actor who lacks the
/// operation's permission (or when no checker is wired), while system composition proceeds.
/// Same harness as SubscriptionServiceTests: provider-selectable TestDb (D-062), TestTenant, TestTime.
/// </summary>
public sealed class SubscriptionIsolationAndGuardTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionIsolationAndGuardTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    // A service over the shared context/tenant with a chosen checker. withActor mirrors a
    // request-driven call; the guard keys on the actor, so tests pick it deliberately.
    private SubscriptionService Service(ISubscriptionPermissionChecker? checker, bool withActor = true)
    {
        // The harness fake carries the actor as instance state (the D-097 standard):
        // withActor: false yields a genuinely actorless service — null context by
        // construction. This helper previously built a fresh real HttpContextAccessor
        // per call; the real accessor stores the context in a STATIC AsyncLocal
        // shared by every instance on the same async flow, so the actorless branch
        // had to clear it explicitly or the "actorless" service silently inherited
        // the actor an earlier Service() call had set (D-092). Instance state
        // removes the shared slot from the equation entirely.
        var accessor = withActor ? new TestHttpContextAccessor(_actor) : new TestHttpContextAccessor();
        return new SubscriptionService(_db, _tenant, accessor, _time, permissions: checker);
    }

    private static FakeSubscriptionPermissionChecker AllowAll => new(allowAll: true);
    private static FakeSubscriptionPermissionChecker DenyAll => new();

    private async Task<PlanDto> CreatePublishedPlanAsync(SubscriptionService service, string code, decimal monthlyPrice = 1000m)
    {
        Assert.True((await service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        await PlanFixture.EnsureRegistryFeaturesAsync(service);
        var created = await service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null,
            PlanVisibility.Public, 1, false, monthlyPrice, monthlyPrice * 10, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true) })));
        Assert.True(created.IsSuccess);
        var published = await service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);
        return published.Value!;
    }

    [Fact]
    public async Task Tenant_query_filter_hides_other_tenants_rows_and_fails_closed_without_a_tenant()
    {
        var platform = Service(AllowAll);
        var plan = await CreatePublishedPlanAsync(platform, "ISO");
        var versionId = plan.PublishedVersionId!.Value;
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        var assignedA = await platform.AssignAsync(new AssignSubscriptionRequest(tenantA, versionId, BillingCycle.Monthly));
        var assignedB = await platform.AssignAsync(new AssignSubscriptionRequest(tenantB, versionId, BillingCycle.Monthly));
        Assert.True(assignedA.IsSuccess);
        Assert.True(assignedB.IsSuccess);

        // Acting as tenant A: direct context queries see A's rows only — B's subscription
        // and invoice are invisible even when asked for by id.
        _tenant.Id = tenantA;
        var visibleSubscriptions = await _db.Subscriptions.ToListAsync();
        Assert.Single(visibleSubscriptions);
        Assert.Equal(tenantA, visibleSubscriptions[0].TenantId);
        Assert.Null(await _db.Subscriptions.FirstOrDefaultAsync(x => x.Id == assignedB.Value!.Id));
        Assert.NotNull(await _db.Subscriptions.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == assignedB.Value!.Id));
        var visibleInvoices = await _db.Invoices.ToListAsync();
        Assert.NotEmpty(visibleInvoices);
        Assert.All(visibleInvoices, x => Assert.Equal(tenantA, x.TenantId));

        // No resolved tenant: tenant-scoped sets return nothing at all (fail closed).
        _tenant.Id = null;
        Assert.Empty(await _db.Subscriptions.ToListAsync());
        Assert.Empty(await _db.Invoices.ToListAsync());
        Assert.Empty(await _db.Payments.ToListAsync());
    }

    [Fact]
    public async Task Audit_log_filter_fails_closed_for_platform_rows_without_a_tenant()
    {
        // D-035: plan administration writes audit rows with TenantId = null (platform rows).
        // SubscriptionAuditLog is the one filtered set with a nullable TenantId, so its
        // filter must not let a tenant-less context match those rows via "TenantId IS NULL".
        var platform = Service(AllowAll);
        await CreatePublishedPlanAsync(platform, "AUDIT");

        // Sanity: platform (null-tenant) audit rows really exist in the store.
        Assert.NotEmpty(await _db.AuditLogs.IgnoreQueryFilters().Where(x => x.TenantId == null).ToListAsync());

        // No resolved tenant: the filtered audit set is empty — fail closed, like the
        // subscription/invoice/payment sets asserted in the isolation test above.
        _tenant.Id = null;
        Assert.Empty(await _db.AuditLogs.ToListAsync());

        // A resolved tenant still never sees the platform (null-tenant) rows.
        _tenant.Id = Guid.NewGuid();
        Assert.Empty(await _db.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Platform_verify_payment_works_with_no_tenant_context()
    {
        var service = Service(AllowAll);
        var plan = await CreatePublishedPlanAsync(service, "VERIFY");
        var versionId = plan.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();

        var assigned = await service.AssignAsync(new AssignSubscriptionRequest(tenantId, versionId, BillingCycle.Monthly));
        Assert.True(assigned.IsSuccess);
        var invoices = await service.ListInvoicesAsync(tenantId, 1, 10);
        var invoice = Assert.Single(invoices.Items);
        Assert.Equal(InvoiceStatus.Issued, invoice.Status);

        // The tenant submits the payment while its tenant context is resolved.
        _tenant.Id = tenantId;
        var submitted = await service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "REF-VERIFY-1", _time.Now.UtcDateTime, 1000m, null, "verify-key-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);
        Assert.Equal(ManualPaymentStatus.PendingReview, submitted.Value!.Status);

        // The platform operator verifies from the platform host: no tenant context at all.
        // The IgnoreQueryFilters mapping in the verify/settlement path must still find the
        // payment, its invoice and the subscription, and settle them.
        _tenant.Id = null;
        var verified = await service.VerifyPaymentAsync(submitted.Value!.Id, true, new VerifyManualPaymentRequest());
        Assert.True(verified.IsSuccess);
        Assert.Equal(ManualPaymentStatus.Approved, verified.Value!.Status);

        var after = await service.ListInvoicesAsync(tenantId, 1, 10);
        Assert.Equal(InvoiceStatus.Paid, Assert.Single(after.Items).Status);
        var subscriptions = await service.ListSubscriptionsAsync(tenantId, null, 1, 10);
        Assert.Equal(SubscriptionStatus.Active, Assert.Single(subscriptions.Items).Status);
    }

    [Fact]
    public async Task Guard_denies_actor_without_permission_and_fails_closed_without_a_checker()
    {
        var setup = Service(AllowAll);
        var plan = await CreatePublishedPlanAsync(setup, "GUARD");
        var versionId = plan.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();

        var denying = Service(DenyAll);
        var createDenied = await denying.CreatePlanAsync(new CreatePlanRequest("DENIED", "Denied", null,
            PlanVisibility.Public, 1, false, 500m, 5000m, "PKR", 0, 3, Array.Empty<EntitlementInput>()));
        Assert.False(createDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", createDenied.Failure!.Code);
        Assert.Equal(403, createDenied.Failure.HttpStatus);

        var assignDenied = await denying.AssignAsync(new AssignSubscriptionRequest(tenantId, versionId, BillingCycle.Monthly));
        Assert.False(assignDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", assignDenied.Failure!.Code);

        _tenant.Id = tenantId;
        var requestDenied = await denying.RequestPlanAsync(new TenantPlanRequest(versionId, BillingCycle.Monthly, StartTrial: false));
        Assert.False(requestDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", requestDenied.Failure!.Code);

        var submitDenied = await denying.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            Guid.NewGuid(), "BankTransfer", "REF-DENIED", _time.Now.UtcDateTime, 1000m, null, "denied-key", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.False(submitDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", submitDenied.Failure!.Code);

        // Actor present but no checker wired: fail closed, never proceed.
        var unwired = Service(null);
        var unwiredDenied = await unwired.CreatePlanAsync(new CreatePlanRequest("UNWIRED", "Unwired", null,
            PlanVisibility.Public, 1, false, 500m, 5000m, "PKR", 0, 3, Array.Empty<EntitlementInput>()));
        Assert.False(unwiredDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", unwiredDenied.Failure!.Code);

        // The same operations succeed with an allowing checker.
        var allowing = Service(AllowAll);
        var created = await allowing.CreatePlanAsync(new CreatePlanRequest("ALLOWED", "Allowed", null,
            PlanVisibility.Public, 1, false, 500m, 5000m, "PKR", 0, 3, Array.Empty<EntitlementInput>()));
        Assert.True(created.IsSuccess);
        var assigned = await allowing.AssignAsync(new AssignSubscriptionRequest(tenantId, versionId, BillingCycle.Monthly));
        Assert.True(assigned.IsSuccess);
    }

    [Fact]
    public async Task Payment_instruction_maintenance_is_denied_without_platform_permission()
    {
        // D-037: payment instructions are platform-maintained reference data. The
        // upsert denies through the standard guard failure, and both list surfaces
        // fail closed to empty for a caller without the permission — the tenant list
        // included, since its guard is the tenant view permission.
        var denying = Service(DenyAll);
        var denied = await denying.UpsertPaymentInstructionAsync(new UpsertPaymentInstructionRequest(
            "JazzCash", "Some Title", "0300-1", null));
        Assert.False(denied.IsSuccess);
        Assert.Equal("subscription.forbidden", denied.Failure!.Code);
        Assert.Equal(403, denied.Failure.HttpStatus);

        Assert.Empty(await denying.ListPaymentInstructionsAsync());
        Assert.Empty(await denying.ListTenantPaymentInstructionsAsync());
    }

    [Fact]
    public async Task Due_payments_report_is_empty_without_platform_permission()
    {
        // D-040: the payments-due report is a platform list, so it follows the paged-list
        // guard convention — a caller without the platform permission (or with no checker
        // wired) sees an empty page even though open invoices exist.
        var setup = Service(AllowAll);
        var plan = await CreatePublishedPlanAsync(setup, "DUEGUARD");
        var assigned = await setup.AssignAsync(new AssignSubscriptionRequest(
            Guid.NewGuid(), plan.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.True(assigned.IsSuccess);

        // Sanity: the privileged operator does see the open invoice as due.
        var visible = await setup.ListDuePaymentsAsync(1, 10);
        Assert.Equal(1, visible.TotalCount);

        var denied = await Service(DenyAll).ListDuePaymentsAsync(1, 10);
        Assert.Equal(0, denied.TotalCount);
        Assert.Empty(denied.Items);

        var unwired = await Service(null).ListDuePaymentsAsync(1, 10);
        Assert.Equal(0, unwired.TotalCount);
        Assert.Empty(unwired.Items);
    }

    [Fact]
    public async Task Grace_extension_is_denied_without_platform_permission()
    {
        // D-041: the grace extension is a platform write on another tenant's
        // subscription, so it denies through the standard guard failure for an actor
        // without the platform permission — and fails closed with no checker wired —
        // while the privileged operator succeeds. The zero-price plan makes the
        // assigned subscription Active, a status the extension accepts.
        var setup = Service(AllowAll);
        var plan = await CreatePublishedPlanAsync(setup, "GRACEGUARD", monthlyPrice: 0);
        var tenantId = Guid.NewGuid();
        var assigned = await setup.AssignAsync(new AssignSubscriptionRequest(tenantId, plan.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.True(assigned.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, assigned.Value!.Status);

        var denied = await Service(DenyAll).ExtendGracePeriodAsync(tenantId, new ExtendGracePeriodRequest(5, "More time."));
        Assert.False(denied.IsSuccess);
        Assert.Equal("subscription.forbidden", denied.Failure!.Code);
        Assert.Equal(403, denied.Failure.HttpStatus);

        var unwired = await Service(null).ExtendGracePeriodAsync(tenantId, new ExtendGracePeriodRequest(5, "More time."));
        Assert.False(unwired.IsSuccess);
        Assert.Equal("subscription.forbidden", unwired.Failure!.Code);

        var allowed = await setup.ExtendGracePeriodAsync(tenantId, new ExtendGracePeriodRequest(5, "More time."));
        Assert.True(allowed.IsSuccess);
        Assert.Equal(5, allowed.Value!.GraceExtensionDays);
    }

    [Fact]
    public async Task System_call_scope_lets_composition_assign_without_platform_permission()
    {
        var setup = Service(AllowAll);
        var plan = await CreatePublishedPlanAsync(setup, "SYSCALL");
        var versionId = plan.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();

        // Onboarding's shape (D-026): an actor is ambient (the new business owner) and holds
        // no platform permission, but the call is the platform's own provisioning. Inside a
        // SubscriptionSystemCall scope the guard treats it as a system call; outside, the
        // same call is denied (covered by the guard test above).
        var denying = Service(DenyAll);
        using (SubscriptionSystemCall.Begin())
        {
            var assigned = await denying.AssignAsync(new AssignSubscriptionRequest(tenantId, versionId, BillingCycle.Monthly));
            Assert.True(assigned.IsSuccess);
        }
    }

    [Fact]
    public async Task Actorless_calls_fail_closed_outside_system_call_scope_and_succeed_inside()
    {
        var setup = Service(AllowAll);
        var plan = await CreatePublishedPlanAsync(setup, "NOACTOR");
        var versionId = plan.PublishedVersionId!.Value;
        var tenantId = Guid.NewGuid();

        // Even with an allow-all permission checker, an actorless call outside an explicit
        // SubscriptionSystemCall.Begin() scope must fail closed across platform, tenant, and list paths.
        var actorless = Service(AllowAll, withActor: false);

        var createDenied = await actorless.CreatePlanAsync(new CreatePlanRequest("NOACTOR2", "No Actor", null,
            PlanVisibility.Public, 1, false, 500m, 5000m, "PKR", 0, 3, Array.Empty<EntitlementInput>()));
        Assert.False(createDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", createDenied.Failure!.Code);
        Assert.Equal(403, createDenied.Failure.HttpStatus);

        var assignDenied = await actorless.AssignAsync(new AssignSubscriptionRequest(tenantId, versionId, BillingCycle.Monthly));
        Assert.False(assignDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", assignDenied.Failure!.Code);
        Assert.Equal(403, assignDenied.Failure.HttpStatus);

        _tenant.Id = tenantId;
        var currentDenied = await actorless.GetCurrentAsync();
        Assert.False(currentDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", currentDenied.Failure!.Code);
        Assert.Equal(403, currentDenied.Failure.HttpStatus);

        var requestDenied = await actorless.RequestPlanAsync(new TenantPlanRequest(versionId, BillingCycle.Monthly, StartTrial: false));
        Assert.False(requestDenied.IsSuccess);
        Assert.Equal("subscription.forbidden", requestDenied.Failure!.Code);
        Assert.Equal(403, requestDenied.Failure.HttpStatus);

        Assert.Equal(0, (await actorless.ListFeaturesAsync(1, 10)).TotalCount);
        Assert.Equal(0, (await actorless.ListTenantInvoicesAsync(1, 10)).TotalCount);

        using (SubscriptionSystemCall.Begin())
        {
            var assigned = await actorless.AssignAsync(new AssignSubscriptionRequest(tenantId, versionId, BillingCycle.Monthly));
            Assert.True(assigned.IsSuccess);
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
