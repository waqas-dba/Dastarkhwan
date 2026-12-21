using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Services;
using CoreKit.FeatureFlags.Validation;
using CoreKit.Subscription.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.FeatureFlags.Tests;

/// <summary>Review-fix regressions: forward lifecycle jumps in one
/// PUT (the admin dialog picks a target stage; stage-walking would
/// demand a reason per hop and scatter one decision across audit
/// rows), retired no-op environment order, Block-removal reason,
/// Allow while the kill switch is engaged, reserved registry/audit
/// keys, and the Subscription permission-literal pin.</summary>
public sealed class FeatureFlagReviewFixTests
{
    [Fact]
    public async Task Forward_jump_is_one_put_one_audit_row_and_reason_rules_are_unchanged()
    {
        using var h = new FeatureFlagHarness();
        var created = await h.Service().CreateAsync(FeatureFlagHarness.Create());
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Equal(FeatureFlagLifecycle.Proposed, created.Value!.Lifecycle);
        var auditBefore = await h.Db().AuditLogs.CountAsync();

        // Proposed -> Released in one PUT turns ordinary tenants on:
        // the turn-on reason rule judges the whole jump, so no
        // reason is still a refusal and nothing is written.
        var noReason = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Released,
                defaultEnabled: true, reason: null,
                concurrencyStamp: created.Value.ConcurrencyStamp));
        Assert.False(noReason.IsSuccess);
        Assert.Equal("reason", noReason.Failure!.FieldErrors![0].Field);
        Assert.Equal(auditBefore, await h.Db().AuditLogs.CountAsync());

        var jumped = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Released,
                defaultEnabled: true, reason: "general release",
                concurrencyStamp: created.Value.ConcurrencyStamp));
        Assert.True(jumped.IsSuccess, jumped.Failure?.Message);
        Assert.Equal(FeatureFlagLifecycle.Released, jumped.Value!.Lifecycle);
        Assert.Equal(created.Value.ConfigRevision + 1, jumped.Value.ConfigRevision);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        // Exactly one audit row for the jump, naming both ends.
        Assert.Equal(auditBefore + 1, await h.Db().AuditLogs.CountAsync());
        var jumpAudit = await h.Db().AuditLogs
            .OrderByDescending(x => x.OccurredAtUtc).FirstAsync();
        Assert.Equal("feature_flag.updated", jumpAudit.Operation);
        Assert.Equal("general release", jumpAudit.Reason);
        Assert.Contains("\"lifecycle\":\"Proposed\"", jumpAudit.BeforeJson);
        Assert.Contains("\"lifecycle\":\"Released\"", jumpAudit.AfterJson);

        // Released -> Deprecated with the same default turns nobody
        // new on, so it needs no reason (rules unchanged).
        var deprecated = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Deprecated,
                defaultEnabled: true, reason: null,
                concurrencyStamp: jumped.Value.ConcurrencyStamp));
        Assert.True(deprecated.IsSuccess, deprecated.Failure?.Message);

        // Backward on the chain is refused...
        foreach (var backward in new[]
                 {
                     FeatureFlagLifecycle.Released,
                     FeatureFlagLifecycle.Preview,
                     FeatureFlagLifecycle.Proposed,
                 })
        {
            var refused = await h.Service().UpdateAsync("test.sample_feature",
                FeatureFlagHarness.Update(lifecycle: backward,
                    concurrencyStamp: await h.StampAsync()));
            Assert.False(refused.IsSuccess, backward.ToString());
            Assert.Equal("feature_flags.lifecycle_transition_invalid",
                refused.Failure!.Code);
        }

        // ...except via Disabled: off first (a turn-off, no reason),
        // then a restart may land directly at any stage.
        var disabled = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Disabled,
                defaultEnabled: false, reason: null,
                concurrencyStamp: await h.StampAsync()));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Message);
        Assert.False(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));

        // Disabled -> Preview turns internal tenants on: reason.
        var previewNoReason = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Preview,
                defaultEnabled: false, reason: null,
                concurrencyStamp: disabled.Value!.ConcurrencyStamp));
        Assert.False(previewNoReason.IsSuccess);
        var preview = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Preview,
                defaultEnabled: false, reason: "restart as preview",
                concurrencyStamp: disabled.Value.ConcurrencyStamp));
        Assert.True(preview.IsSuccess, preview.Failure?.Message);

        // Preview -> InDevelopment is backward: refused. Via
        // Disabled, a restart straight to Released is allowed.
        var backwardFromPreview = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.InDevelopment,
                defaultEnabled: false, concurrencyStamp: await h.StampAsync()));
        Assert.Equal("feature_flags.lifecycle_transition_invalid",
            backwardFromPreview.Failure!.Code);
        Assert.True((await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Disabled,
                defaultEnabled: false, reason: null,
                concurrencyStamp: await h.StampAsync()))).IsSuccess);
        var restarted = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Released,
                defaultEnabled: true, reason: "restart released",
                concurrencyStamp: await h.StampAsync()));
        Assert.True(restarted.IsSuccess, restarted.Failure?.Message);
        Assert.True(await h.Service().IsEnabledAsync("test.sample_feature", h.TenantId));
    }

    [Fact]
    public async Task Forward_jump_that_turns_nobody_on_needs_no_reason()
    {
        using var h = new FeatureFlagHarness();
        var created = await h.Service().CreateAsync(
            FeatureFlagHarness.Create(key: "catalog.deals_preview"));
        Assert.True(created.IsSuccess, created.Failure?.Message);

        // Proposed -> Deprecated, default off: nobody evaluates on
        // before or after, so the jump needs no reason.
        var jumped = await h.Service().UpdateAsync("catalog.deals_preview",
            new UpdateFeatureFlagRequest(FeatureFlagLifecycle.Deprecated, false,
                new[] { "Production" }, false, Reason: null,
                ConcurrencyStamp: created.Value!.ConcurrencyStamp));
        Assert.True(jumped.IsSuccess, jumped.Failure?.Message);
        Assert.Equal(FeatureFlagLifecycle.Deprecated, jumped.Value!.Lifecycle);
    }

    [Fact]
    public async Task Retired_no_op_environment_order_and_case_do_not_matter()
    {
        using var h = new FeatureFlagHarness();
        var retired = await FeatureFlagHarness.CreateConfiguredAsync(h.Service(),
            FeatureFlagHarness.Create(lifecycle: FeatureFlagLifecycle.Retired,
                defaultEnabled: false,
                environments: new[] { "Production", "Staging" }));
        Assert.True(retired.IsSuccess, retired.Failure?.Message);
        var auditCount = await h.Db().AuditLogs.CountAsync();

        // Same allowlist, reversed and recased: still an exact no-op.
        var noOp = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Retired,
                defaultEnabled: false,
                environments: new[] { "staging", "PRODUCTION" },
                concurrencyStamp: retired.Value!.ConcurrencyStamp));
        Assert.True(noOp.IsSuccess, noOp.Failure?.Message);
        Assert.Equal(retired.Value.ConfigRevision, noOp.Value!.ConfigRevision);
        Assert.Equal(retired.Value.ConcurrencyStamp, noOp.Value.ConcurrencyStamp);
        Assert.Equal(auditCount, await h.Db().AuditLogs.CountAsync());

        // A genuinely different allowlist is still refused.
        var changed = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(lifecycle: FeatureFlagLifecycle.Retired,
                defaultEnabled: false, environments: new[] { "Production" },
                concurrencyStamp: await h.StampAsync()));
        Assert.False(changed.IsSuccess);
        Assert.Equal("feature_flags.retired_immutable", changed.Failure!.Code);
    }

    [Fact]
    public async Task Removing_a_block_requires_a_reason_removing_an_allow_does_not()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(),
            FeatureFlagHarness.Create(lifecycle: FeatureFlagLifecycle.Preview,
                defaultEnabled: false));
        Assert.True((await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Block)))
            .IsSuccess);

        // Removing the Block can turn this business on: reason
        // required, and the override survives the refusal.
        foreach (var missing in new string?[] { null, "", "   " })
        {
            var refused = await h.Service().RemoveTenantOverrideAsync(
                "test.sample_feature", h.TenantId, missing);
            Assert.False(refused.IsSuccess);
            Assert.Equal("feature_flags.validation", refused.Failure!.Code);
            Assert.Equal("reason", refused.Failure.FieldErrors![0].Field);
        }
        Assert.Single(await h.Db().TenantOverrides.ToListAsync());

        var removed = await h.Service().RemoveTenantOverrideAsync(
            "test.sample_feature", h.TenantId, "block lifted after review");
        Assert.True(removed.IsSuccess, removed.Failure?.Message);
        Assert.Empty(await h.Db().TenantOverrides.ToListAsync());
        var audit = await h.Db().AuditLogs
            .OrderByDescending(x => x.OccurredAtUtc).FirstAsync();
        Assert.Equal("feature_flag.tenant_override_removed", audit.Operation);
        Assert.Equal("block lifted after review", audit.Reason);

        // Removing an Allow only turns a business off: no reason.
        Assert.True((await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.OtherTenantId,
            new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot")))
            .IsSuccess);
        var allowRemoved = await h.Service().RemoveTenantOverrideAsync(
            "test.sample_feature", h.OtherTenantId, null);
        Assert.True(allowRemoved.IsSuccess, allowRemoved.Failure?.Message);
    }

    [Fact]
    public async Task Allow_override_is_refused_while_kill_switch_engaged_block_is_allowed()
    {
        using var h = new FeatureFlagHarness();
        await FeatureFlagHarness.CreateConfiguredAsync(h.Service(),
            FeatureFlagHarness.Create());
        var killed = await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(killSwitch: true, reason: "incident 7",
                concurrencyStamp: await h.StampAsync()));
        Assert.True(killed.IsSuccess, killed.Failure?.Message);

        var allow = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.False(allow.IsSuccess);
        Assert.Equal("feature_flags.kill_switch_engaged", allow.Failure!.Code);
        Assert.Empty(await h.Db().TenantOverrides.ToListAsync());

        // Block stays allowed while killed.
        var block = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Block));
        Assert.True(block.IsSuccess, block.Failure?.Message);
        Assert.True((await h.Service().RemoveTenantOverrideAsync(
            "test.sample_feature", h.TenantId, "cleanup")).IsSuccess);

        // After release the same Allow is accepted.
        Assert.True((await h.Service().UpdateAsync("test.sample_feature",
            FeatureFlagHarness.Update(killSwitch: false, reason: "incident over",
                concurrencyStamp: await h.StampAsync()))).IsSuccess);
        var allowed = await h.Service().SetTenantOverrideAsync("test.sample_feature",
            h.TenantId, new SetTenantOverrideRequest(TenantOverrideState.Allow, "pilot"));
        Assert.True(allowed.IsSuccess, allowed.Failure?.Message);
    }

    [Fact]
    public async Task Reserved_registry_and_audit_keys_are_refused_by_validation_and_sync()
    {
        using var h = new FeatureFlagHarness();
        Assert.False(FeatureFlagShape.IsValidKey("registry"));
        Assert.False(FeatureFlagShape.IsValidKey("audit"));
        Assert.True(FeatureFlagShape.IsReservedKey("Registry"));
        // Only the exact route segments are reserved.
        Assert.True(FeatureFlagShape.IsValidKey("test.sample_feature"));

        foreach (var key in new[] { "registry", "audit" })
        {
            var created = await h.Service().CreateAsync(FeatureFlagHarness.Create(key: key));
            Assert.False(created.IsSuccess, key);
            Assert.Equal("feature_flags.validation", created.Failure!.Code);
            Assert.Contains("reserved", created.Failure.Message);

            var registry = new FixedRegistry(new RegisteredFeatureFlag(
                key, "Reserved", null, "Orders", null,
                new[] { "Production" }, "2026.12.20.1"));
            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new FeatureFlagRegistrySynchronizer(h.Db(), h.Time, registry)
                    .SynchronizeAsync());
            Assert.Contains("reserved", thrown.Message);
        }
        Assert.Empty(await h.Db().Features.ToListAsync());
    }

    [Fact]
    public void Subscription_permission_literal_matches_the_feature_flag_constant()
    {
        // Subscription cannot reference FeatureFlags.Contracts (the
        // module-boundary matrix runs the dependency the other way),
        // so its literal is pinned to the owning constant here.
        Assert.Equal(FeatureFlagPermissionNames.Manage,
            SubscriptionPermissionNames.FeatureFlagsManageAlternative);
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
}
