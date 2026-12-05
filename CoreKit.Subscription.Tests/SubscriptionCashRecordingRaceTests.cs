using System.Security.Claims;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;
using CoreKit.Subscription.Tests.Support;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// D-045 (Full-App Multi-Role Review, Senior Dev P2): the cash recorder's save-time
/// race mapping must recognise a PostgreSQL unique violation (23505) anywhere in the
/// exception chain, exactly like SubscriptionService.IsUniqueViolation — EF Core may
/// wrap the provider exception, and the recorder previously checked only the first
/// inner level, so a wrapped 23505 escaped as a 500 instead of the 409 conflict.
/// SQLite cannot produce an Npgsql exception, so the failure is injected at the
/// save seam: a SaveChangesInterceptor throws the crafted DbUpdateException when
/// armed, after all setup saves have completed disarmed.
/// </summary>
public sealed class SubscriptionCashRecordingRaceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly ThrowingSaveInterceptor _saveFailure = new();
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionCashRecordingRaceTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection)
                .AddInterceptors(_saveFailure).Options, _tenant);
        _db.Database.EnsureCreated();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        accessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"));
        _service = new SubscriptionService(_db, _tenant, accessor, _time, permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Wrapped_unique_violation_on_the_cash_path_maps_to_the_conflict_result()
    {
        var invoice = await OpenInvoiceAsync();
        // The provider exception nested ONE level below the DbUpdateException's inner
        // exception — the shape the recorder's old one-level check missed.
        _saveFailure.ThrowOnSave = new DbUpdateException("Save failed.",
            new InvalidOperationException("EF Core wrapped the provider exception.",
                new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", "23505")));

        var recorded = await _service.RecordCashPaymentAsync(_tenant.Id!.Value,
            new RecordCashPaymentRequest(invoice.Id, 1000m, "Paid at the counter"));

        Assert.False(recorded.IsSuccess);
        Assert.Equal(409, recorded.Failure!.HttpStatus);
        Assert.Equal("subscription.payment_pending", recorded.Failure.Code);
        // The transaction rolled back: no payment row survives the lost race.
        Assert.False(await _db.Payments.IgnoreQueryFilters().AnyAsync());
    }

    [Fact]
    public async Task Wrapped_non_unique_violation_on_the_cash_path_still_surfaces()
    {
        var invoice = await OpenInvoiceAsync();
        // A wrapped foreign-key violation (23503) is NOT an insert race the recorder
        // may reinterpret as a conflict: it must surface, not be mapped to a 409.
        _saveFailure.ThrowOnSave = new DbUpdateException("Save failed.",
            new InvalidOperationException("EF Core wrapped the provider exception.",
                new PostgresException("insert or update violates foreign key constraint", "ERROR", "ERROR", "23503")));

        await Assert.ThrowsAsync<DbUpdateException>(() => _service.RecordCashPaymentAsync(
            _tenant.Id!.Value, new RecordCashPaymentRequest(invoice.Id, 1000m, "Paid at the counter")));
    }

    // A tenant with an open (unpaid) initial invoice, set up entirely through the
    // service while the save interceptor is disarmed.
    private async Task<InvoiceDto> OpenInvoiceAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("staff_limit", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest("RACE", "Plan RACE", null, "Standard",
            PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            new[] { new EntitlementInput("digital_menu", true), new EntitlementInput("staff_limit", NumericValue: 10) }));
        Assert.True(created.IsSuccess);
        var published = await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);

        _tenant.Id = Guid.NewGuid();
        var requested = await _service.RequestPlanAsync(new TenantPlanRequest(
            published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, StartTrial: false));
        Assert.True(requested.IsSuccess);
        return (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
    }

    /// <summary>Throws the configured exception from the next save while armed; setup saves run disarmed.</summary>
    private sealed class ThrowingSaveInterceptor : SaveChangesInterceptor
    {
        public Exception? ThrowOnSave { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (ThrowOnSave is not null) throw ThrowOnSave;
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
