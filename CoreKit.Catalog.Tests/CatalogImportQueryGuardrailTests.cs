using System.Data.Common;
using System.Text;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// CTO-11 query-shape guardrail: import confirm is the known per-row
/// query path. This pins its shape so a future change cannot silently
/// turn it quadratic (e.g. a per-row full-table scan or a nested
/// per-row lookup): command count must stay linear in rows with a
/// bounded per-row cost, and quadrupling rows must not multiply
/// commands by more than the row ratio plus slack. It does not demand
/// O(1) — batching the per-row applies is CTO-01/03 territory; this
/// test is the regression tripwire, with the measured budget stated.
/// </summary>
public sealed class CatalogImportQueryGuardrailTests : IDisposable
{
    private sealed class CountingInterceptor : DbCommandInterceptor
    {
        public int Count;
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        { Count++; return result; }
        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        { Count++; return result; }
        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        { Count++; return result; }
    }

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CountingInterceptor _counter = new();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly FakeStoreGateway _stores = new();

    public CatalogImportQueryGuardrailTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(
            _testDb.Builder<CatalogDbContext>(_connection).AddInterceptors(_counter).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private async Task<int> ConfirmCommandsForRowsAsync(int rows)
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        var service = new CatalogService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()),
            new TestTime { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) },
            _stores, new FakeCatalogPermissionChecker(allowAll: true),
            new FakeCatalogTenantStatusChecker(), entitlements: new FakeEntitlementReader());

        var csv = new StringBuilder("section,name,price\n");
        for (var i = 0; i < rows; i++) csv.Append($"Foods,Guardrail Item {tenantId:N}-{i},{100 + i}\n");
        var staged = await service.StageImportAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(csv.ToString())), "menu.csv");
        Assert.True(staged.IsSuccess, staged.Failure?.Message);

        _counter.Count = 0;
        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.Equal(rows, confirmed.Value!.Applied);
        return _counter.Count;
    }

    [Fact]
    public async Task Import_confirm_query_count_stays_linear_in_rows()
    {
        var small = await ConfirmCommandsForRowsAsync(5);
        var large = await ConfirmCommandsForRowsAsync(20);

        // Bounded per-row cost (generous: current shape is a handful of
        // commands per row; 15/row + fixed overhead catches blowups
        // without flaking on provider differences SQLite vs Postgres).
        Assert.True(large <= 15 * 20 + 60,
            $"confirm of 20 rows issued {large} commands (budget {15 * 20 + 60})");
        // Sub-quadratic scaling: 4x rows, at most ~5x commands.
        Assert.True(large <= small * 5 + 20,
            $"confirm commands grew {small} (5 rows) -> {large} (20 rows); expected near-linear");
    }
}
