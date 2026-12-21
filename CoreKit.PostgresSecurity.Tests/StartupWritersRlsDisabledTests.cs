using CoreKit.Access.Contracts;
using CoreKit.Access.Extensions;
using CoreKit.Access.Persistence;
using CoreKit.Access.Rls;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.FeatureFlags.Services;
using CoreKit.PostgresSecurity.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Systemic startup-writer failure (owner live, 2026-12-21): with
/// Access:Rls:Enabled=false — the shipped base default — startup died first
/// in FeatureFlagRegistrySynchronizer (42501 on FLG_AuditLogs) and then in
/// AccessBootstrap.EnsurePlatformRoleAsync (42501 on ACCESS_Roles). Root:
/// the FORCE RLS policies bind the restricted runtime role as soon as their
/// migrations are applied, but AddAccessRls registered the RlsContext, the
/// IRlsSystemScope seam and the session-sync interceptors only when the
/// flag was true, so every designed EnterSystem() at startup/background
/// call sites was a no-op and no app.* GUC ever reached the database.
///
/// Fix pinned here: registration and interceptors are unconditional; the
/// flag gates only RlsMiddleware (the request leg) and the startup
/// activation probe. This composes the production startup writers exactly
/// as the host does — platform-role sync, flag synchronization, tenant
/// role reconciliation's provisioning leg — over the runtime role with the
/// flag OFF, and proves each write lands while an unscoped session still
/// fails closed (system scope is declared by server code, never ambient).
/// </summary>
public sealed class StartupWritersRlsDisabledTests : PgSecurityTestBase
{
    [Fact]
    public async Task StartupWriters_WithRlsFlagOff_AsAppRole_WriteUnderDeclaredSystemScope()
    {
        if (!Available) return;

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Access:Rls:Enabled"] = "false",
                ["ConnectionStrings:Default"] = Db!.AppConnectionString,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccess(configuration);
        // One platform grant + one tenant template so the bootstrap and
        // provisioning legs write role-permission rows, not just roles.
        services.AddAccessPermissions(p =>
        {
            p.Add("platform.startup_probe", "Startup writer probe",
                AccessPermissionScope.PlatformOnly, platformAdministratorGrant: true);
            p.Add("startup_probe.view", "Startup writer probe (tenant)",
                AccessPermissionScope.TenantOnly);
            p.AddRoleTemplate("Startup Probe", "Provisioned by reconciliation",
                "startup_probe.view");
        });
        services.AddDbContext<FeatureFlagsDbContext>(o => o.UseNpgsql(Db.AppConnectionString,
            npgsql => npgsql.MigrationsHistoryTable(
                FeatureFlagsDbContext.MigrationsHistoryTable, FeatureFlagsDbContext.Schema)));
        services.AddAccessRls(configuration, rls => rls
            .On<AccessDbContext>()
            .On<FeatureFlagsDbContext>());

        await using var provider = services.BuildServiceProvider();

        // The seam exists despite the flag being off — this is the root fix.
        var systemScope = provider.GetService<IRlsSystemScope>();
        Assert.NotNull(systemScope);
        Assert.NotNull(provider.GetService<RlsContext>());

        await using (var scope = provider.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;

            // PlatformAdministratorRoleSyncService's exact shape: enter
            // system scope, sync the platform Administrator role. This is
            // EnsurePlatformRoleAsync inserting into ACCESS_Roles +
            // ACCESS_RolePermissions + CacheInvalidations — the owner's
            // 42501. Run twice: insert leg, then update/re-sync leg.
            using (systemScope.EnterSystem())
            {
                var bootstrap = sp.GetRequiredService<IAccessBootstrap>();
                await bootstrap.SyncPlatformAdministratorRoleAsync();
                await bootstrap.SyncPlatformAdministratorRoleAsync();
            }

            // TenantRoleReconciliation's provisioning leg for a tenant with
            // no roles yet (fresh scope id): template role + permission +
            // audit rows under the same declared system scope.
            using (systemScope.EnterSystem())
            {
                var maintenance = sp.GetRequiredService<IAccessMaintenance>();
                await maintenance.ProvisionScopeAsync(
                    AccessScope.ForTenant(Guid.NewGuid()));
            }

            // FeatureFlagRegistrySynchronizer: enters system scope itself
            // through the seam (non-null now), inserts definitions + audit.
            var synchronizer = new FeatureFlagRegistrySynchronizer(
                sp.GetRequiredService<FeatureFlagsDbContext>(),
                TimeProvider.System,
                new ApplicationFeatureFlagRegistry(),
                systemScope);
            await synchronizer.SynchronizeAsync();
            await synchronizer.SynchronizeAsync();
        }

        // Writes landed (owner-side count; the runtime role cannot see
        // these rows without a declared scope — asserted below).
        await using (var owner = await Db.OpenOwnerAsync())
        {
            Assert.Equal(1L, await ScalarAsync(owner,
                "SELECT count(*) FROM access.\"ACCESS_Roles\" " +
                "WHERE \"ScopeType\" = 'platform' AND \"NormalizedName\" = 'ADMINISTRATOR'"));
            Assert.Equal(1L, await ScalarAsync(owner,
                "SELECT count(*) FROM access.\"ACCESS_Roles\" " +
                "WHERE \"ScopeType\" = 'tenant' AND \"NormalizedName\" = 'STARTUP PROBE'"));
            Assert.Equal((long)KnownFeatureFlags.All.Count, await ScalarAsync(owner,
                "SELECT count(*) FROM flags.\"FLG_Features\""));
        }

        // Fail-closed leg: no declared scope = no visibility and no write,
        // exactly as before the fix. System scope did not become ambient
        // or request-reachable; it is entered only by the server call
        // sites above.
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            Assert.Equal(0, await db.Roles.AsNoTracking().CountAsync());

            db.Roles.Add(new CoreKit.Access.Entities.AccessRole
            {
                Id = Guid.NewGuid(),
                ScopeType = "platform",
                ScopeId = SeedData.PlatformScopeId,
                Name = "Unscoped Probe",
                NormalizedName = "UNSCOPED PROBE",
                CreatedAt = DateTime.UtcNow,
                ConcurrencyStamp = Guid.NewGuid(),
            });
            var failure = await Assert.ThrowsAsync<DbUpdateException>(
                () => db.SaveChangesAsync());
            var postgres = Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal("42501", postgres.SqlState);
        }
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
