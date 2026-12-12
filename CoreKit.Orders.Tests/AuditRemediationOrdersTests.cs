using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using CoreKit.Orders.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Orders.Tests;

/// <summary>Audit remediation 2026-12-12: D-01 table-session branch
/// validation, D-04 delivery-board active cap + truncation signal.</summary>
public sealed class AuditRemediationOrdersTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchTableResolver _tables = new() { Strict = true };

    public AuditRemediationOrdersTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Opening_a_session_requires_a_real_table_on_that_branch()
    {
        var s = OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus,
            tableNames: _tables);

        // Bogus table id.
        var bogus = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, Guid.NewGuid()));
        Assert.False(bogus.IsSuccess);
        Assert.Equal("orders.not_found", bogus.Failure!.Code);
        Assert.Equal(404, bogus.Failure.HttpStatus);

        // Real table, but registered to a different branch.
        var otherBranchTable = Guid.NewGuid();
        _tables.AddTable(s.TenantId, Guid.NewGuid(), otherBranchTable, "Table 9");
        var wrongBranch = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, otherBranchTable));
        Assert.False(wrongBranch.IsSuccess);
        Assert.Equal("orders.not_found", wrongBranch.Failure!.Code);

        Assert.Empty(await _db.TableSessions.IgnoreQueryFilters().ToListAsync());

        // The real table on this branch opens normally.
        var realTable = Guid.NewGuid();
        _tables.AddTable(s.TenantId, s.BranchId, realTable, "Table 1");
        var opened = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, realTable));
        Assert.True(opened.IsSuccess, opened.Failure?.Code);
        Assert.Equal(realTable, opened.Value!.TableId);
    }

    [Fact]
    public async Task Board_caps_active_at_200_oldest_first_and_signals_truncation()
    {
        var tenantId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = Enumerable.Range(0, 205).Select(i => new Order
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = Guid.NewGuid(),
            BranchId = branchId, OrderNumber = $"DK-{i:D4}",
            Channel = OrderChannel.Website, OrderType = OrderType.Delivery,
            OrderStatus = OrderStatus.Ready, CustomerName = "C",
            CustomerPhone = "03001234567", Currency = "PKR",
            IdempotencyKey = $"k-{i}", IdempotencyFingerprint = new string('a', 64),
            CreatedAtUtc = start.AddMinutes(i)
        }).ToArray();
        _db.Orders.AddRange(rows);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var board = await new OrderDeliveryFactsReader(_db)
            .ListDeliveryOrderFactsAsync(tenantId, branchId);

        Assert.Equal(205, board.TotalActive);
        Assert.True(board.Truncated);
        Assert.Equal(200, board.Items.Count);
        // Oldest-first selection: the five newest are the ones left off.
        Assert.Contains(board.Items, f => f.OrderId == rows[0].Id);
        Assert.All(rows.Skip(200), r =>
            Assert.DoesNotContain(board.Items, f => f.OrderId == r.Id));
    }
}
