using CoreKit.Access.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// Media lifecycle Phase D RLS review: the proof reference reads
/// behind the host media delete guard enter a NARROW system scope
/// (matching the catalog/store reference seams) while keeping the
/// explicit TenantId predicate as the isolation boundary — a
/// caller whose ambient RLS tenant differs must never silently
/// read zero rows and let the delete guard guess "unreferenced",
/// and another tenant's proofs must never leak into the scan.
/// Written under the owner gate (no test execution in that
/// program) — run with the suite.
/// </summary>
public sealed class MediaProofReferenceRlsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly RecordingRlsScope _rls = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();

    public MediaProofReferenceRlsTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options,
            _tenant, TimeProvider.System);
        _db.Database.EnsureCreated();
        // Ambient tenant deliberately differs from the explicit
        // scan tenant: the narrow system scope is what makes the
        // read correct under RLS, the predicate keeps it isolated.
        _tenant.Id = _otherTenantId;
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private SubscriptionService Service() => new(
        _db, _tenant, new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
        TimeProvider.System, rls: _rls);

    private void SeedProof(Guid tenantId, string proofUrl, ManualPaymentStatus status)
    {
        // FK chain: payment -> invoice -> subscription -> plan
        // version/plan (composite tenant keys), seeded per proof
        // following PlatformOverviewAndValidUntilTests.
        var now = DateTime.UtcNow;
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Plan", Visibility = PlanVisibility.Public,
            Status = PlanStatus.Published, CreatedAtUtc = now,
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "Plan",
            MonthlyPrice = 100m, AnnualPrice = 1000m, GracePeriodDays = 3,
            Status = PlanStatus.Published, CreatedAtUtc = now, Currency = "PKR",
        };
        var sub = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = 100m,
            Currency = "PKR", PlanNameSnapshot = "Plan", PlanVersionNumber = 1,
            GracePeriodDays = 3, StartsAtUtc = now.AddDays(-10),
            CurrentPeriodStartsAtUtc = now.AddDays(-10),
            CurrentPeriodEndsAtUtc = now.AddDays(20),
        };
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = tenantId, SubscriptionId = sub.Id,
            Number = "INV-" + Guid.NewGuid().ToString("N")[..8],
            OperationKey = Guid.NewGuid().ToString("N"),
            Purpose = InvoicePurposes.Renewal,
            IssuedAtUtc = now, DueAtUtc = now.AddDays(7),
            PeriodStartUtc = now, PeriodEndUtc = now.AddDays(30),
            Currency = "PKR", Subtotal = 100m, Total = 100m, Paid = 0m,
            Status = InvoiceStatus.Issued,
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(sub);
        _db.Invoices.Add(invoice);
        _db.Payments.Add(new ManualPayment
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            InvoiceId = invoice.Id,
            IdempotencyKey = "k-" + Guid.NewGuid().ToString("N"),
            Amount = 100m,
            Currency = "PKR",
            Method = "BankTransfer",
            Reference = "REF-" + Guid.NewGuid().ToString("N")[..8],
            PaidAtUtc = DateTime.UtcNow,
            Status = status,
            SubmittedAtUtc = DateTime.UtcNow,
            ProofUrl = proofUrl,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task ListProofMediaReferences_enters_system_scope_and_stays_tenant_isolated()
    {
        var ownUrl = $"/media/files/{_tenantId:N}/{Guid.NewGuid():N}.png";
        var otherUrl = $"/media/files/{_otherTenantId:N}/{Guid.NewGuid():N}.png";
        SeedProof(_tenantId, ownUrl, ManualPaymentStatus.PendingReview);
        SeedProof(_otherTenantId, otherUrl, ManualPaymentStatus.PendingReview);

        var references = await Service().ListProofMediaReferencesAsync(_tenantId);

        Assert.True(_rls.Entered >= 1, "narrow EnterSystem scope was not entered");
        Assert.Equal(0, _rls.Active); // scope disposed after the read
        var reference = Assert.Single(references);
        Assert.Equal(ownUrl, reference.MediaUrl);
        Assert.Equal("Payment receipt (being checked)", reference.UsedWhere);
    }

    [Fact]
    public async Task IsProofAwaitingReview_enters_system_scope_and_stays_tenant_isolated()
    {
        var ownUrl = $"/media/files/{_tenantId:N}/{Guid.NewGuid():N}.png";
        SeedProof(_tenantId, ownUrl, ManualPaymentStatus.PendingReview);

        Assert.True(await Service().IsProofAwaitingReviewAsync(_tenantId, ownUrl));
        Assert.False(await Service().IsProofAwaitingReviewAsync(_otherTenantId, ownUrl));
        Assert.True(_rls.Entered >= 2);
        Assert.Equal(0, _rls.Active);
    }

    private sealed class RecordingRlsScope : IRlsSystemScope
    {
        public int Entered { get; private set; }
        public int Active { get; private set; }

        public IDisposable EnterSystem()
        {
            Entered++;
            Active++;
            return new Scope(this);
        }

        private sealed class Scope(RecordingRlsScope owner) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Active--;
            }
        }
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id;
            Id = tenantId;
            return new Restore(this, previous);
        }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
        {
            public void Dispose() => tenant.Id = previous;
        }
    }
}
