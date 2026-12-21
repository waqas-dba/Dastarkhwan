using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.FeatureFlags.Services;
using CoreKit.PostgresSecurity.Tests.Support;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Owner live failure 2026-12-21: startup died in
/// FeatureFlagRegistrySynchronizer with 42501 on FLG_AuditLogs.
/// The flags tables carry FORCE RLS (system/platform-only policy),
/// but the synchronizer's system scope only reached the database
/// when Access:Rls:Enabled had registered the RLS interceptors.
/// With the flag off (shipped base default; Development without a
/// local override) IRlsSystemScope is unregistered, no GUC was set,
/// existing rows were invisible and the audit insert was rejected.
/// The synchronizer now sets the system GUC explicitly on its own
/// connection. This pins that exact condition: runtime role, no
/// interceptors, no ambient scope.
/// </summary>
public sealed class FeatureFlagSynchronizerRlsTests : PgSecurityTestBase
{
    [Fact]
    public async Task Synchronize_WithoutRlsRegistration_InsertsFlagsAndAudit_AndIsIdempotent()
    {
        if (!Available) return;

        await using (var context = Db!.CreateContext<FeatureFlagsDbContext>(
            Db.AppConnectionString, o => new FeatureFlagsDbContext(o)))
        {
            var synchronizer = new FeatureFlagRegistrySynchronizer(
                context, TimeProvider.System, new ApplicationFeatureFlagRegistry(), rls: null);
            await synchronizer.SynchronizeAsync();
        }

        var (features, audits) = await CountFlagsAsync();
        Assert.Equal(KnownFeatureFlags.All.Count, features);
        Assert.Equal(KnownFeatureFlags.All.Count, audits);

        // Second startup: rows are visible under the explicit system
        // GUC, metadata already matches, nothing is rewritten.
        await using (var context = Db.CreateContext<FeatureFlagsDbContext>(
            Db.AppConnectionString, o => new FeatureFlagsDbContext(o)))
        {
            var synchronizer = new FeatureFlagRegistrySynchronizer(
                context, TimeProvider.System, new ApplicationFeatureFlagRegistry(), rls: null);
            await synchronizer.SynchronizeAsync();
        }

        var (featuresAfter, auditsAfter) = await CountFlagsAsync();
        Assert.Equal(features, featuresAfter);
        Assert.Equal(audits, auditsAfter);

        // No system scope leaks: a plain runtime-role session with no
        // GUCs still sees nothing (fail-closed policy unchanged).
        await using var app = await Db.OpenAppAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM flags.\"FLG_Features\"", app);
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    private async Task<(long Features, long Audits)> CountFlagsAsync()
    {
        await using var owner = await Db!.OpenOwnerAsync();
        await using var command = new NpgsqlCommand(
            "SELECT (SELECT count(*) FROM flags.\"FLG_Features\"), "
            + "(SELECT count(*) FROM flags.\"FLG_AuditLogs\")", owner);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetInt64(1));
    }
}
