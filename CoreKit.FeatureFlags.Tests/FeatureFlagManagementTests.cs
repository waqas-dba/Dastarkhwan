using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.FeatureFlags.Tests;

public sealed class FeatureFlagManagementTests
{
    [Fact]
    public async Task Registry_sync_is_idempotent_and_keeps_operational_configuration()
    {
        using var h = new FeatureFlagHarness();
        var first = new FeatureFlagRegistrySynchronizer(h.Db(), h.Time, h.Registry);
        await first.SynchronizeAsync();
        await first.SynchronizeAsync();

        var row = await h.Db().Features.SingleAsync(x => x.Key == "test.sample_feature");
        Assert.Equal(FeatureFlagLifecycle.Proposed, row.Lifecycle);
        Assert.False(row.DefaultEnabled);
        Assert.Equal("Production,Staging", row.Environments);
        Assert.Equal(2, await h.Db().Features.CountAsync());
        Assert.Equal(2, await h.Db().AuditLogs.CountAsync(x => x.Operation == "feature_flag.registered"));

        await using (var edit = h.Db())
        {
            row = await edit.Features.SingleAsync(x => x.Key == "test.sample_feature");
            row.Lifecycle = FeatureFlagLifecycle.InDevelopment;
            row.DefaultEnabled = true;
            row.Environments = "Staging";
            row.KillSwitch = true;
            await edit.SaveChangesAsync();
        }
        await first.SynchronizeAsync();

        row = await h.Db().Features.SingleAsync(x => x.Key == "test.sample_feature");
        Assert.Equal(FeatureFlagLifecycle.InDevelopment, row.Lifecycle);
        Assert.True(row.DefaultEnabled);
        Assert.Equal("Staging", row.Environments);
        Assert.True(row.KillSwitch);
    }

    [Fact]
    public async Task Create_then_evaluate_round_trip_with_audit()
    {
        using var h = new FeatureFlagHarness();
        var created = await FeatureFlagHarness.CreateConfiguredAsync(
            h.Service(), FeatureFlagHarness.Create());
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Equal(4, created.Value!.ConfigRevision);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
        // Unknown keys fail closed.
        Assert.False(await h.Service().IsEnabledAsync("test.unknown", h.TenantId));

        var audit = await h.Service().ListAuditAsync("test.sample_feature", 1, 10);
        Assert.True(audit.IsSuccess);
        var row = Assert.Single(audit.Value!, x => x.Operation == "feature_flag.created");
        Assert.Equal("feature_flag.created", row.Operation);
        Assert.Equal(h.ActorId, row.ActorId);
        Assert.Null(row.BeforeJson);
        Assert.Contains("test.sample_feature", row.AfterJson);
    }

