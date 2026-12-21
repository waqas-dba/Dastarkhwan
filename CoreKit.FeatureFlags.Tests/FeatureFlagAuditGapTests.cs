using System.Data.Common;
using System.Text.Json;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CoreKit.FeatureFlags.Tests;

/// <summary>Audit-gap regressions: RetiredInRelease metadata, retired
/// immutability, concurrency stamps, evaluation fail-closed, tenant
/// existence, wildcard environments, reason-on-turn-on, registry read.</summary>
public sealed class FeatureFlagAuditGapTests
{
    // (1) RetiredInRelease: validated, exposed, never auto-forcing.
    [Fact]
    public async Task Retired_in_release_is_exposed_and_never_auto_forces_lifecycle()
    {
        using var h = new FeatureFlagHarness();
        var before = await h.Service().ListRegistryAsync();
        Assert.All(before.Value!, x => Assert.False(x.IsConfigured));
        var configured = await FeatureFlagHarness.CreateConfiguredAsync(
            h.Service(), FeatureFlagHarness.Create());
        Assert.True(configured.IsSuccess, configured.Failure?.Message);
        Assert.Equal("2027.06.01.1", configured.Value!.RetiredInRelease);
        Assert.Equal(FeatureFlagLifecycle.Released, configured.Value.Lifecycle);

        // Re-synchronizing registry metadata (which carries a future
        // RetiredInRelease) must not retire or otherwise move the flag.
        await new FeatureFlagRegistrySynchronizer(h.Db(), h.Time, h.Registry)
            .SynchronizeAsync();
        var after = await h.Service().GetAsync("test.sample_feature");
        Assert.Equal(FeatureFlagLifecycle.Released, after.Value!.Lifecycle);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        var registry = await h.Service().ListRegistryAsync();
        Assert.True(registry.IsSuccess, registry.Failure?.Message);
        var entry = Assert.Single(registry.Value!, x => x.Key == "test.sample_feature");
        Assert.Equal("2027.06.01.1", entry.RetiredInRelease);
        Assert.True(entry.IsConfigured);
        // Synchronization above also landed the other registered row.
        Assert.True(Assert.Single(registry.Value!,
            x => x.Key == "catalog.deals_preview").IsConfigured);
    }

