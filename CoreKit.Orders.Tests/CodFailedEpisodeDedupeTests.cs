using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Orders.Tests;

/// <summary>CodFailed episode hardening (2026-12-21): the inbox raise
/// is deduped per fail episode so a lost first raise recovers on
/// Payments' repeat-fail path without ever duplicating, and a
/// reopen→fail cycle raises its own row.</summary>
public sealed class CodFailedEpisodeDedupeTests : IDisposable
{
    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly TestTime _time = new();
    private readonly OrdersDbContext _db;
    private readonly OrderNotificationRaiser _raiser;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _orderId = Guid.NewGuid();

    public CodFailedEpisodeDedupeTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseSqlite(_connection).Options;
        _db = new OrdersDbContext(options);
        _db.Database.EnsureCreated();
        _db.Orders.Add(new Order
        {
            Id = _orderId,
            TenantId = _tenantId,
            StoreId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            OrderNumber = "DK-1",
            CustomerName = "Test",
            CustomerPhone = "+923000000000",
            IdempotencyKey = "test-key",
            IdempotencyFingerprint = "test-fingerprint",
            Total = 1000m,
        });
        _db.SaveChanges();
        _raiser = new OrderNotificationRaiser(_db, _time);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }

    private Task<int> RowCountAsync() => _db.OrderNotifications
        .IgnoreQueryFilters()
        .CountAsync(x => x.Kind == OrderNotificationKind.CodFailed);

    [Fact]
    public async Task Repeat_raise_same_episode_does_not_duplicate()
    {
        var episode = _time.Now.UtcDateTime;
        await _raiser.RaiseOrderNotificationAsync(_tenantId, _orderId,
            OrderNotificationKind.CodFailed, episodeStartedAtUtc: episode);
        _time.Now = _time.Now.AddMinutes(5);
        await _raiser.RaiseOrderNotificationAsync(_tenantId, _orderId,
            OrderNotificationKind.CodFailed, episodeStartedAtUtc: episode);
        Assert.Equal(1, await RowCountAsync());
    }

    [Fact]
    public async Task Lost_first_raise_recovers_on_repeat()
    {
        // First raise never landed; the recovery re-raise carries the
        // episode start and creates the row.
        var episode = _time.Now.UtcDateTime.AddMinutes(-3);
        await _raiser.RaiseOrderNotificationAsync(_tenantId, _orderId,
            OrderNotificationKind.CodFailed, episodeStartedAtUtc: episode);
        Assert.Equal(1, await RowCountAsync());
    }

    [Fact]
    public async Task New_episode_after_reopen_raises_again()
    {
        var first = _time.Now.UtcDateTime;
        await _raiser.RaiseOrderNotificationAsync(_tenantId, _orderId,
            OrderNotificationKind.CodFailed, episodeStartedAtUtc: first);
        _time.Now = _time.Now.AddHours(2);
        var second = _time.Now.UtcDateTime;
        await _raiser.RaiseOrderNotificationAsync(_tenantId, _orderId,
            OrderNotificationKind.CodFailed, episodeStartedAtUtc: second);
        Assert.Equal(2, await RowCountAsync());
    }
}