    [Fact]
    public async Task Management_is_platform_only_fail_closed()
    {
        using var h = new FeatureFlagHarness();
        // No platform permission.
        h.Permissions.Allow = false;
        var denied = await h.Service().CreateAsync(FeatureFlagHarness.Create());
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);
        Assert.Equal("feature_flags.forbidden", denied.Failure.Code);
        // No actor at all (tenant-plane shape).
        h.Permissions.Allow = true;
        var anonymous = await h.Service(withActor: false)
            .CreateAsync(FeatureFlagHarness.Create());
        Assert.False(anonymous.IsSuccess);
        // Checker not wired.
        var unwired = await h.Service(withPermissions: false)
            .CreateAsync(FeatureFlagHarness.Create());
        Assert.False(unwired.IsSuccess);
        // Nothing was written by any denied attempt.
        Assert.Empty(await h.Db().Features.ToListAsync());
        Assert.Empty(await h.Db().AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Duplicate_key_and_invalid_shapes_are_refused()
    {
        using var h = new FeatureFlagHarness();
        Assert.True((await h.Service().CreateAsync(FeatureFlagHarness.Create())).IsSuccess);
        var duplicate = await h.Service().CreateAsync(FeatureFlagHarness.Create());
        Assert.Equal(409, duplicate.Failure!.HttpStatus);
        Assert.Equal("feature_flags.key_exists", duplicate.Failure.Code);

        foreach (var bad in new[]
                 {
                     FeatureFlagHarness.Create(key: "NoDots"),
                     FeatureFlagHarness.Create(key: "UPPER.case"),
                     FeatureFlagHarness.Create(key: "ok.key", environments: Array.Empty<string>()),
                     // Security surfaces may not be flag-owned.
                     FeatureFlagHarness.Create(key: "ok.key", owningModule: "Identity"),
                     FeatureFlagHarness.Create(key: "ok.key", owningModule: "Access"),
                     FeatureFlagHarness.Create(key: "ok.key", owningModule: "Tenant"),
                     // Unknown entitlement dependency documents a gate
                     // that does not exist.
                     FeatureFlagHarness.Create(key: "ok.key",
                         entitlementDependency: "nope.not_a_key"),
                 })
        {
            var result = await h.Service().CreateAsync(bad);
            Assert.False(result.IsSuccess, bad.Key);
            Assert.Equal(400, result.Failure!.HttpStatus);
        }
        // A known entitlement dependency is accepted (informational).
        var known = await h.Service().CreateAsync(FeatureFlagHarness.Create(
            key: "catalog.deals_preview", owningModule: "Catalog",
            entitlementDependency: "store.digital_menu"));
        Assert.True(known.IsSuccess, known.Failure?.Message);
    }

    [Fact]
    public async Task Kill_switch_requires_reason_and_takes_effect_immediately()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create());
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        var noReason = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(killSwitch: true, reason: null,
                concurrencyStamp: await h.StampAsync()));
        Assert.False(noReason.IsSuccess);
        Assert.Equal("feature_flags.validation", noReason.Failure!.Code);

        var killed = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(killSwitch: true, reason: "incident 42",
                concurrencyStamp: await h.StampAsync()));
        Assert.True(killed.IsSuccess, killed.Failure?.Message);
        Assert.Equal(5, killed.Value!.ConfigRevision);
        // Same process, no TTL wait: generation bump reloads.
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        var audit = await h.Service().ListAuditAsync("test.sample_feature", 1, 10);
        Assert.Equal("feature_flag.kill_switch_engaged", audit.Value![0].Operation);
        Assert.Equal("incident 42", audit.Value[0].Reason);
        Assert.Contains("\"killSwitch\":false", audit.Value[0].BeforeJson);
        Assert.Contains("\"killSwitch\":true", audit.Value[0].AfterJson);

        // An edit while the switch STAYS engaged needs no reason
        // (the reason rule is the engagement transition only).
        var editWhileKilled = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(killSwitch: true, reason: null,
                concurrencyStamp: await h.StampAsync()));
        Assert.True(editWhileKilled.IsSuccess, editWhileKilled.Failure?.Message);

        // Releasing the switch restores the lifecycle state (and is
        // a turn-on, so it carries a reason).
        await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(killSwitch: false, reason: "incident over",
                concurrencyStamp: await h.StampAsync()));
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
    }

    [Fact]
    public async Task Tenant_overrides_allow_block_remove_and_purge()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create(
            lifecycle: FeatureFlagLifecycle.Preview, defaultEnabled: false));
        // Preview: internal tenant on, ordinary tenant off.
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.InternalTenantId));
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        // Pilot Allow turns the ordinary tenant on.
        var allowed = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.True(allowed.IsSuccess, allowed.Failure?.Message);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.OtherTenantId));

        // Block replaces Allow on the same row.
        await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Block, "abuse"));
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
        Assert.Single(await h.Db().TenantOverrides.ToListAsync());

        // Removal returns to the lifecycle default; second removal 404s.
        var removed = await h.Service().RemoveTenantOverrideAsync(
            "test.sample_feature", h.TenantId, "pilot over");
        Assert.True(removed.IsSuccess, removed.Failure?.Message);
        var again = await h.Service().RemoveTenantOverrideAsync(
            "test.sample_feature", h.TenantId, null);
        Assert.Equal(404, again.Failure!.HttpStatus);

        // Tenant-deletion purge removes only that tenant's overrides.
        await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.OtherTenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        await h.Service().PurgeTenantDataAsync(h.TenantId);
        var remaining = await h.Db().TenantOverrides.ToListAsync();
        Assert.Equal(h.OtherTenantId, Assert.Single(remaining).TenantId);
        // Definitions and audit survive the purge, and the purge
        // itself leaves an audit row naming the removed override.
        Assert.Single(await h.Db().Features.ToListAsync());
        var purgeAudit = Assert.Single(await h.Db().AuditLogs.ToListAsync(),
            a => a.Operation == "feature_flag.tenant_override_purged");
        Assert.Equal("test.sample_feature", purgeAudit.FeatureKey);
        Assert.Equal(h.TenantId, purgeAudit.TenantId);
        Assert.Contains("\"Allow\"", purgeAudit.BeforeJson);
        Assert.Null(purgeAudit.AfterJson);
        // Re-firing the purge is idempotent: no rows, no new audit.
        var auditCount = await h.Db().AuditLogs.CountAsync();
        await h.Service().PurgeTenantDataAsync(h.TenantId);
        Assert.Equal(auditCount, await h.Db().AuditLogs.CountAsync());
    }

    [Fact]
    public async Task Evaluated_read_uses_resolved_tenant_only()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create());
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create(
            key: "catalog.deals_preview", owningModule: "Catalog",
            lifecycle: FeatureFlagLifecycle.Preview, defaultEnabled: false));

        var evaluated = await h.Service().GetEvaluatedForCurrentTenantAsync();
        Assert.True(evaluated.IsSuccess, evaluated.Failure?.Message);
        Assert.Equal(h.TenantId, evaluated.Value!.TenantId);
        Assert.Equal("Production", evaluated.Value.Environment);
        Assert.True(evaluated.Value.Flags["test.sample_feature"]);
        Assert.False(evaluated.Value.Flags["catalog.deals_preview"]);

        h.Tenant.Id = null;
        var noTenant = await h.Service().GetEvaluatedForCurrentTenantAsync();
        Assert.False(noTenant.IsSuccess);
        Assert.Equal("tenant.required", noTenant.Failure!.Code);
    }

    [Fact]
    public async Task Registered_flag_with_entitlement_fails_closed_when_subscription_reader_is_unavailable()
    {
        using var h = new FeatureFlagHarness();
        await h.Service().CreateAsync(FeatureFlagHarness.Create(
            key: "catalog.deals_preview", owningModule: "Catalog"));

        Assert.False(await h.Service().IsEnabledAsync("catalog.deals_preview", h.TenantId));
    }

    [Fact]
    public async Task Required_entitlement_is_an_independent_gate_even_for_business_allow()
    {
        using var h = new FeatureFlagHarness();
        var service = h.Service(subscriptions: new TestEntitlementReader(entitled: false));
        await FeatureFlagHarness.CreateConfiguredAsync(service, FeatureFlagHarness.Create(
            key: "catalog.deals_preview", owningModule: "Catalog",
            lifecycle: FeatureFlagLifecycle.Preview, defaultEnabled: false));
        await service.SetTenantOverrideAsync("catalog.deals_preview", h.TenantId,
            new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));

        Assert.False(await service.IsEnabledAsync("catalog.deals_preview", h.TenantId));

        var entitledService = h.Service(subscriptions: new TestEntitlementReader(entitled: true));
        Assert.True(await entitledService.IsEnabledAsync("catalog.deals_preview", h.TenantId));
    }

    [Fact]
    public async Task New_registration_is_dark_cannot_pilot_early_but_can_jump_forward()
    {
        using var h = new FeatureFlagHarness();
        var created = await h.Service().CreateAsync(FeatureFlagHarness.Create(
            lifecycle: FeatureFlagLifecycle.Released, defaultEnabled: true));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Equal(FeatureFlagLifecycle.Proposed, created.Value!.Lifecycle);
        Assert.False(created.Value.DefaultEnabled);

        var earlyAllow = await h.Service().SetTenantOverrideAsync("test.sample_feature", h.TenantId,
            new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.Equal("feature_flags.lifecycle_not_ready_for_pilot", earlyAllow.Failure!.Code);
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        // One PUT may jump straight to Released (no stage-walking);
        // the turn-on reason rule still applies to the jump.
        var jumped = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Released,
                defaultEnabled: true, reason: "general release",
                concurrencyStamp: await h.StampAsync()));
        Assert.True(jumped.IsSuccess, jumped.Failure?.Message);
        Assert.Equal(FeatureFlagLifecycle.Released, jumped.Value!.Lifecycle);
        Assert.True((await h.Service().SetTenantOverrideAsync("test.sample_feature", h.TenantId,
            new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"))).IsSuccess);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
    }

    [Fact]
    public async Task Unregistered_key_cannot_be_created_or_evaluated()
    {
        using var h = new FeatureFlagHarness();
        var result = await h.Service().CreateAsync(FeatureFlagHarness.Create(key: "test.unregistered"));
        Assert.False(result.IsSuccess);
        Assert.Equal("feature_flags.key_not_registered", result.Failure!.Code);
        Assert.False(await h.Service().IsEnabledAsync("test.unregistered", h.TenantId));
    }

    [Fact]
    public async Task Environment_allowlist_gates_evaluation()
    {
        using var h = new FeatureFlagHarness(environment: "Staging");
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create(
            environments: new[] { "Production" }));
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
        await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(environments: new[] { "Production", "Staging" },
                concurrencyStamp: await h.StampAsync()));
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
    }

    [Fact]
    public async Task Snapshot_ttl_backstop_bounds_cross_process_latency()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(), FeatureFlagHarness.Create());
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        // Simulate another process engaging the kill switch directly
        // in the database (no generation bump in this process).
        await using (var db = h.Db())
        {
            var row = await db.Features.SingleAsync();
            row.KillSwitch = true;
            await db.SaveChangesAsync();
        }
        // Within the TTL the snapshot still answers...
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
        // ...and after 30 s the backstop reloads: max latency 30 s.
        h.Time.Now += TimeSpan.FromSeconds(31);
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
    }
}

