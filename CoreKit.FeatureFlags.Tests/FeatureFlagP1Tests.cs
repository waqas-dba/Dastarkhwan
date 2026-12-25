using System.Text.Json;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Services;
using CoreKit.Subscription.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.FeatureFlags.Tests;

/// <summary>Pre-first-flag P1 regressions (owner 2026-12-20):
/// entitlement keys refused as flag keys and numeric entitlement
/// dependencies refused (P1-2), empty-tenant evaluation fail-closed
/// (P1-3), emergency stop without round-tripping environments —
/// including a registry shrink to an empty effective list (P1-4) —
/// and the first registered flag, printing.enabled, born dark with
/// its Nobody → Preview pilot → Everyone → kill → release journey
/// (P1-1).</summary>
public sealed class FeatureFlagP1Tests
{
    private sealed class FixedRegistry(params RegisteredFeatureFlag[] all) : IFeatureFlagRegistry
    {
        public IReadOnlyList<RegisteredFeatureFlag> All { get; } = all;
        public bool TryGet(string? key, out RegisteredFeatureFlag definition)
        {
            definition = All.FirstOrDefault(x =>
                string.Equals(x.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase))!;
            return definition is not null;
        }
    }

    private static RegisteredFeatureFlag Entry(string key, string? dependency = null,
        string[]? environments = null)
        => new(key, "Sample feature", null, "Orders", dependency,
            environments ?? new[] { "Production", "Staging" }, "2026.12.20.1", "2027.06.01.1");

    // ---- P1-2: entitlement keys are never flag keys ----

    public static IEnumerable<object[]> EntitlementKeys()
        => KnownEntitlementKeys.All.Select(x => new object[] { x.Key });

