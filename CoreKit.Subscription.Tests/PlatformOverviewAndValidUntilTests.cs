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
/// MVP-05 platform overview aggregates (stock counts by effective
/// status, invoiced/collected/outstanding separated by currency, no
/// cross-currency sums) and MVP-04 entitlement ValidUntilUtc stamping.
/// Sandbox SQLite evidence.
/// </summary>
public sealed class PlatformOverviewAndValidUntilTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private DateTime Now => _time.Now.UtcDateTime;

    public PlatformOverviewAndValidUntilTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private async Task<TenantSubscription> SeedSubAsync(
        SubscriptionStatus status, decimal price = 1000m, string currency = "PKR",
        Action<TenantSubscription>? tune = null)
    {
        var tenantId = Guid.NewGuid();
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + tenantId.ToString("N")[..8], Name = "Plan",
            Visibility = PlanVisibility.Public, Status = PlanStatus.Published, CreatedAtUtc = Now,
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "Plan",
            MonthlyPrice = price, AnnualPrice = price * 10, GracePeriodDays = 3,
            Status = PlanStatus.Published, CreatedAtUtc = Now, Currency = currency,
        };
        var sub = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id, PlanVersionId = version.Id,
            Status = status, BillingCycle = BillingCycle.Monthly, AgreedPrice = price,
            Currency = currency, PlanNameSnapshot = "Plan", PlanVersionNumber = 1,
            GracePeriodDays = 3, StartsAtUtc = Now.AddDays(-10),
            CurrentPeriodStartsAtUtc = Now.AddDays(-10), CurrentPeriodEndsAtUtc = Now.AddDays(20),
        };
        tune?.Invoke(sub);
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(sub);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return sub;
    }

    private async Task SeedInvoiceAsync(TenantSubscription sub, decimal total, decimal paid,
        string currency, InvoiceStatus status, DateTime issuedAt)
    {
        _db.Invoices.Add(new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = sub.TenantId, SubscriptionId = sub.Id,
            Number = "INV-" + Guid.NewGuid().ToString("N")[..8],
            OperationKey = Guid.NewGuid().ToString("N"), Purpose = InvoicePurposes.Renewal,
            IssuedAtUtc = issuedAt, DueAtUtc = issuedAt.AddDays(7),
            PeriodStartUtc = issuedAt, PeriodEndUtc = issuedAt.AddDays(30),
            Currency = currency, Subtotal = total, Total = total, Paid = paid, Status = status,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task SeedPaymentAsync(TenantSubscription sub, decimal amount, string currency,
        ManualPaymentStatus status, DateTime? verifiedAt)
    {
        // FK target only: a void, out-of-window invoice so the payment
        // seed never pollutes the invoiced/outstanding aggregates.
        var anchor = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = sub.TenantId, SubscriptionId = sub.Id,
            Number = "INV-" + Guid.NewGuid().ToString("N")[..8],
            OperationKey = Guid.NewGuid().ToString("N"), Purpose = InvoicePurposes.Renewal,
            IssuedAtUtc = Now.AddDays(-60), DueAtUtc = Now.AddDays(-53),
            PeriodStartUtc = Now.AddDays(-60), PeriodEndUtc = Now.AddDays(-30),
            Currency = currency, Subtotal = amount, Total = amount, Paid = amount,
            Status = InvoiceStatus.Void,
        };
        _db.Invoices.Add(anchor);
        _db.Payments.Add(new ManualPayment
        {
            Id = Guid.NewGuid(), TenantId = sub.TenantId, InvoiceId = anchor.Id,
            IdempotencyKey = Guid.NewGuid().ToString("N"), Amount = amount, Currency = currency,
            Method = "BankTransfer", Reference = Guid.NewGuid().ToString("N"),
            PaidAtUtc = Now, Status = status, SubmittedAtUtc = Now, VerifiedAtUtc = verifiedAt,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Overview_counts_stock_by_effective_status_and_separates_currencies()
    {
        var active = await SeedSubAsync(SubscriptionStatus.Active);
        await SeedSubAsync(SubscriptionStatus.Active, price: 0m); // active, not paying
        await SeedSubAsync(SubscriptionStatus.Trialing,
            tune: s => { s.TrialEndsAtUtc = Now.AddDays(5); s.CurrentPeriodEndsAtUtc = Now.AddDays(5); });
        // Unswept: period ended yesterday, grace still running => PastDue + paying.
        await SeedSubAsync(SubscriptionStatus.Active,
            tune: s => s.CurrentPeriodEndsAtUtc = Now.AddDays(-1));
        await SeedSubAsync(SubscriptionStatus.Suspended);
        await SeedSubAsync(SubscriptionStatus.Pending);
        await SeedSubAsync(SubscriptionStatus.Expired); // history, not stock

        await SeedInvoiceAsync(active, 1000m, 1000m, "PKR", InvoiceStatus.Paid, Now.AddDays(-2));
        await SeedInvoiceAsync(active, 500m, 100m, "PKR", InvoiceStatus.Issued, Now.AddDays(-1));
        await SeedInvoiceAsync(active, 50m, 0m, "USD", InvoiceStatus.Overdue, Now.AddDays(-3));
        await SeedInvoiceAsync(active, 9999m, 0m, "PKR", InvoiceStatus.Void, Now.AddDays(-1));
        await SeedInvoiceAsync(active, 7777m, 0m, "PKR", InvoiceStatus.Issued, Now.AddDays(-60)); // outside window, still outstanding
        await SeedPaymentAsync(active, 1000m, "PKR", ManualPaymentStatus.Approved, Now.AddDays(-2));
        await SeedPaymentAsync(active, 25m, "USD", ManualPaymentStatus.Approved, Now.AddDays(-1));
        await SeedPaymentAsync(active, 555m, "PKR", ManualPaymentStatus.PendingReview, null);

        var result = await _service.GetPlatformOverviewAsync(30);

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var o = result.Value!;
        Assert.Equal(2, o.ActiveSubscriptions);
        Assert.Equal(2, o.PayingSubscriptions); // priced active + in-grace
        Assert.Equal(1, o.TrialSubscriptions);
        Assert.Equal(1, o.PastDueSubscriptions);
        Assert.Equal(1, o.SuspendedSubscriptions);
        Assert.Equal(1, o.PendingSubscriptions);
        Assert.Equal(30, o.PeriodDays);
        // Invoiced in window, void excluded, currencies separate.
        Assert.Equal(new[] { new CurrencyTotalDto("PKR", 1500m), new CurrencyTotalDto("USD", 50m) },
            o.InvoicedByCurrency.ToArray());
        Assert.Equal(new[] { new CurrencyTotalDto("PKR", 1000m), new CurrencyTotalDto("USD", 25m) },
            o.CollectedByCurrency.ToArray());
        // Outstanding is all open dues: 400 + 7777 PKR, 50 USD.
        Assert.Equal(new[] { new CurrencyTotalDto("PKR", 8177m), new CurrencyTotalDto("USD", 50m) },
            o.OutstandingByCurrency.ToArray());
    }

    [Fact]
    public async Task Overview_rejects_out_of_range_period()
    {
        var result = await _service.GetPlatformOverviewAsync(0);
        Assert.False(result.IsSuccess);
        Assert.Equal(400, result.Failure!.HttpStatus);
    }

    [Fact]
    public async Task Entitlement_answer_carries_its_time_bound()
    {
        var sub = await SeedSubAsync(SubscriptionStatus.Active,
            tune: s => { s.CurrentPeriodEndsAtUtc = Now.AddDays(10); s.GraceExtensionDays = 2; });
        _db.Features.Add(new SubscriptionFeature
        {
            Key = "store.digital_menu", Name = "Online menu", Type = EntitlementType.Boolean,
            Active = true, CreatedAtUtc = Now,
        });
        // Override leg (published-version entitlements are immutable
        // by design, so a direct PlanEntitlement seed is refused).
        _db.Overrides.Add(new SubscriptionOverride
        {
            SubscriptionId = sub.Id,
            FeatureKey = "store.digital_menu", BooleanValue = true,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var reader = new SubscriptionEntitlementReader(_db, _time);
        var dto = await reader.GetEntitlementAsync(sub.TenantId, "store.digital_menu");

        Assert.True(dto.Configured);
        // Period end + grace (3) + banked extension (2) = the instant
        // entitlement ends on time alone; caches must not pass it.
        Assert.Equal(Now.AddDays(15), dto.ValidUntilUtc);
    }

    [Fact]
    public async Task Scheduled_cancellation_caps_the_time_bound()
    {
        var sub = await SeedSubAsync(SubscriptionStatus.Active,
            tune: s => { s.CurrentPeriodEndsAtUtc = Now.AddDays(20); s.CancelAtUtc = Now.AddDays(4); });
        _db.Features.Add(new SubscriptionFeature
        {
            Key = "store.digital_menu", Name = "Online menu", Type = EntitlementType.Boolean,
            Active = true, CreatedAtUtc = Now,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var reader = new SubscriptionEntitlementReader(_db, _time);
        var dto = await reader.GetEntitlementAsync(sub.TenantId, "store.digital_menu");
        Assert.Equal(Now.AddDays(4), dto.ValidUntilUtc);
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
