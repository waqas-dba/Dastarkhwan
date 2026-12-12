using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Tests.Support;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>Audit remediation 2026-12-12 C-A04: catalog list/audit reads
/// answer an honest 403 when denied (never empty-200), while a permitted
/// empty list stays a success.</summary>
public sealed class AuditRemediationCatalogTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public AuditRemediationCatalogTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(ICatalogPermissionChecker checker) => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
        checker, _tenantStatus, entitlements: new FakeEntitlementReader());

    /// <summary>Branch-only holder: ambient catalog.view passes (union), the
    /// tenant-scope check denies — the R-05 shape.</summary>
    private sealed class BranchOnlyGuard : IBranchAccessGuard
    {
        public Task<bool> HasPermissionForBranchAsync(Guid branchId, string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> HasTenantPermissionAsync(string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(string permission, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>?>(new[] { Guid.NewGuid() });
    }

    [Fact]
    public async Task Denied_lists_and_audit_are_forbidden_not_empty()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        var denied = Service(new FakeCatalogPermissionChecker());

        var products = await denied.ListProductsAsync(1, 20, null);
        Assert.False(products.IsSuccess);
        Assert.Equal("catalog.forbidden", products.Failure!.Code);
        Assert.Equal(403, products.Failure.HttpStatus);

        var menus = await denied.ListMenusAsync(1, 20);
        Assert.False(menus.IsSuccess);
        Assert.Equal("catalog.forbidden", menus.Failure!.Code);

        var audit = await denied.ListAuditAsync(1, 20);
        Assert.False(audit.IsSuccess);
        Assert.Equal("catalog.forbidden", audit.Failure!.Code);
        Assert.Equal(403, audit.Failure.HttpStatus);
    }

    [Fact]
    public async Task BranchOnlyCatalogView_CannotReadTenantAudit_R05()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        // Ambient checker allows catalog.view (branch union via header);
        // tenant-only gate must still refuse the tenant-wide audit list.
        var branchOnly = new CatalogService(
            _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
            new FakeCatalogPermissionChecker(false, CatalogPermissionNames.View),
            _tenantStatus, entitlements: new FakeEntitlementReader(),
            branchGuard: new BranchOnlyGuard());

        var audit = await branchOnly.ListAuditAsync(1, 20);
        Assert.False(audit.IsSuccess);
        Assert.Equal("catalog.forbidden", audit.Failure!.Code);
        Assert.Equal(403, audit.Failure.HttpStatus);
    }

    [Fact]
    public async Task Permitted_empty_lists_still_succeed()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        var allowed = Service(new FakeCatalogPermissionChecker(allowAll: true));

        var products = await allowed.ListProductsAsync(1, 20, null);
        Assert.True(products.IsSuccess, products.Failure?.Code);
        Assert.Equal(0, products.Value!.TotalCount);

        var audit = await allowed.ListAuditAsync(1, 20);
        Assert.True(audit.IsSuccess, audit.Failure?.Code);
    }
}
