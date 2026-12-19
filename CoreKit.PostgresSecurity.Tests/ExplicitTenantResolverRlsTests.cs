using CoreKit.Access.Rls;
using CoreKit.PostgresSecurity.Tests.Support;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using CoreKit.Tenant.Abstractions;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// SEC-03 rehearsal (P1): the explicit-tenant resolvers
/// (StoreResolver's AsPlatformAdmin/IgnoreQueryFilters reads) under a
/// real RLS session as the runtime role, BEFORE the owner activation
/// ceremony. The audit question: do these reads stay tenant-bounded
/// when the EF filter is bypassed, and what session must a caller hold?
///
/// Expected contract proven here:
///  * Tenant session A: explicit-tenant reads for A answer; reads
///    naming B answer null (RLS bounds what the predicate names).
///  * GetBranchByIdAsync carries NO tenant predicate: under tenant
///    session A it still cannot see B's branch (RLS is the bound),
///    and under no session it sees nothing (fail closed).
///  * Background/public callers with no tenant session must enter
///    EnterTenant(resolved) or EnterSystem() explicitly — without a
///    scope the resolver answers null, never another tenant's row.
/// </summary>
public sealed class ExplicitTenantResolverRlsTests : PgSecurityTestBase
{
    private sealed class FixedTenant(Guid? id) : ICurrentTenant
    {
        public bool IsResolved => id.HasValue;
        public Guid? Id => id;
        public Guid RequiredId => id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId) => throw new NotSupportedException();
    }

    private StoreResolver Resolver(RlsContext rls, Guid? tenant)
    {
        var options = new DbContextOptionsBuilder<StoreDbContext>()
            .UseNpgsql(Db!.AppConnectionString)
            .AddInterceptors(
                new RlsConnectionInterceptor(rls),
                new RlsCommandInterceptor(rls),
                new RlsTransactionInterceptor(rls))
            .Options;
        return new StoreResolver(
            new StoreDbContext(options, new FixedTenant(tenant)), rls: rls);
    }

    [Fact]
    public async Task ExplicitTenantReads_AreBoundedByTheTenantSession()
    {
        if (!Available) return;
        var rls = new RlsContext();
        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        {
            var resolver = Resolver(rls, SeedData.TenantA);
            Assert.Equal(SeedData.StoreA,
                (await resolver.GetStoreByTenantAsync(SeedData.TenantA))?.StoreId);
            Assert.Null(await resolver.GetStoreByTenantAsync(SeedData.TenantB));
            Assert.Equal(SeedData.BranchA,
                (await resolver.GetBranchAsync(SeedData.TenantA, SeedData.BranchA))?.BranchId);
            // Explicit tenant A + B's branch id: predicate and RLS agree — null.
            Assert.Null(await resolver.GetBranchAsync(SeedData.TenantA, SeedData.BranchB));
            Assert.Null(await resolver.GetBranchAsync(SeedData.TenantB, SeedData.BranchB));
        }
    }

    [Fact]
    public async Task GetBranchById_WithoutTenantPredicate_IsStillRlsBounded()
    {
        if (!Available) return;
        var rls = new RlsContext();
        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        {
            var resolver = Resolver(rls, SeedData.TenantA);
            Assert.Equal(SeedData.BranchA,
                (await resolver.GetBranchByIdAsync(SeedData.BranchA))?.BranchId);
            // No tenant predicate in the query — RLS alone must hide B.
            Assert.Null(await resolver.GetBranchByIdAsync(SeedData.BranchB));
        }
    }

    [Fact]
    public async Task NoSession_FailsClosed_AndExplicitScopesAnswer()
    {
        if (!Available) return;
        var rls = new RlsContext();
        var resolver = Resolver(rls, tenant: null);

        // No tenant/platform/system scope: every resolver read is null,
        // never a cross-tenant leak and never an exception.
        Assert.Null(await resolver.GetStoreByTenantAsync(SeedData.TenantA));
        Assert.Null(await resolver.GetBranchByIdAsync(SeedData.BranchA));

        // The documented caller contract: narrow to the resolved tenant…
        using (rls.EnterTenant(SeedData.TenantB))
        {
            Assert.Equal(SeedData.StoreB,
                (await resolver.GetStoreByTenantAsync(SeedData.TenantB))?.StoreId);
            Assert.Null(await resolver.GetStoreByTenantAsync(SeedData.TenantA));
        }

        // …or enter system scope for genuinely cross-tenant work.
        using (rls.EnterSystem())
        {
            Assert.Equal(SeedData.BranchB,
                (await resolver.GetBranchByIdAsync(SeedData.BranchB))?.BranchId);
        }
    }
}
