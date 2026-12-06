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