public sealed class FeatureFlagSnapshotCacheTests
{
    private static readonly IReadOnlyDictionary<string, FeatureFlagDefinition> NoDefinitions =
        new Dictionary<string, FeatureFlagDefinition>();
    private static readonly IReadOnlyDictionary<(string, Guid), TenantOverrideState> NoOverrides =
        new Dictionary<(string, Guid), TenantOverrideState>();

    [Fact]
    public void Snapshot_loaded_across_a_generation_bump_is_never_served_fresh()
    {
        // The kill-switch race: a load starts, a write bumps the
        // generation mid-load, the (possibly pre-write) load finishes.
        // It must not be installed as the fresh snapshot.
        var cache = new FeatureFlagSnapshotCache();
        var generationAtLoadStart = cache.Generation;
        cache.BumpGeneration();
        var loaded = cache.Store(NoDefinitions, NoOverrides,
            DateTimeOffset.UtcNow, generationAtLoadStart);
        Assert.Equal(generationAtLoadStart, loaded.Generation);
        Assert.False(cache.TryGetFresh(DateTimeOffset.UtcNow, out _));

        // A load that starts after the bump installs and serves.
        var fresh = cache.Store(NoDefinitions, NoOverrides,
            DateTimeOffset.UtcNow, cache.Generation);
        Assert.True(cache.TryGetFresh(DateTimeOffset.UtcNow, out var served));
        Assert.Same(fresh, served);
    }
}
