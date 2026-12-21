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
/// P1-3 regression, billing leg: same-timestamp cluster ordering is
/// PostgreSQL uuid order (canonical "N" ordinal) by explicit
/// contract. Real TenantAlertScanReader over real EF/SQLite.
/// </summary>
public sealed class TenantAlertScanReaderTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private static readonly DateTime At = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

    private static readonly Guid Low = Guid.Parse("00000001-0000-0000-0000-000000000000");
    private static readonly Guid Mid = Guid.Parse("40000000-0000-0000-0000-000000000000");
    private static readonly Guid High = Guid.Parse("80000000-0000-0000-0000-000000000000");

    public TenantAlertScanReaderTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options, new TestTenant());
        _db.Database.EnsureCreated();
        foreach (var id in new[] { High, Low, Mid })
            _db.TenantAlerts.Add(new TenantAlert
            {
                Id = id, TenantId = Guid.NewGuid(),
                Kind = SubscriptionAlertKind.SubscriptionExpired,
                PlanName = "Plan", AmountDue = 0m,
                PeriodStartUtc = At.AddDays(-30), PeriodEndUtc = At,
                CreatedAtUtc = At,
            });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Same_timestamp_cluster_orders_by_uuid_n_ordinal()
    {
        // Cluster spans the first-field sign boundary; expected
        // order below is uuid memcmp / "N" ordinal order.
        var reader = new TenantAlertScanReader(_db);

        var all = await reader.ListSinceAsync(At.AddMinutes(-1), Guid.Empty, 10);
        Assert.Equal(new[] { Low, Mid, High }, all.Select(r => r.Id).ToArray());

        var afterLow = await reader.ListSinceAsync(At, Low, 10);
        Assert.Equal(new[] { Mid, High }, afterLow.Select(r => r.Id).ToArray());
        Assert.Empty(await reader.ListSinceAsync(At, High, 10));

        var latest = await reader.GetLatestCursorAsync();
        Assert.NotNull(latest);
        Assert.Equal(High, latest!.Value.Id);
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
}
