using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Orders.Tests;

/// <summary>
/// P1-3 regression (independent review): cursor ordering inside a
/// same-timestamp cluster must be PostgreSQL uuid order (canonical
/// "N" ordinal) by explicit contract — never Guid.CompareTo, whose
/// ordering is a runtime detail; a mismatch between the EF scan
/// and the fan-out cursor advance would skip rows. Real
/// reader over real EF/SQLite (text Guid storage orders identically
/// to uuid memcmp for the "D"/"N" hex shapes).
/// </summary>
public sealed class OrderNotificationScanReaderTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly OrdersDbContext _db;
    private static readonly DateTime At = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

    // Uuid order across the sign boundary: low < mid < high.
    private static readonly Guid Low = Guid.Parse("00000001-0000-0000-0000-000000000000");
    private static readonly Guid Mid = Guid.Parse("40000000-0000-0000-0000-000000000000");
    private static readonly Guid High = Guid.Parse("80000000-0000-0000-0000-000000000000");

    public OrderNotificationScanReaderTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(new DbContextOptionsBuilder<OrdersDbContext>()
            .UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        foreach (var id in new[] { High, Low, Mid })
            _db.OrderNotifications.Add(new OrderNotification
            {
                Id = id, TenantId = Guid.NewGuid(),
                Kind = OrderNotificationKind.NewOrder,
                OrderId = Guid.NewGuid(), OrderNumber = "DK-1",
                BranchId = Guid.NewGuid(), CreatedAtUtc = At,
            });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }

    [Fact]
    public async Task Same_timestamp_cluster_orders_by_uuid_n_ordinal()
    {
        // Cluster spans the first-field sign boundary; expected
        // order below is uuid memcmp / "N" ordinal order.
        var reader = new OrderNotificationScanReader(_db);

        var all = await reader.ListSinceAsync(At.AddMinutes(-1), Guid.Empty, 10);
        Assert.Equal(new[] { Low, Mid, High }, all.Select(r => r.Id).ToArray());

        // Strictly-after-cursor inside the cluster.
        var afterLow = await reader.ListSinceAsync(At, Low, 10);
        Assert.Equal(new[] { Mid, High }, afterLow.Select(r => r.Id).ToArray());
        var afterMid = await reader.ListSinceAsync(At, Mid, 10);
        Assert.Equal(new[] { High }, afterMid.Select(r => r.Id).ToArray());
        Assert.Empty(await reader.ListSinceAsync(At, High, 10));

        // Deploy-seed cursor is the cluster's uuid-max row.
        var latest = await reader.GetLatestCursorAsync();
        Assert.NotNull(latest);
        Assert.Equal(At, latest!.Value.CreatedAtUtc);
        Assert.Equal(High, latest.Value.Id);
    }
}
