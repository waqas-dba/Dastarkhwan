using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;
using CoreKit.Subscription.Tests.Support;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// D-044: the tenant portal alert inbox. The lifecycle persists a TenantAlert row
/// wherever it collects a D-043 alert — the payment-due row inside the lifecycle
/// transaction, the grace-ending row against the already-committed episode — and
/// dedupes on the audit entry OR the inbox row itself, so the inbox fills exactly
/// once per episode even with no alert sender registered (the production state:
/// no audit entries are ever written then). Tenants list and mark-read only their
/// own alerts; a foreign alert id is a plain not-found.
/// </summary>
public sealed class SubscriptionAlertInboxTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly Guid _actor = Guid.NewGuid();
    private readonly SaveHookInterceptor _saveHook = new();

    public SubscriptionAlertInboxTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).AddInterceptors(_saveHook).Options, _tenant);
        _db.Database.EnsureCreated();
        var accessor = new TestHttpContextAccessor(_actor);
        // No alert sender: the inbox is the channel (D-044), so these tests also
        // prove the inbox dedupe never depends on D-043 audit entries existing.
        _service = new SubscriptionService(_db, _tenant, accessor, _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Payment_due_inbox_row_persists_once_across_repeated_sweeps()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("INBOXDUE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "inboxdue");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero); // period end
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        var renewal = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Purpose == "Renewal");
        var row = Assert.Single(await _db.TenantAlerts.IgnoreQueryFilters()
            .Where(x => x.Kind == SubscriptionAlertKind.PaymentDue).ToListAsync());
        Assert.Equal(tenantId, row.TenantId);
        Assert.Equal(SubscriptionAlertKind.PaymentDue, row.Kind);
        Assert.Equal(renewal.Id, row.InvoiceId);
        Assert.Equal(renewal.Number, row.InvoiceNumber);
        Assert.Equal(1000m, row.AmountDue);
        Assert.Equal("PKR", row.Currency);
        Assert.Equal(new DateTime(2027, 1, 5, 10, 0, 0, DateTimeKind.Utc), row.GraceEndsAtUtc);
        Assert.Equal(3, row.DaysRemaining);
        Assert.Null(row.ReadAtUtc);

        // Later sweeps (still in grace, then inside the reminder window) never
        // duplicate the payment-due row for the same invoice.
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        _time.Now = new DateTimeOffset(2027, 1, 4, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        Assert.Single(await _db.TenantAlerts.IgnoreQueryFilters()
            .Where(x => x.Kind == SubscriptionAlertKind.PaymentDue).ToListAsync());
    }

    [Fact]
    public async Task Grace_ending_inbox_row_persists_once_across_repeated_sweeps()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("INBOXGRACE", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "inboxgrace");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero); // period end; grace to Jan 5
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        Assert.DoesNotContain(await _db.TenantAlerts.IgnoreQueryFilters().ToListAsync(),
            x => x.Kind == SubscriptionAlertKind.GraceEnding);

        _time.Now = new DateTimeOffset(2027, 1, 3, 10, 0, 0, TimeSpan.Zero); // exactly the 2-day lead remains
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        var row = Assert.Single(await _db.TenantAlerts.IgnoreQueryFilters().ToListAsync(),
            x => x.Kind == SubscriptionAlertKind.GraceEnding);
        Assert.Equal(tenantId, row.TenantId);
        Assert.Equal(new DateTime(2027, 1, 5, 10, 0, 0, DateTimeKind.Utc), row.GraceEndsAtUtc);
        Assert.Equal(2, row.DaysRemaining);
        Assert.NotNull(row.InvoiceId);

        _time.Now = new DateTimeOffset(2027, 1, 4, 10, 0, 0, TimeSpan.Zero); // still in the window
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        Assert.Single(await _db.TenantAlerts.IgnoreQueryFilters().ToListAsync(),
            x => x.Kind == SubscriptionAlertKind.GraceEnding);
    }

    [Fact]
    public async Task Tenant_lists_only_own_alerts_with_unread_count()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("INBOXLIST", trialDays: 0);
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantA, plan.Value!.PublishedVersionId!.Value, "inbox-a");
        await ActivatePaidSubscriptionAsync(tenantB, plan.Value!.PublishedVersionId!.Value, "inbox-b");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero); // both periods end
        Assert.True(await _service.ProcessDueAsync(50) > 0);
        // MVP-15: each tenant also has PaymentApproved + PlanActive rows
        // from activation; the payment-due row is one per tenant.
        Assert.Equal(2, await _db.TenantAlerts.IgnoreQueryFilters()
            .CountAsync(x => x.Kind == SubscriptionAlertKind.PaymentDue));

        _tenant.Id = tenantA;
        var pageA = await _service.ListTenantAlertsAsync(1, 10);
        var alertA = Assert.Single(pageA.Items, x => x.Kind == SubscriptionAlertKind.PaymentDue);
        Assert.Equal(3, pageA.TotalCount);
        Assert.False(alertA.IsRead);
        Assert.Equal(3, (await _service.GetUnreadAlertCountAsync()).Value);

        _tenant.Id = tenantB;
        var pageB = await _service.ListTenantAlertsAsync(1, 10);
        var alertB = Assert.Single(pageB.Items, x => x.Kind == SubscriptionAlertKind.PaymentDue);
        Assert.NotEqual(alertA.Id, alertB.Id);
        Assert.Equal(3, (await _service.GetUnreadAlertCountAsync()).Value);
    }

    [Fact]
    public async Task Mark_read_works_and_is_idempotent()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("INBOXREAD", trialDays: 0);
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, plan.Value!.PublishedVersionId!.Value, "inboxread");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero);
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        _tenant.Id = tenantId;
        var alert = Assert.Single((await _service.ListTenantAlertsAsync(1, 10)).Items,
            x => x.Kind == SubscriptionAlertKind.PaymentDue);
        var marked = await _service.MarkAlertReadAsync(alert.Id);
        Assert.True(marked.IsSuccess);
        Assert.True(marked.Value!.IsRead);
        Assert.NotNull(marked.Value.ReadAtUtc);
        // The PaymentApproved/PlanActive rows remain unread (per-alert).
        Assert.Equal(2, (await _service.GetUnreadAlertCountAsync()).Value);

        var again = await _service.MarkAlertReadAsync(alert.Id);
        Assert.True(again.IsSuccess);
        Assert.Equal(marked.Value.ReadAtUtc, again.Value!.ReadAtUtc);
    }

    [Fact]
    public async Task Mark_all_read_marks_only_own_unread_and_is_idempotent()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("INBOXALL", trialDays: 0);
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantA, plan.Value!.PublishedVersionId!.Value, "inbox-all-a");
        await ActivatePaidSubscriptionAsync(tenantB, plan.Value!.PublishedVersionId!.Value, "inbox-all-b");
        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero);
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        _tenant.Id = tenantA;
        var marked = await _service.MarkAllAlertsReadAsync();
        Assert.True(marked.IsSuccess);
        Assert.Equal(3, marked.Value); // PaymentDue + PaymentApproved + PlanActive
        Assert.Equal(0, (await _service.GetUnreadAlertCountAsync()).Value);
        // Idempotent repeat: nothing newly marked.
        Assert.Equal(0, (await _service.MarkAllAlertsReadAsync()).Value);
        // The other tenant's alert is untouched.
        _tenant.Id = tenantB;
        Assert.Equal(3, (await _service.GetUnreadAlertCountAsync()).Value);
    }

    [Fact]
    public async Task Mark_read_for_another_tenants_alert_is_not_found()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("INBOXFOREIGN", trialDays: 0);
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantA, plan.Value!.PublishedVersionId!.Value, "inbox-fa");
        await ActivatePaidSubscriptionAsync(tenantB, plan.Value!.PublishedVersionId!.Value, "inbox-fb");

        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero);
        Assert.True(await _service.ProcessDueAsync(50) > 0);

        _tenant.Id = tenantA;
        var foreignId = (await _db.TenantAlerts.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantB && x.Kind == SubscriptionAlertKind.PaymentDue)).Id;
        var result = await _service.MarkAlertReadAsync(foreignId);
        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.alert_not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);

        // The other tenant's alert is untouched.
        var foreign = await _db.TenantAlerts.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantB && x.Kind == SubscriptionAlertKind.PaymentDue);
        Assert.Null(foreign.ReadAtUtc);
    }

    // ---- Must-fix 7: mark-all loops, truthful count, duplicate-only swallow ----

    private async Task<List<Guid>> SeedAlertsAsync(Guid tenantId, int count)
    {
        var now = _time.Now.UtcDateTime;
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            _db.TenantAlerts.Add(new TenantAlert
            {
                Id = id, TenantId = tenantId, Kind = SubscriptionAlertKind.PaymentDue,
                PlanName = "Plan", AmountDue = 1000m, Currency = "PKR",
                PeriodStartUtc = now, PeriodEndUtc = now.AddMonths(1),
                CreatedAtUtc = now.AddSeconds(i),
            });
        }
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return ids;
    }

    [Fact]
    public async Task Mark_all_read_loops_past_one_batch_until_none_remain()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        await SeedAlertsAsync(tenantId, 1005);
        Assert.Equal(1005, (await _service.GetUnreadAlertCountAsync()).Value);

        var marked = await _service.MarkAllAlertsReadAsync();
        Assert.True(marked.IsSuccess, marked.Failure?.Code);
        Assert.Equal(1005, marked.Value);
        Assert.Equal(0, (await _service.GetUnreadAlertCountAsync()).Value);
        Assert.Equal(0, (await _service.MarkAllAlertsReadAsync()).Value);
    }

    [Fact]
    public async Task Mark_all_read_surfaces_non_duplicate_database_failure()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        await SeedAlertsAsync(tenantId, 3);
        _saveHook.OnSave = () => throw new DbUpdateException("Save failed.",
            new PostgresException("foreign key violation", "ERROR", "ERROR", "23503"));

        await Assert.ThrowsAsync<DbUpdateException>(() => _service.MarkAllAlertsReadAsync());
        _db.ChangeTracker.Clear();
        Assert.Equal(3, (await _service.GetUnreadAlertCountAsync()).Value);
    }

    [Fact]
    public async Task Mark_all_read_retries_only_the_duplicate_race_and_counts_own_marks()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var ids = await SeedAlertsAsync(tenantId, 3);
        // A concurrent mark by the same user wins one row between the
        // select and the insert; the batch loses with a unique violation.
        _saveHook.OnSave = () =>
        {
            _saveHook.OnSave = null;
            using var other = new SubscriptionDbContext(
                _testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
            other.TenantAlertReads.Add(new TenantAlertRead
            {
                AlertId = ids[0], TenantId = tenantId, UserId = _actor,
                ReadAtUtc = _time.Now.UtcDateTime,
            });
            other.SaveChanges();
            throw new DbUpdateException("Save failed.",
                new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", "23505"));
        };

        var marked = await _service.MarkAllAlertsReadAsync();
        Assert.True(marked.IsSuccess, marked.Failure?.Code);
        Assert.Equal(2, marked.Value); // only this call's own marks
        Assert.Equal(0, (await _service.GetUnreadAlertCountAsync()).Value);
    }

    /// <summary>Runs a hook on the next save while armed (race/failure injection).</summary>
    private sealed class SaveHookInterceptor : SaveChangesInterceptor
    {
        public Action? OnSave { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            OnSave?.Invoke();
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private async Task PayInvoiceAsync(Guid invoiceId, decimal total, string key)
    {
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoiceId,
            "BankTransfer", $"REF-{key}", _time.Now.UtcDateTime, total, null, $"key-{key}", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
    }

    private async Task ActivatePaidSubscriptionAsync(Guid tenantId, Guid planVersionId, string key)
    {
        _tenant.Id = tenantId;
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, planVersionId, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        await PayInvoiceAsync(invoice.Id, invoice.Total, key);
        var current = await _service.GetCurrentAsync();
        Assert.Equal(SubscriptionStatus.Active, current.Value!.Status);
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
