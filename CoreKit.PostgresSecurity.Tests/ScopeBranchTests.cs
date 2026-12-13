using CoreKit.Access.Rls;
using CoreKit.Catalog.Persistence;
using CoreKit.PostgresSecurity.Tests.Support;
using CoreKit.Tenant.Abstractions;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Audit §K scenarios 7, 8, 10 and 11: raw SQL is bounded by the policies, EF's
/// IgnoreQueryFilters cannot bypass them, and the platform/system branches answer only
/// to their own session context — never to a tenant context.
/// </summary>
public sealed class ScopeBranchTests : PgSecurityTestBase
{
    [Fact]
    public async Task RawSql_IsBoundedByThePolicy()
    {
        if (!Available) return;

        // No EF anywhere in this scenario: a hand-written query over a raw connection.
        var tenants = await AsAppAsync((c, t) => GuidsAsync(c, t,
            """SELECT "TenantId" FROM subscription."SUB_Subscriptions" """), tenant: SeedData.TenantA);

        Assert.Equal(new[] { SeedData.TenantA }, tenants);
    }

    [Fact]
    public async Task IgnoreQueryFilters_DoesNotBypassRowLevelSecurity()
    {
        if (!Available) return;

        // The EF filter is removed entirely; only RLS (fed by the real interceptor stack
        // from the ambient RlsContext) can bound this query — and it bounds it to A.
        var rls = new RlsContext();
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(Db!.AppConnectionString)
            .AddInterceptors(
                new RlsConnectionInterceptor(rls),
                new RlsCommandInterceptor(rls),
                new RlsTransactionInterceptor(rls))
            .Options;

        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        {
            await using var db = new CatalogDbContext(options, new FixedTenant(SeedData.TenantA));
            var products = await db.Products.IgnoreQueryFilters().AsNoTracking().ToListAsync();
            Assert.Equal(new[] { SeedData.ProductA }, products.Select(p => p.Id));
        }
    }

    [Fact]
    public async Task PlatformMembers_AnswerOnlyToPlatformOrSystemScope()
    {
        if (!Available) return;

        var asTenant = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."ACCESS_PlatformMembers" """), tenant: SeedData.TenantA);
        var asPlatform = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."ACCESS_PlatformMembers" """), platform: true);
        var asSystem = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."ACCESS_PlatformMembers" """), system: true);
        var asNobody = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."ACCESS_PlatformMembers" """));

        Assert.Equal(0, asTenant);
        Assert.Equal(1, asPlatform);
        Assert.Equal(1, asSystem);
        Assert.Equal(0, asNobody);
    }

    [Fact]
    public async Task AccessScopeTables_FollowTheScopePredicate()
    {
        if (!Available) return;

        // Tenant A sees its own tenant-scope role AND its branch-scope
        // role (Phase 2 Lane B branch leg: BranchA belongs to tenant A)
        // — not the platform role, not tenant B's branch role, and no
        // cache invalidations outside its scope.
        var rolesAsA = await AsAppAsync((c, t) => GuidsAsync(c, t,
            """SELECT "Id" FROM access."ACCESS_Roles" """), tenant: SeedData.TenantA);
        Assert.Equal(new[] { SeedData.RoleTenantA, SeedData.RoleBranchA }.OrderBy(x => x), rolesAsA.OrderBy(x => x));

        var invalidationsAsA = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."CacheInvalidations" """), tenant: SeedData.TenantA);
        Assert.Equal(2, invalidationsAsA); // tenant A + branch A

        // The platform branch sees across scopes (roles of every scope, all invalidations).
        var rolesAsPlatform = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."ACCESS_Roles" """), platform: true);
        var invalidationsAsPlatform = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."CacheInvalidations" """), platform: true);
        Assert.Equal(4, rolesAsPlatform); // tenant A + platform + branch A + branch B
        Assert.Equal(4, invalidationsAsPlatform);

        // Role permissions follow their parent role's scope (EXISTS over ACCESS_Roles).
        var permissionsAsA = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."ACCESS_RolePermissions" """), tenant: SeedData.TenantA);
        var permissionsAsPlatform = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."ACCESS_RolePermissions" """), platform: true);
        Assert.Equal(2, permissionsAsA); // tenant role + branch A role
        Assert.Equal(4, permissionsAsPlatform);
    }

    [Fact]
    public async Task SystemScope_SeesAcrossTenants_TenantScopeDoesNot()
    {
        if (!Available) return;

        var outboxAsSystem = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM tenant."TENANT_OutboxMessages" """), system: true);
        var outboxAsA = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM tenant."TENANT_OutboxMessages" """), tenant: SeedData.TenantA);
        var storesAsSystem = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM store."STO_Stores" """), system: true);

        Assert.Equal(2, outboxAsSystem);
        Assert.Equal(1, outboxAsA);
        Assert.Equal(2, storesAsSystem);
    }

    [Fact]
    public async Task SystemScope_CanClaimOutboxAcrossTenants_LikeTheWorker()
    {
        if (!Available) return;

        // Scenario 11's write shape: the Tenant outbox dispatcher's claim is a
        // cross-tenant UPDATE that only the system branch permits. Under a tenant
        // scope the same statement touches only that tenant's row.
        var claimedAsSystem = await AsAppAsync((c, t) => ExecAsync(c, t,
            """UPDATE tenant."TENANT_OutboxMessages" SET "LeaseExpiresAt" = now() + interval '5 minutes' WHERE "Status" = 'Pending' """),
            system: true);
        var claimedAsTenant = await AsAppAsync((c, t) => ExecAsync(c, t,
            """UPDATE tenant."TENANT_OutboxMessages" SET "LeaseExpiresAt" = now() + interval '5 minutes' WHERE "Status" = 'Pending' """),
            tenant: SeedData.TenantA);

        Assert.Equal(2, claimedAsSystem);
        Assert.Equal(1, claimedAsTenant);
    }

    private sealed class FixedTenant(Guid id) : ICurrentTenant
    {
        public bool IsResolved => true;
        public Guid? Id => id;
        public Guid RequiredId => id;
        public IDisposable Change(Guid? tenantId) => throw new NotSupportedException();
    }
}
