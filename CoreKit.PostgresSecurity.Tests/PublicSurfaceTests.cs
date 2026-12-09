using CoreKit.PostgresSecurity.Tests.Support;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Audit §K scenario 15: the public menu surface serves only published snapshots. The
/// anonymous path runs without a tenant context in production (the resolver enters the
/// system branch to chase the snapshot pointer), so: with no context the snapshot table
/// fails closed like every other policy table; under the system branch exactly the
/// published snapshot is visible — and a tenant with no published snapshot contributes
/// nothing to it.
/// </summary>
public sealed class PublicSurfaceTests : PgSecurityTestBase
{
    [Fact]
    public async Task PublishedMenus_FailClosedWithoutContext()
    {
        if (!Available) return;

        var count = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM catalog."CAT_PublishedMenus" """));
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task PublishedMenus_UnderSystemScope_ContainOnlyPublishedSnapshots()
    {
        if (!Available) return;

        var rows = await AsAppAsync(async (c, t) =>
        {
            await using var command = new NpgsqlCommand(
                """SELECT "Id", "MenuId" FROM catalog."CAT_PublishedMenus" """, c, t);
            await using var reader = await command.ExecuteReaderAsync();
            var result = new List<(Guid Id, Guid MenuId)>();
            while (await reader.ReadAsync())
                result.Add((reader.GetGuid(0), reader.GetGuid(1)));
            return result;
        }, system: true);

        // Tenant A published once; tenant B never published, so B's draft menu appears
        // in no snapshot row even to a cross-tenant (system) reader.
        Assert.Equal(new[] { (SeedData.PublishedMenuA, SeedData.MenuA) }, rows);
    }

    [Fact]
    public async Task BranchTableQrs_FailClosedWithoutContext()
    {
        if (!Available) return;

        // N-11: STO_BranchTableQrs had no PostgresSecurity coverage. The QR
        // row binds through its parent branch (EXISTS-over-parent policy):
        // with no context set the anonymous surface would see nothing at the
        // database layer either — the resolver's explicit system scope is
        // what makes validation possible at all once RLS is on.
        var count = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM store."STO_BranchTableQrs" """));
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task BranchTableQrs_UnderSystemScope_ResolveByTokenHash()
    {
        if (!Available) return;

        // The anonymous QR-validation read shape (StoreResolver enters the
        // system scope, then probes by token hash): under the system branch
        // exactly the seeded live code resolves.
        var rows = await AsAppAsync(async (c, t) =>
        {
            await using var command = new NpgsqlCommand(
                """SELECT "Id", "TableId", "BranchId" FROM store."STO_BranchTableQrs" WHERE "TokenHash" = @hash""", c, t);
            command.Parameters.AddWithValue("hash", SeedData.BranchTableQrTokenHashA);
            await using var reader = await command.ExecuteReaderAsync();
            var result = new List<(Guid Id, Guid TableId, Guid BranchId)>();
            while (await reader.ReadAsync())
                result.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)));
            return result;
        }, system: true);

        Assert.Equal(new[] { (SeedData.BranchTableQrA, SeedData.BranchTableA, SeedData.BranchA) }, rows);
    }

    [Fact]
    public async Task BranchTableQrs_AreBoundToTheOwningTenantOutsideTheSystemScope()
    {
        if (!Available) return;

        var forA = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM store."STO_BranchTableQrs" """), tenant: SeedData.TenantA);
        var forB = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM store."STO_BranchTableQrs" """), tenant: SeedData.TenantB);
        Assert.Equal(1, forA);
        Assert.Equal(0, forB);
    }

    [Fact]
    public async Task DraftMenus_AreTenantBoundEvenThoughSnapshotsArePublic()
    {
        if (!Available) return;

        var draftsForA = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM catalog."CAT_Menus" """), tenant: SeedData.TenantA);
        var snapshotsForB = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM catalog."CAT_PublishedMenus" """), tenant: SeedData.TenantB);

        Assert.Equal(1, draftsForA);
        Assert.Equal(0, snapshotsForB);
    }
}
