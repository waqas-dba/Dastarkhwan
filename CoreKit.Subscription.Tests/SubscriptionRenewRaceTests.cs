using System.Security.Claims;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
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
/// API-5 (D-066): RenewAsync's check-then-insert used to leave the OperationKey
/// unique-index race unhandled, so a concurrent double-renew (tenant request
/// vs lifecycle sweep, or two tenant requests) degraded to the platform's
/// generic concurrency 409. The fix mirrors the payment-submission race
/// pattern: on a 23505 at save time, re-read the winning invoice by operation
/// key and return it as the replay result. SQLite cannot produce the provider
/// exception, so — the SubscriptionCashRecordingRaceTests pattern — a
/// SaveChangesInterceptor commits the winning invoice through a second
/// context and then throws the crafted DbUpdateException, which is exactly
/// the state the loser of the real PostgreSQL race observes.
/// </summary>
public sealed class SubscriptionRenewRaceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly WinningInvoiceInterceptor _race = new();
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionRenewRaceTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection)
                .AddInterceptors(_race).Options, _tenant);
        _db.Database.EnsureCreated();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        accessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"));
        _service = new SubscriptionService(_db, _tenant, accessor, _time, permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
        _race.WinnerFactory = InsertWinnerInvoiceAsync;
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task A_renewal_that_loses_the_operation_key_race_returns_the_winning_invoice()
    {
        var (subscriptionId, periodEnd) = await ActiveSubscriptionAsync();
        var operationKey = $"cycle:{subscriptionId:N}:{periodEnd.Ticks}";
        _race.Arm(operationKey, new DbUpdateException("Save failed.",
            new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", "23505")));

        var renewal = await _service.RenewAsync();

        Assert.True(renewal.IsSuccess);
        Assert.Equal(_race.WinnerId, renewal.Value!.Id);
        Assert.Equal(subscriptionId, renewal.Value.SubscriptionId);
        // Exactly one invoice carries the operation key: the winner's.
        Assert.Equal(1, await _db.Invoices.IgnoreQueryFilters().CountAsync(x => x.OperationKey == operationKey));
    }

    [Fact]
    public async Task A_non_unique_database_failure_during_renewal_still_surfaces()
    {
        var (subscriptionId, periodEnd) = await ActiveSubscriptionAsync();
        var operationKey = $"cycle:{subscriptionId:N}:{periodEnd.Ticks}";
        // A wrapped foreign-key violation (23503) is not the operation-key race:
        // it must surface, not be reinterpreted as a replay.
        _race.Arm(operationKey, new DbUpdateException("Save failed.",
            new InvalidOperationException("EF Core wrapped the provider exception.",
                new PostgresException("insert or update violates foreign key constraint", "ERROR", "ERROR", "23503"))));

        await Assert.ThrowsAsync<DbUpdateException>(() => _service.RenewAsync());
    }

    // Commits the winning renewal invoice through a SECOND context on the same
    // connection (no interceptor attached), as the concurrent winner would.
    private async Task InsertWinnerInvoiceAsync(string operationKey)
    {
        var current = await _service.GetCurrentAsync();
        Assert.True(current.IsSuccess);
        var periodStart = current.Value!.CurrentPeriodEndsAtUtc!.Value;
        await using var winnerDb = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = _tenant.Id!.Value, SubscriptionId = current.Value.Id,
            Number = "DK-WINNER", OperationKey = operationKey, Purpose = "Renewal",
            IssuedAtUtc = _time.Now.UtcDateTime, DueAtUtc = _time.Now.UtcDateTime.AddDays(14),
            PeriodStartUtc = periodStart, PeriodEndUtc = periodStart.AddDays(30), Currency = "PKR",
            Subtotal = 1000m, Total = 1000m, Paid = 0m, Status = InvoiceStatus.Issued
        };
        invoice.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = invoice.Id, Description = "Winning renewal",
            Quantity = 1, UnitPrice = 1000m, Amount = 1000m
        });
        winnerDb.Invoices.Add(invoice);
        await winnerDb.SaveChangesAsync();
        _race.WinnerId = invoice.Id;
    }

    // A paid-up Active subscription whose initial invoice is settled, so
    // RenewAsync reaches its insert (an open invoice would short-circuit it).
    private async Task<(Guid SubscriptionId, DateTime PeriodEnd)> ActiveSubscriptionAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("staff_limit", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest("RENEWRACE", "Plan RENEWRACE", null, "Standard",
            PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            new[] { new EntitlementInput("digital_menu", true), new EntitlementInput("staff_limit", NumericValue: 10) }));
        Assert.True(created.IsSuccess);
        var published = await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);

        _tenant.Id = Guid.NewGuid();
        var requested = await _service.RequestPlanAsync(new TenantPlanRequest(
            published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, StartTrial: false));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "REF-RENEWRACE", _time.Now.UtcDateTime, 1000m, null, "key-renewrace"));
        Assert.True(payment.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);
        var current = await _service.GetCurrentAsync();
        Assert.True(current.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, current.Value!.Status);
        return (current.Value.Id, current.Value.CurrentPeriodEndsAtUtc!.Value);
    }

    /// <summary>While armed, the next save first commits the winning invoice, then throws.</summary>
    private sealed class WinningInvoiceInterceptor : SaveChangesInterceptor
    {
        private string? _operationKey;
        private Exception? _failure;

        public Func<string, Task>? WinnerFactory { get; set; }
        public Guid WinnerId { get; set; }

        public void Arm(string operationKey, Exception failure)
        {
            _operationKey = operationKey;
            _failure = failure;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_failure is not null && WinnerFactory is not null)
            {
                var failure = _failure;
                var operationKey = _operationKey!;
                _failure = null; // fire once: the winner's own save and any retry run clean
                await WinnerFactory(operationKey);
                throw failure;
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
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