    [Theory]
    [MemberData(nameof(EntitlementKeys))]
    public async Task Registry_sync_refuses_every_entitlement_key_as_a_flag_key(string key)
    {
        using var h = new FeatureFlagHarness();
        var registry = new FixedRegistry(Entry(key));
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FeatureFlagRegistrySynchronizer(h.Db(), h.Time, registry).SynchronizeAsync());
        Assert.Contains("entitlement", thrown.Message);
        Assert.Empty(await h.Db().Features.ToListAsync());
    }

    public static IEnumerable<object[]> NumericEntitlementKeys()
        => KnownEntitlementKeys.All
            .Where(x => x.Type == EntitlementType.Numeric)
            .Select(x => new object[] { x.Key });

    [Theory]
    [MemberData(nameof(NumericEntitlementKeys))]
    public async Task Registry_sync_refuses_a_numeric_entitlement_dependency(string dependency)
    {
        using var h = new FeatureFlagHarness();
        var registry = new FixedRegistry(Entry("test.numeric_dependency", dependency));
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FeatureFlagRegistrySynchronizer(h.Db(), h.Time, registry).SynchronizeAsync());
        Assert.Contains("numeric", thrown.Message);
        Assert.Empty(await h.Db().Features.ToListAsync());
    }

    [Fact]
    public async Task Registry_sync_accepts_a_boolean_entitlement_dependency()
    {
        using var h = new FeatureFlagHarness();
        var registry = new FixedRegistry(
            Entry("test.boolean_dependency", KnownEntitlementKeys.StoreDigitalMenu));
        await new FeatureFlagRegistrySynchronizer(h.Db(), h.Time, registry).SynchronizeAsync();
        var row = await h.Db().Features.SingleAsync();
        Assert.Equal(KnownEntitlementKeys.StoreDigitalMenu, row.EntitlementKeyDependency);
        Assert.Equal(FeatureFlagLifecycle.Proposed, row.Lifecycle);
        Assert.False(row.DefaultEnabled);
    }

    [Fact]
    public async Task Create_refuses_entitlement_keys_and_numeric_dependencies()
    {
        using var h = new FeatureFlagHarness();
        foreach (var key in new[]
                 {
                     KnownEntitlementKeys.ReportsAdvanced,
                     KnownEntitlementKeys.CatalogDeals,
                 })
        {
            var refused = await h.Service().CreateAsync(FeatureFlagHarness.Create(key: key));
            Assert.False(refused.IsSuccess, key);
            Assert.Equal(400, refused.Failure!.HttpStatus);
            Assert.Equal("feature_flags.entitlement_key_reserved", refused.Failure.Code);
        }

        // Even a registry that (wrongly) declares a numeric
        // dependency cannot be configured through the write path.
        var registry = new FixedRegistry(
            Entry("test.numeric_dependency", KnownEntitlementKeys.StoreMaxBranches));
        var numeric = await h.Service(registry: registry).CreateAsync(
            new CreateFeatureFlagRequest("test.numeric_dependency", "Sample feature",
                null, "Orders", FeatureFlagLifecycle.Released, true,
                new[] { "Production" },
                EntitlementKeyDependency: KnownEntitlementKeys.StoreMaxBranches,
                IntroducedInRelease: "2026.12.20.1", RetiredInRelease: "2027.06.01.1"));
        Assert.False(numeric.IsSuccess);
        Assert.Equal("feature_flags.entitlement_dependency_invalid", numeric.Failure!.Code);
        Assert.Empty(await h.Db().Features.ToListAsync());
    }

    // ---- P1-3: empty tenant fails closed everywhere ----

    [Fact]
    public async Task Empty_tenant_evaluates_off_for_preview_internal_and_released_default_on()
    {
        using var h = new FeatureFlagHarness();
        // Even a misconfigured internal-tenant list naming the empty
        // id must not turn Preview on for it.
        h.Options.InternalTenantIds = new[] { Guid.Empty, h.InternalTenantId };
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(),
            FeatureFlagHarness.Create(lifecycle: FeatureFlagLifecycle.Preview,
                defaultEnabled: false));
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.InternalTenantId));
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", Guid.Empty));

        var released = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(reason: "general release",
                concurrencyStamp: await h.StampAsync()));
        Assert.True(released.IsSuccess, released.Failure?.Message);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", Guid.Empty));

        var all = await h.Service().EvaluateAllAsync(Guid.Empty);
        Assert.Equal(Guid.Empty, all.TenantId);
        Assert.Empty(all.Flags);

        h.Tenant.Id = Guid.Empty;
        var evaluated = await h.Service().GetEvaluatedForCurrentTenantAsync();
        Assert.False(evaluated.IsSuccess);
        Assert.Equal("tenant.required", evaluated.Failure!.Code);
    }

    // ---- P1-4: emergency stop without environments ----

    [Fact]
    public void Update_request_binds_omitted_and_null_environments_as_null()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var omitted = JsonSerializer.Deserialize<UpdateFeatureFlagRequest>(
            """{"lifecycle":3,"defaultEnabled":true,"killSwitch":true,"reason":"stop","concurrencyStamp":"11111111-1111-1111-1111-111111111111"}""",
            options)!;
        Assert.Null(omitted.Environments);
        var explicitNull = JsonSerializer.Deserialize<UpdateFeatureFlagRequest>(
            """{"lifecycle":3,"defaultEnabled":true,"environments":null,"killSwitch":true,"reason":"stop","concurrencyStamp":"11111111-1111-1111-1111-111111111111"}""",
            options)!;
        Assert.Null(explicitNull.Environments);
    }

    [Fact]
    public async Task Kill_engage_and_release_preserve_environments_when_registry_shrank_to_empty_effective()
    {
        using var h = new FeatureFlagHarness();
        var configured = await FeatureFlagHarness.CreateConfiguredAsync(h.Service(),
            FeatureFlagHarness.Create(environments: new[] { "Production", "Staging" }));
        Assert.True(configured.IsSuccess, configured.Failure?.Message);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        // Registry change: neither stored environment is supported
        // any more, so the effective list is empty. The emergency
        // stop must still engage and release, and must not rewrite
        // the stored allowlist to the effective subset.
        var shrunk = new FixedRegistry(Entry("test.sample_feature",
            environments: new[] { "Development" }));
        var service = h.Service(registry: shrunk);
        // A registry change ships with a restart: drop the snapshot
        // the old registry loaded.
        h.Cache.BumpGeneration();
        Assert.False(await service.IsEnabledAsync("test.sample_feature", h.TenantId));

        var killed = await service.UpdateAsync("test.sample_feature",
            new UpdateFeatureFlagRequest(FeatureFlagLifecycle.Released, true,
                Environments: null, KillSwitch: true, Reason: "emergency stop",
                ConcurrencyStamp: await h.StampAsync()));
        Assert.True(killed.IsSuccess, killed.Failure?.Message);
        Assert.True(killed.Value!.KillSwitch);
        Assert.Equal(FeatureFlagLifecycle.Released, killed.Value.Lifecycle);
        Assert.True(killed.Value.DefaultEnabled);
        Assert.Equal(new[] { "Production", "Staging" }, killed.Value.Environments);
        Assert.Empty(killed.Value.EffectiveEnvironments!);

        var engageAudit = await h.Db().AuditLogs
            .OrderByDescending(x => x.OccurredAtUtc).FirstAsync();
        Assert.Equal("feature_flag.kill_switch_engaged", engageAudit.Operation);
        Assert.Equal("emergency stop", engageAudit.Reason);
        Assert.Equal(h.ActorId, engageAudit.ActorId);
        Assert.Contains("\"environments\":[\"Production\",\"Staging\"]", engageAudit.BeforeJson);
        Assert.Contains("\"environments\":[\"Production\",\"Staging\"]", engageAudit.AfterJson);
        Assert.Contains("\"killSwitch\":false", engageAudit.BeforeJson);
        Assert.Contains("\"killSwitch\":true", engageAudit.AfterJson);

        var released = await service.UpdateAsync("test.sample_feature",
            new UpdateFeatureFlagRequest(FeatureFlagLifecycle.Released, true,
                Environments: null, KillSwitch: false, Reason: "stop released",
                ConcurrencyStamp: killed.Value.ConcurrencyStamp));
        Assert.True(released.IsSuccess, released.Failure?.Message);
        Assert.False(released.Value!.KillSwitch);
        Assert.Equal(new[] { "Production", "Staging" }, released.Value.Environments);
        var row = await h.Db().Features.SingleAsync();
        Assert.Equal("Production,Staging", row.Environments);

        var releaseAudit = await h.Db().AuditLogs
            .OrderByDescending(x => x.OccurredAtUtc).FirstAsync();
        Assert.Equal("feature_flag.updated", releaseAudit.Operation);
        Assert.Equal("stop released", releaseAudit.Reason);
        Assert.Equal(h.ActorId, releaseAudit.ActorId);
        Assert.Contains("\"killSwitch\":true", releaseAudit.BeforeJson);
        Assert.Contains("\"killSwitch\":false", releaseAudit.AfterJson);
    }

    [Fact]
    public async Task Omitted_environments_preserve_the_stored_string_exactly_including_legacy_entries()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create());
        await using (var db = h.Db())
        {
            var row = await db.Features.SingleAsync();
            row.Environments = "Production,LegacyEnv";
            await db.SaveChangesAsync();
        }
        h.Cache.BumpGeneration();

        var killed = await h.Service().UpdateAsync("test.sample_feature",
            new UpdateFeatureFlagRequest(FeatureFlagLifecycle.Released, true,
                Environments: null, KillSwitch: true, Reason: "emergency stop",
                ConcurrencyStamp: await h.StampAsync()));
        Assert.True(killed.IsSuccess, killed.Failure?.Message);
        Assert.Equal(new[] { "Production", "LegacyEnv" }, killed.Value!.Environments);
        Assert.Equal(new[] { "Production" }, killed.Value.EffectiveEnvironments);
        Assert.Equal("Production,LegacyEnv",
            (await h.Db().Features.SingleAsync()).Environments);
    }

    [Fact]
    public async Task Provided_environments_are_still_validated_as_before()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create());

        var empty = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(environments: Array.Empty<string>(),
                concurrencyStamp: await h.StampAsync()));
        Assert.False(empty.IsSuccess);
        Assert.Equal("feature_flags.validation", empty.Failure!.Code);

        var unsupported = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(environments: new[] { "Development" },
                concurrencyStamp: await h.StampAsync()));
        Assert.False(unsupported.IsSuccess);
        Assert.Equal("feature_flags.environment_not_supported", unsupported.Failure!.Code);

        var valid = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(environments: new[] { "Staging" },
                concurrencyStamp: await h.StampAsync()));
        Assert.True(valid.IsSuccess, valid.Failure?.Message);
        Assert.Equal(new[] { "Staging" }, valid.Value!.Environments);
    }

    [Fact]
    public async Task Unauthorized_update_and_override_are_refused_and_write_nothing()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create());
        var auditCount = await h.Db().AuditLogs.CountAsync();
        h.Permissions.Allow = false;

        var update = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(killSwitch: true, reason: "incident",
                concurrencyStamp: await h.StampAsync()));
        Assert.Equal(403, update.Failure!.HttpStatus);
        var over = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.Equal(403, over.Failure!.HttpStatus);

        var row = await h.Db().Features.SingleAsync();
        Assert.False(row.KillSwitch);
        Assert.Empty(await h.Db().TenantOverrides.ToListAsync());
        Assert.Equal(auditCount, await h.Db().AuditLogs.CountAsync());
    }

    // ---- P1-1: printing.enabled, born dark, full journey ----

    [Fact]
    public async Task Printing_flag_is_registered_born_dark_and_walks_nobody_preview_everyone_kill_release()
    {
        // Two registered flags since notifications.push_delivery
        // joined as second consumer (owner 2026-12-21), both born
        // dark; this journey walks the printing entry.
        Assert.Equal(4, KnownFeatureFlags.All.Count); // + subscription.commission (BILL-04, 2026-12-25)
        var entry = KnownFeatureFlags.All.Single(
            x => x.Key == KnownFeatureFlags.PrintingEnabled);
        Assert.Equal("printing.enabled", entry.Key);
        Assert.Equal("Receipt and kitchen printing", entry.Name);
        Assert.Equal("Printing", entry.OwningModule);
        Assert.Null(entry.EntitlementKeyDependency);
        Assert.Contains("Production", entry.SupportedEnvironments);
        Assert.False(KnownEntitlementKeys.IsKnown(entry.Key));

        using var h = new FeatureFlagHarness();
        var registry = new ApplicationFeatureFlagRegistry();
        var synchronizer = new FeatureFlagRegistrySynchronizer(h.Db(), h.Time, registry);
        await synchronizer.SynchronizeAsync();
        await synchronizer.SynchronizeAsync();

        // Born dark: Nobody, one row per registered flag, one
        // registration audit per flag.
        var row = await h.Db().Features.SingleAsync(
            x => x.Key == KnownFeatureFlags.PrintingEnabled);
        Assert.Equal(FeatureFlagLifecycle.Proposed, row.Lifecycle);
        Assert.False(row.DefaultEnabled);
        Assert.False(row.KillSwitch);
        Assert.Equal(4, await h.Db().Features.CountAsync()); // + subscription.commission (BILL-04)
        Assert.Equal(4, await h.Db().AuditLogs.CountAsync(
            x => x.Operation == "feature_flag.registered"));

        var service = h.Service(registry: registry);
        Assert.False(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.TenantId));
        Assert.False(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.InternalTenantId));

        // Preview: internal on, ordinary off until assigned (Allow).
        var preview = await service.UpdateAsync(KnownFeatureFlags.PrintingEnabled,
            new UpdateFeatureFlagRequest(FeatureFlagLifecycle.Preview, false,
                Environments: null, KillSwitch: false, Reason: "printing pilot",
                ConcurrencyStamp: await h.StampAsync(KnownFeatureFlags.PrintingEnabled)));
        Assert.True(preview.IsSuccess, preview.Failure?.Message);
        Assert.True(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.InternalTenantId));
        Assert.False(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.TenantId));
        Assert.True((await service.SetTenantOverrideAsync(KnownFeatureFlags.PrintingEnabled,
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot business")))
            .IsSuccess);
        Assert.True(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.TenantId));
        Assert.False(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.OtherTenantId));

        // Everyone: Released + default on; Block still excludes one.
        var everyone = await service.UpdateAsync(KnownFeatureFlags.PrintingEnabled,
            new UpdateFeatureFlagRequest(FeatureFlagLifecycle.Released, true,
                Environments: null, KillSwitch: false, Reason: "printing for everyone",
                ConcurrencyStamp: await h.StampAsync(KnownFeatureFlags.PrintingEnabled)));
        Assert.True(everyone.IsSuccess, everyone.Failure?.Message);
        Assert.True(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.OtherTenantId));
        Assert.True((await service.SetTenantOverrideAsync(KnownFeatureFlags.PrintingEnabled,
            h.OtherTenantId, new SetTenantOverrideRequest(TenantOverrideState.Block, "printer fault")))
            .IsSuccess);
        Assert.False(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.OtherTenantId));
        Assert.True(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.TenantId));

        // Emergency stop overrides everyone, effective in this
        // process without restart; release restores the prior
        // audience exactly (Allow tenant on, Block tenant off).
        var killed = await service.UpdateAsync(KnownFeatureFlags.PrintingEnabled,
            new UpdateFeatureFlagRequest(FeatureFlagLifecycle.Released, true,
                Environments: null, KillSwitch: true, Reason: "receipts garbled",
                ConcurrencyStamp: await h.StampAsync(KnownFeatureFlags.PrintingEnabled)));
        Assert.True(killed.IsSuccess, killed.Failure?.Message);
        Assert.False(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.TenantId));
        Assert.False(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.InternalTenantId));

        var released = await service.UpdateAsync(KnownFeatureFlags.PrintingEnabled,
            new UpdateFeatureFlagRequest(FeatureFlagLifecycle.Released, true,
                Environments: null, KillSwitch: false, Reason: "printer fixed",
                ConcurrencyStamp: killed.Value!.ConcurrencyStamp));
        Assert.True(released.IsSuccess, released.Failure?.Message);
        Assert.True(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.TenantId));
        Assert.False(await service.IsEnabledAsync(KnownFeatureFlags.PrintingEnabled, h.OtherTenantId));

        // Re-sync (a later deploy) preserves admin settings and
        // overrides, and adds no duplicate row or audit.
        await synchronizer.SynchronizeAsync();
        row = await h.Db().Features.SingleAsync(
            x => x.Key == KnownFeatureFlags.PrintingEnabled);
        Assert.Equal(FeatureFlagLifecycle.Released, row.Lifecycle);
        Assert.True(row.DefaultEnabled);
        Assert.False(row.KillSwitch);
        Assert.Equal(2, await h.Db().TenantOverrides.CountAsync());
        Assert.Equal(4, await h.Db().AuditLogs.CountAsync(
            x => x.Operation == "feature_flag.registered"));
    }
}