    [Fact]
    public async Task Retired_in_release_format_and_mismatch_are_refused()
    {
        using var h = new FeatureFlagHarness();
        // Free text is not a release id.
        var badFormat = await h.Service().CreateAsync(
            FeatureFlagHarness.Create(retiredInRelease: "next June"));
        Assert.False(badFormat.IsSuccess);
        Assert.Equal("feature_flags.validation", badFormat.Failure!.Code);
        // A well-formed but registry-mismatching value is refused too.
        var mismatch = await h.Service().CreateAsync(
            FeatureFlagHarness.Create(retiredInRelease: "2028.01.01.1"));
        Assert.Equal("feature_flags.definition_immutable", mismatch.Failure!.Code);

        // Synchronization refuses invalid registry metadata outright.
        var badRegistry = new FixedRegistry(new RegisteredFeatureFlag(
            "test.sample_feature", "Sample feature", null, "Orders", null,
            new[] { "Production" }, "2027.01.01.1", "2026.01.01.1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FeatureFlagRegistrySynchronizer(h.Db(), h.Time, badRegistry)
                .SynchronizeAsync());
    }

    [Fact]
    public async Task Create_refuses_any_registry_metadata_mismatch()
    {
        using var h = new FeatureFlagHarness();
        foreach (var request in new[]
                 {
                     FeatureFlagHarness.Create(name: "Renamed reports"),
                     FeatureFlagHarness.Create(owningModule: "Catalog"),
                     FeatureFlagHarness.Create(introducedInRelease: "2026.01.01.9"),
                     FeatureFlagHarness.Create(entitlementDependency: "store.digital_menu"),
                     FeatureFlagHarness.Create(environments: new[] { "Development" }),
                 })
        {
            var result = await h.Service().CreateAsync(request);
            Assert.False(result.IsSuccess);
            Assert.Equal("feature_flags.definition_immutable", result.Failure!.Code);
        }
        Assert.Empty(await h.Db().Features.ToListAsync());
        // Wildcard environments are supported (every supported env).
        var wildcard = await h.Service().CreateAsync(
            FeatureFlagHarness.Create(environments: new[] { "*" }));
        Assert.True(wildcard.IsSuccess, wildcard.Failure?.Message);
        Assert.Equal(new[] { "Production", "Staging" }, wildcard.Value!.Environments);
        Assert.Equal(new[] { "Production", "Staging" }, wildcard.Value.EffectiveEnvironments);
    }

    // Registry identity echoes are optional on update: the slim admin
    // dialog sends only operational fields, absent keeps registry
    // values, present-but-mismatching is still refused.
    [Fact]
    public async Task Update_with_absent_registry_fields_keeps_registry_values()
    {
        using var h = new FeatureFlagHarness();
        var configured = await FeatureFlagHarness.CreateConfiguredAsync(
            h.Service(), FeatureFlagHarness.Create());
        Assert.True(configured.IsSuccess, configured.Failure?.Message);

        // The exact slim-dialog wire body: no registry identity fields.
        var json = $$"""
            {"lifecycle":3,"defaultEnabled":false,
             "environments":["Production","Staging"],"killSwitch":false,
             "reason":"slim dialog",
             "concurrencyStamp":"{{configured.Value!.ConcurrencyStamp}}"}
            """;
        var request = JsonSerializer.Deserialize<UpdateFeatureFlagRequest>(
            json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(request.Name);
        Assert.Null(request.Description);
        Assert.Null(request.OwningModule);
        Assert.Null(request.EntitlementKeyDependency);
        Assert.Null(request.IntroducedInRelease);
        Assert.Null(request.RetiredInRelease);

        var updated = await h.Service().UpdateAsync("test.sample_feature", request);
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.False(updated.Value!.DefaultEnabled);
        Assert.Equal(new[] { "Production", "Staging" }, updated.Value.Environments);
        Assert.Equal("Sample feature", updated.Value.Name);
        Assert.Equal("Orders", updated.Value.OwningModule);
        Assert.Null(updated.Value.EntitlementKeyDependency);
        Assert.Equal("2026.12.20.1", updated.Value.IntroducedInRelease);
        Assert.Equal("2027.06.01.1", updated.Value.RetiredInRelease);

        // Absent also keeps a NON-null registry entitlement dependency.
        var deals = await FeatureFlagHarness.CreateConfiguredAsync(
            h.Service(), FeatureFlagHarness.Create(key: "catalog.deals_preview"));
        Assert.True(deals.IsSuccess, deals.Failure?.Message);
        var dealsUpdated = await h.Service().UpdateAsync("catalog.deals_preview",
            new UpdateFeatureFlagRequest(FeatureFlagLifecycle.Released, false,
                new[] { "Production" }, false, Reason: "slim dialog",
                ConcurrencyStamp: deals.Value!.ConcurrencyStamp));
        Assert.True(dealsUpdated.IsSuccess, dealsUpdated.Failure?.Message);
        Assert.Equal("Deals preview", dealsUpdated.Value!.Name);
        Assert.Equal("Catalog", dealsUpdated.Value.OwningModule);
        Assert.Equal("store.digital_menu", dealsUpdated.Value.EntitlementKeyDependency);
        Assert.Equal("test", dealsUpdated.Value.IntroducedInRelease);

        // Any present-but-mismatching echo is still refused.
        var stamp = updated.Value.ConcurrencyStamp;
        foreach (var mismatched in new[]
                 {
                     request with { Name = "Renamed reports", ConcurrencyStamp = stamp },
                     request with { Description = "Invented", ConcurrencyStamp = stamp },
                     request with { OwningModule = "Catalog", ConcurrencyStamp = stamp },
                     request with { EntitlementKeyDependency = "store.digital_menu", ConcurrencyStamp = stamp },
                     request with { IntroducedInRelease = "2026.01.01.9", ConcurrencyStamp = stamp },
                     request with { RetiredInRelease = "2028.01.01.1", ConcurrencyStamp = stamp },
                 })
        {
            var result = await h.Service().UpdateAsync("test.sample_feature", mismatched);
            Assert.False(result.IsSuccess);
            Assert.Equal("feature_flags.definition_immutable", result.Failure!.Code);
        }
        var after = await h.Service().GetAsync("test.sample_feature");
        Assert.Equal(updated.Value.ConfigRevision, after.Value!.ConfigRevision);
    }

    // (4) Retired immutability + Allow refusal on hard-off flags.
    [Fact]
    public async Task Retired_flag_is_immutable_except_exact_no_op()
    {
        using var h = new FeatureFlagHarness();
        var retired = await FeatureFlagHarness.CreateConfiguredAsync(h.Service(),
            FeatureFlagHarness.Create(lifecycle: FeatureFlagLifecycle.Retired,
                defaultEnabled: false));
        Assert.True(retired.IsSuccess, retired.Failure?.Message);
        var auditCount = await h.Db().AuditLogs.CountAsync();

        var noOp = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Retired,
                defaultEnabled: false, concurrencyStamp: retired.Value!.ConcurrencyStamp));
        Assert.True(noOp.IsSuccess, noOp.Failure?.Message);
        Assert.Equal(retired.Value.ConfigRevision, noOp.Value!.ConfigRevision);
        Assert.Equal(retired.Value.ConcurrencyStamp, noOp.Value.ConcurrencyStamp);
        Assert.Equal(auditCount, await h.Db().AuditLogs.CountAsync());

        foreach (var change in new[]
                 {
                     FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Retired,
                         defaultEnabled: true, concurrencyStamp: await h.StampAsync()),
                     FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Released,
                         concurrencyStamp: await h.StampAsync()),
                     FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Retired,
                         defaultEnabled: false, killSwitch: true,
                         concurrencyStamp: await h.StampAsync()),
                     FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Retired,
                         defaultEnabled: false, environments: new[] { "Staging" },
                         concurrencyStamp: await h.StampAsync()),
                 })
        {
            var result = await h.Service().UpdateAsync("test.sample_feature", change);
            Assert.False(result.IsSuccess);
            Assert.Equal(409, result.Failure!.HttpStatus);
            Assert.Equal("feature_flags.retired_immutable", result.Failure.Code);
        }

        var allow = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.False(allow.IsSuccess);
        Assert.Equal("feature_flags.lifecycle_not_ready_for_pilot", allow.Failure!.Code);
    }

    [Fact]
    public async Task Allow_override_is_refused_on_disabled_but_block_is_allowed()
    {
        using var h = new FeatureFlagHarness();
        var disabled = await FeatureFlagHarness.CreateConfiguredAsync(h.Service(),
            FeatureFlagHarness.Create(lifecycle: FeatureFlagLifecycle.Disabled,
                defaultEnabled: false));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);

        var allow = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.False(allow.IsSuccess);
        var block = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Block));
        Assert.True(block.IsSuccess, block.Failure?.Message);
    }

    // (5) Concurrency stamps.
    [Fact]
    public async Task Update_requires_current_stamp_and_override_stamp_is_optional_but_checked()
    {
        using var h = new FeatureFlagHarness();
        var configured = await FeatureFlagHarness.CreateConfiguredAsync(
            h.Service(), FeatureFlagHarness.Create());
        var stamp = configured.Value!.ConcurrencyStamp;
        Assert.NotEqual(Guid.Empty, stamp);

        var missing = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update());
        Assert.False(missing.IsSuccess);
        Assert.Equal("feature_flags.validation", missing.Failure!.Code);

        var stale = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(concurrencyStamp: Guid.NewGuid()));
        Assert.Equal(409, stale.Failure!.HttpStatus);
        Assert.Equal("feature_flags.concurrency_conflict", stale.Failure.Code);

        var updated = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(concurrencyStamp: stamp));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.NotEqual(stamp, updated.Value!.ConcurrencyStamp);

        // Override: no stamp accepted, stale stamp 409, current ok.
        var noStamp = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Block));
        Assert.True(noStamp.IsSuccess, noStamp.Failure?.Message);
        var staleOverride = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Block,
                ConcurrencyStamp: stamp));
        Assert.Equal(409, staleOverride.Failure!.HttpStatus);
        Assert.Equal("feature_flags.concurrency_conflict", staleOverride.Failure.Code);
        var currentOverride = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Block,
                ConcurrencyStamp: await h.StampAsync()));
        Assert.True(currentOverride.IsSuccess, currentOverride.Failure?.Message);
    }

    // (6) Evaluation fails closed on database failure, uncached.
    [Fact]
    public async Task Evaluation_fails_closed_on_database_failure_and_does_not_cache_it()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create());
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        var interceptor = new ThrowingInterceptor();
        h.Interceptor = interceptor;
        h.Cache.BumpGeneration();
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
        var all = await h.Service().EvaluateAllAsync(h.TenantId);
        Assert.Empty(all.Flags);

        // The failure was not cached: once the database answers, the
        // very next evaluation reloads and sees the flag again.
        interceptor.Armed = false;
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
    }

    [Fact]
    public async Task Evaluation_cancellation_propagates()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create());
        h.Cache.BumpGeneration();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            h.Service().IsEnabledAsync("test.sample_feature", h.TenantId, cts.Token));
    }

    // (7) Tenant existence on override writes.
    [Fact]
    public async Task Override_for_unknown_tenant_is_404_and_unwired_lookup_fails_closed()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(),
            FeatureFlagHarness.Create(lifecycle: FeatureFlagLifecycle.Preview,
                defaultEnabled: false));

        var unknown = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            Guid.NewGuid(), new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.Equal(404, unknown.Failure!.HttpStatus);
        Assert.Equal("feature_flags.tenant_not_found", unknown.Failure.Code);

        var unwired = await h.Service(withTenantLookup: false)
            .SetTenantOverrideAsync("test.sample_feature", h.TenantId,
                new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.Equal(503, unwired.Failure!.HttpStatus);
        Assert.Equal("feature_flags.tenant_lookup_unavailable", unwired.Failure.Code);

        h.TenantLookup.Throw = true;
        var lookupDown = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.Equal(503, lookupDown.Failure!.HttpStatus);
        Assert.Empty(await h.Db().TenantOverrides.ToListAsync());
    }

    // (8) Wildcard normalization + effective environments.
    [Fact]
    public async Task Wildcard_environments_normalize_and_effective_environments_are_exposed()
    {
        using var h = new FeatureFlagHarness(environment: "Staging");
        var configured = await FeatureFlagHarness.CreateConfiguredAsync(
            h.Service(), FeatureFlagHarness.Create(environments: new[] { "Production" }));
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        var wildcard = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(environments: new[] { "*" },
                concurrencyStamp: configured.Value!.ConcurrencyStamp));
        Assert.True(wildcard.IsSuccess, wildcard.Failure?.Message);
        Assert.Equal(new[] { "Production", "Staging" }, wildcard.Value!.Environments);
        Assert.Equal(new[] { "Production", "Staging" }, wildcard.Value.EffectiveEnvironments);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        // Explicit names take canonical casing and deduplicate.
        var recased = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(environments: new[] { "production", "PRODUCTION" },
                concurrencyStamp: wildcard.Value.ConcurrencyStamp));
        Assert.Equal(new[] { "Production" }, recased.Value!.Environments);
        Assert.Equal(new[] { "Production" }, recased.Value.EffectiveEnvironments);

        // A legacy stored "*" expands at read and evaluation.
        await using (var db = h.Db())
        {
            var row = await db.Features.SingleAsync();
            row.Environments = "*";
            await db.SaveChangesAsync();
        }
        h.Cache.BumpGeneration();
        var legacy = await h.Service().GetAsync("test.sample_feature");
        Assert.Equal(new[] { "*" }, legacy.Value!.Environments);
        Assert.Equal(new[] { "Production", "Staging" }, legacy.Value.EffectiveEnvironments);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
    }

    // (9) Reason on turn-on transitions and Allow overrides.
    [Fact]
    public async Task Turning_on_for_anyone_requires_a_reason()
    {
        using var h = new FeatureFlagHarness();
        var created = await h.Service().CreateAsync(FeatureFlagHarness.Create());
        Assert.True(created.IsSuccess, created.Failure?.Message);

        // Proposed -> InDevelopment turns nothing on: no reason needed.
        var inDev = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.InDevelopment,
                defaultEnabled: false, reason: null,
                concurrencyStamp: created.Value!.ConcurrencyStamp));
        Assert.True(inDev.IsSuccess, inDev.Failure?.Message);

        // -> Preview turns internal tenants on: reason required.
        var previewNoReason = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Preview,
                defaultEnabled: false, reason: null,
                concurrencyStamp: inDev.Value!.ConcurrencyStamp));
        Assert.False(previewNoReason.IsSuccess);
        Assert.Equal("reason", previewNoReason.Failure!.FieldErrors![0].Field);
        var preview = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Preview,
                defaultEnabled: false, reason: "internal test",
                concurrencyStamp: inDev.Value.ConcurrencyStamp));
        Assert.True(preview.IsSuccess, preview.Failure?.Message);

        // Allow override without a reason is refused; with one, ok.
        var allowNoReason = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow));
        Assert.False(allowNoReason.IsSuccess);
        var allow = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.True(allow.IsSuccess, allow.Failure?.Message);

        // Preview -> Released with default off turns nobody new on
        // (Allow tenant already on, internal turns OFF): no reason.
        var releasedDark = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Released,
                defaultEnabled: false, reason: null,
                concurrencyStamp: await h.StampAsync()));
        Assert.True(releasedDark.IsSuccess, releasedDark.Failure?.Message);

        // Default off -> on turns every ordinary tenant on: reason.
        var defaultOnNoReason = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(defaultEnabled: true, reason: null,
                concurrencyStamp: releasedDark.Value!.ConcurrencyStamp));
        Assert.False(defaultOnNoReason.IsSuccess);
        var defaultOn = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(defaultEnabled: true, reason: "general release",
                concurrencyStamp: releasedDark.Value.ConcurrencyStamp));
        Assert.True(defaultOn.IsSuccess, defaultOn.Failure?.Message);

        // Adding an environment turns that environment on: reason.
        var envNoReason = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(environments: new[] { "Production", "Staging" },
                reason: null, concurrencyStamp: defaultOn.Value!.ConcurrencyStamp));
        Assert.False(envNoReason.IsSuccess);
    }

    // (11) Registry read is platform-only like the rest.
    [Fact]
    public async Task Registry_read_is_platform_only()
    {
        using var h = new FeatureFlagHarness();
        h.Permissions.Allow = false;
        var denied = await h.Service().ListRegistryAsync();
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);
    }

    private sealed class FixedRegistry(params RegisteredFeatureFlag[] all) : IFeatureFlagRegistry
    {
        public IReadOnlyList<RegisteredFeatureFlag> All { get; } = all;
        public bool TryGet(string? key, out RegisteredFeatureFlag definition)
        {
            definition = All.FirstOrDefault(x => x.Key == key)!;
            return definition is not null;
        }
    }

    private sealed class ThrowingInterceptor : DbCommandInterceptor
    {
        public bool Armed { get; set; } = true;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            if (Armed && command.CommandText.Contains("FLG_Features"))
                throw new InvalidOperationException("database down");
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("FLG_Features"))
                throw new InvalidOperationException("database down");
            return ValueTask.FromResult(result);
        }
    }
}
