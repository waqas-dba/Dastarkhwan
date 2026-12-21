using System.Security.Claims;
using CoreKit.Payments.Contracts;
using CoreKit.Payments.Persistence;
using CoreKit.Payments.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Payments.Tests;

/// <summary>CodFailed episode hardening (2026-12-21): first fail and
/// repeat fail both raise, keyed to the same episode start, so the
/// Orders raiser can dedupe/recover; a later fail after collect is
/// a new episode.</summary>
public sealed class CodFailedEpisodeTests : IDisposable
{
    private sealed class RecordingNotify : IPaymentsNotificationPort
    {
        public List<DateTime?> Episodes { get; } = [];
        public Task CodFailedAsync(Guid tenantId, Guid orderId,
            CancellationToken ct = default, DateTime? episodeStartedAtUtc = null)
        {
            Episodes.Add(episodeStartedAtUtc);
            return Task.CompletedTask;
        }
    }

    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly TestTenant _tenant = new();
    private readonly FakeOrders _orders = new();
    private readonly RecordingNotify _notify = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly PaymentsDbContext _db;
    private readonly PaymentsService _svc;

    public CodFailedEpisodeTests()
    {
        _conn.Open();
        _tenant.Id = _tenantId;
        var opts = new DbContextOptionsBuilder<PaymentsDbContext>().UseSqlite(_conn).Options;
        _db = new PaymentsDbContext(opts, _tenant);
        _db.Database.EnsureCreated();
        var http = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim("sub", Guid.NewGuid().ToString()) }, "test")),
            },
        };
        _svc = new PaymentsService(_db, _tenant, http, TimeProvider.System,
            new FakePerms(), new FakeStatus(), _orders, notify: _notify);
    }

    public void Dispose() { _db.Dispose(); _conn.Dispose(); }

    [Fact]
    public async Task First_and_repeat_fail_raise_same_episode()
    {
        var orderId = Guid.NewGuid();
        _orders.Orders[orderId] = new PaymentsOrderFactsDto(
            orderId, _tenantId, Guid.NewGuid(), "DK-1", "Delivery",
            "Confirmed", "Unpaid", 1000m, 0m, 0m, "PKR", "CashOnDelivery");

        Assert.True((await _svc.FailAsync(orderId, new FailCodRequest("not home"))).IsSuccess);
        Assert.True((await _svc.FailAsync(orderId, new FailCodRequest("again"))).IsSuccess);

        Assert.Equal(2, _notify.Episodes.Count);
        Assert.NotNull(_notify.Episodes[0]);
        Assert.Equal(_notify.Episodes[0], _notify.Episodes[1]);
    }
}
