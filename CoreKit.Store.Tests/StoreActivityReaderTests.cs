using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using CoreKit.Store.Tests.Support;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// Business tab shop-activity reader (2027-01-02): audit rows
/// enriched into plain structured rows — operation titles, current
/// branch/table names, deleted vocabulary, search, branch narrowing
/// (store-level rows included), and same-instant cursor paging.
/// </summary>
public sealed class StoreActivityReaderTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _storeId = Guid.NewGuid();
    private readonly Guid _branchId = Guid.NewGuid();
    private readonly Guid _otherBranchId = Guid.NewGuid();
    private readonly Guid _tableId = Guid.NewGuid();
    private static readonly DateTime Now = new(2027, 1, 2, 10, 0, 0, DateTimeKind.Utc);

    public StoreActivityReaderTests()
    {
        _connection.Open();
        _tenant.Id = _tenantId;
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _db.Stores.Add(new Domain.Store
        {
            Id = _storeId, TenantId = _tenantId, Name = "Thori Foods",
            Slug = "thori-foods", Status = StoreStatus.Active,
            CreatedAtUtc = Now.AddDays(-60),
        });
        _db.Branches.Add(new StoreBranch
        {
            Id = _branchId, TenantId = _tenantId, StoreId = _storeId,
            Name = "Main Branch", Code = "main", IsMain = true,
            Status = StoreBranchStatus.Active, CreatedAtUtc = Now.AddDays(-60),
        });
        _db.Branches.Add(new StoreBranch
        {
            Id = _otherBranchId, TenantId = _tenantId, StoreId = _storeId,
            Name = "Thori", Code = "thori", IsMain = false,
            Status = StoreBranchStatus.Active, CreatedAtUtc = Now.AddDays(-60),
        });
        _db.BranchTables.Add(new BranchTable
        {
            Id = _tableId, BranchId = _branchId, Name = "T4",
            IsActive = true, CreatedAtUtc = Now.AddDays(-60),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private async Task<Guid> AuditAsync(
        string operation, Guid? branchId, string entityType, Guid entityId,
        DateTime at, string? reason = null, Guid? actor = null)
    {
        var id = Guid.NewGuid();
        _db.AuditLogs.Add(new StoreAuditLog
        {
            Id = id, TenantId = _tenantId, StoreId = _storeId, BranchId = branchId,
            Operation = operation, EntityType = entityType,
            EntityId = entityId.ToString("N"), ActorId = actor,
            Reason = reason, OccurredAtUtc = at,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return id;
    }

    private StoreActivityFeedQuery Query(
        string kind = "all", Guid? branchId = null, string? search = null,
        DateTime? since = null, DateTime? cursorAt = null, Guid? cursorId = null,
        int limit = 50)
        => new(_tenantId, since, branchId, search, kind, cursorAt, cursorId, limit);

    [Fact]
    public async Task Audit_rows_enrich_into_plain_structured_rows()
    {
        await AuditAsync("branch.hours_updated", _branchId, "branch", _branchId, Now.AddMinutes(-5));
        await AuditAsync("table.qr_printed", _branchId, "table_qr", Guid.NewGuid(), Now.AddMinutes(-4));
        await AuditAsync("branch.delivery_paused", _branchId, "branch", _branchId, Now.AddMinutes(-3));
        await AuditAsync("store.domain_deleted", null, "domain", Guid.NewGuid(),
            Now.AddMinutes(-2), "Domain 'shop.example.com' deleted.");
        await AuditAsync("branch.closed", _otherBranchId, "branch", _otherBranchId, Now.AddMinutes(-1));

        var reader = new StoreActivityReader(_db);
        var page = await reader.QueryStoreActivityAsync(Query());
        Assert.Equal(3, page.ShopCount);
        Assert.Equal(2, page.DeletedCount);
        Assert.Equal(5, page.Rows.Count);
        Assert.Equal("Branch closed — Thori", page.Rows[0].Title);
        Assert.Equal("deleted", page.Rows[0].Category);
        Assert.True(page.Rows[0].Risk);
        var domain = page.Rows.Single(r => r.Operation == "store.domain_deleted");
        Assert.Null(domain.BranchId);
        Assert.Contains("shop.example.com", domain.Detail);
        var qr = page.Rows.Single(r => r.Operation == "table.qr_printed");
        // table_qr entity id is the QR row, not the table: no name is
        // invented when the table cannot be resolved from it.
        Assert.Equal("Table QR printed", qr.Title);
        Assert.Equal("Main Branch", qr.BranchName);
        var paused = page.Rows.Single(r => r.Operation == "branch.delivery_paused");
        Assert.Equal("Delivery paused — Main Branch", paused.Title);
        Assert.Equal("delivery", paused.TargetKind);

        // Branch narrowing keeps store-level rows, drops other branches.
        var narrowed = await reader.QueryStoreActivityAsync(Query(branchId: _branchId));
        Assert.DoesNotContain(narrowed.Rows, r => r.BranchId == _otherBranchId);
        Assert.Contains(narrowed.Rows, r => r.BranchId == null);

        var deleted = await reader.QueryStoreActivityAsync(Query(kind: "deleted"));
        Assert.Equal(2, deleted.Rows.Count);
        Assert.All(deleted.Rows, r => Assert.True(r.IsDeleted));

        var searched = await reader.QueryStoreActivityAsync(Query(search: "domain"));
        Assert.Single(searched.Rows);
    }

    [Fact]
    public async Task Same_instant_cursor_pages_without_overlap_or_loss()
    {
        for (var i = 0; i < 5; i++)
            await AuditAsync("branch.updated", _branchId, "branch", _branchId, Now);

        var reader = new StoreActivityReader(_db);
        var first = await reader.QueryStoreActivityAsync(Query(limit: 2));
        Assert.Equal(2, first.Rows.Count);
        var second = await reader.QueryStoreActivityAsync(Query(
            limit: 2, cursorAt: first.Rows[^1].OccurredAtUtc, cursorId: first.Rows[^1].Id));
        Assert.Equal(2, second.Rows.Count);
        var third = await reader.QueryStoreActivityAsync(Query(
            limit: 2, cursorAt: second.Rows[^1].OccurredAtUtc, cursorId: second.Rows[^1].Id));
        Assert.Single(third.Rows);
        var ids = first.Rows.Concat(second.Rows).Concat(third.Rows)
            .Select(r => r.Id).ToArray();
        Assert.Equal(5, ids.Distinct().Count());
    }
}
