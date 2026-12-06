using CoreKit.Access.Rls;
using CoreKit.PostgresSecurity.Tests.Support;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore.Storage;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Audit §K scenarios 13, 14 and 19: session-context hygiene through the REAL interceptor
/// stack (RlsConnectionInterceptor + RlsCommandInterceptor + RlsTransactionInterceptor)
/// over the runtime role — commit/rollback behaviour, connection reuse across scopes,
/// and savepoint-rollback integrity (the F-09 fix's executed proof).
/// EF query filters are disabled in these scenarios (IgnoreQueryFilters): RLS is the
/// layer under test.
/// </summary>
public sealed class SessionHygieneTests : PgSecurityTestBase
{
    private StoreDbContext CreateContext(RlsContext rls, NpgsqlConnection connection)
    {
        var options = new DbContextOptionsBuilder<StoreDbContext>()
            .UseNpgsql(connection)
            .AddInterceptors(
                new RlsConnectionInterceptor(rls),
                new RlsCommandInterceptor(rls),
                new RlsTransactionInterceptor(rls))
            .Options;
        return new StoreDbContext(options);
    }

    private static async Task<List<Guid>> VisibleStoreTenantsAsync(StoreDbContext db)
        => await db.Stores.IgnoreQueryFilters().AsNoTracking().Select(s => s.TenantId).ToListAsync();

    [Fact]
    public async Task Commit_KeepsTheContextBoundToItsScope()
    {
        if (!Available) return;

        var rls = new RlsContext();
        await using var connection = new NpgsqlConnection(Db!.AppConnectionString);
        await connection.OpenAsync();
        await using var db = CreateContext(rls, connection);

        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        {
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                Assert.Equal(new[] { SeedData.TenantA }, await VisibleStoreTenantsAsync(db));
                await tx.CommitAsync();
            }

            // A second transaction on the same connection still resolves tenant A:
            // the transaction interceptor re-syncs the context on transaction start.
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                Assert.Equal(new[] { SeedData.TenantA }, await VisibleStoreTenantsAsync(db));
                await tx.CommitAsync();
            }
        }

        // Scenario 13's exact shape: after a commit under A, the next scope entered on
        // the SAME connection is B — B must see only B, with no residue of A's context.
        using (rls.Enter(null, SeedData.TenantB, isPlatformAdmin: false))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(new[] { SeedData.TenantB }, await VisibleStoreTenantsAsync(db));
            await tx.CommitAsync();
        }
    }

    [Fact]
    public async Task ReturnedPooledConnection_WithNoContext_SeesNothing()
    {
        if (!Available) return;

        // Scenario 14: serve tenant A on a pooled connection, return it to the pool,
        // check a connection out again with NO scope — the previous tenant's context
        // must not come back with it. (AppConnectionString keeps Npgsql pooling on.)
        var rls = new RlsContext();

        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        {
            await using var first = new NpgsqlConnection(Db!.AppConnectionString);
            await first.OpenAsync();
            await using var db = CreateContext(rls, first);
            Assert.Equal(new[] { SeedData.TenantA }, await VisibleStoreTenantsAsync(db));
        } // disposing returns the physical connection to the pool

        await using var second = new NpgsqlConnection(Db!.AppConnectionString);
        await second.OpenAsync();
        await using var db2 = CreateContext(rls, second);
        Assert.Empty(await VisibleStoreTenantsAsync(db2));
    }

    [Fact]
    public async Task Rollback_LeavesNoStaleContextBehind()
    {
        if (!Available) return;

        var rls = new RlsContext();
        await using var connection = new NpgsqlConnection(Db!.AppConnectionString);
        await connection.OpenAsync();
        await using var db = CreateContext(rls, connection);

        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(new[] { SeedData.TenantA }, await VisibleStoreTenantsAsync(db));
            await tx.RollbackAsync();
        }

        // No scope at all now: the rolled-back tenant context must not leak into the
        // next operation on this connection — fail closed means zero rows.
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.Empty(await VisibleStoreTenantsAsync(db));
            await tx.RollbackAsync();
        }
    }

    [Fact]
    public async Task ReusedConnection_DoesNotLeakOneTenantsContextIntoAnother()
    {
        if (!Available) return;

        var rls = new RlsContext();
        await using var connection = new NpgsqlConnection(Db!.AppConnectionString);
        await connection.OpenAsync();

        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        {
            await using var db = CreateContext(rls, connection);
            Assert.Equal(new[] { SeedData.TenantA }, await VisibleStoreTenantsAsync(db));
        }

        using (rls.Enter(null, SeedData.TenantB, isPlatformAdmin: false))
        {
            await using var db = CreateContext(rls, connection);
            Assert.Equal(new[] { SeedData.TenantB }, await VisibleStoreTenantsAsync(db));
        }

        await using (var db = CreateContext(rls, connection))
        {
            Assert.Empty(await VisibleStoreTenantsAsync(db));
        }
    }

    [Fact]
    public async Task SavepointRollback_ReSyncsTheContextBeforeTheNextCommand()
    {
        if (!Available) return;

        // The F-09 scenario: inside one transaction the ambient scope changes from A to
        // B, B's context is applied, then a savepoint rollback undoes B's transaction-local
        // set_config — the database is back to A's GUCs while the applied-state tracker
        // (without the fix) still believes B is applied. The next command must re-sync B.
        var rls = new RlsContext();
        await using var connection = new NpgsqlConnection(Db!.AppConnectionString);
        await connection.OpenAsync();
        await using var db = CreateContext(rls, connection);

        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.Equal(new[] { SeedData.TenantA }, await VisibleStoreTenantsAsync(db));

            // Savepoint taken while A's context is the applied one.
            await tx.CreateSavepointAsync("pgsec_s1");

            using (rls.Enter(null, SeedData.TenantB, isPlatformAdmin: false))
            {
                // This query applies B's context (transaction-local set_config) AFTER the
                // savepoint; rolling back to the savepoint therefore undoes it in the
                // database. Only the interceptor's savepoint invalidation makes the next
                // query re-apply B — without it the session would silently run as A.
                Assert.Equal(new[] { SeedData.TenantB }, await VisibleStoreTenantsAsync(db));

                await tx.RollbackToSavepointAsync("pgsec_s1");

                Assert.Equal(new[] { SeedData.TenantB }, await VisibleStoreTenantsAsync(db));
            }

            await tx.RollbackAsync();
        }
    }
}
