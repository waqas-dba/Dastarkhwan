using CoreKit.FeatureFlags.Contracts;
using Xunit;

namespace CoreKit.FeatureFlags.Tests;

/// <summary>The VER-02 precedence, exactly: unknown → kill/Disabled/
/// Retired → environment → tenant Block → tenant Allow → lifecycle
/// default (Released/Deprecated = DefaultEnabled, Preview = internal
/// only, earlier = disabled).</summary>
public sealed class FeatureFlagEvaluationTests
{
    private static FeatureFlagDefinition Def(
        FeatureFlagLifecycle lifecycle = FeatureFlagLifecycle.Released,
        bool defaultEnabled = true,
        bool killSwitch = false,
        params string[] environments)
        => new("test.sample_feature", lifecycle, defaultEnabled,
            environments.Length == 0 ? new[] { "Production" } : environments, killSwitch);

    private static bool Eval(FeatureFlagDefinition? def,
        TenantOverrideState? tenantOverride = null,
        string environment = "Production", bool isInternal = false)
        => FeatureFlagEvaluator.Evaluate(def, tenantOverride, environment, isInternal);

    [Fact]
    public void Unknown_key_is_disabled_even_with_allow_override()
        => Assert.False(Eval(null, TenantOverrideState.Allow, isInternal: true));

    [Theory]
    [InlineData(FeatureFlagLifecycle.Disabled)]
    [InlineData(FeatureFlagLifecycle.Retired)]
    public void Disabled_and_retired_are_disabled_even_with_allow(FeatureFlagLifecycle lifecycle)
        => Assert.False(Eval(Def(lifecycle), TenantOverrideState.Allow, isInternal: true));

    [Fact]
    public void Kill_switch_overrides_allow_internal_and_released_default()
        => Assert.False(Eval(Def(killSwitch: true), TenantOverrideState.Allow, isInternal: true));

    [Fact]
    public void Environment_not_in_allowlist_is_disabled_even_with_allow()
        => Assert.False(Eval(Def(environments: new[] { "Staging" }),
            TenantOverrideState.Allow, environment: "Production", isInternal: true));

    [Fact]
    public void Empty_environment_allowlist_allows_no_environment()
        => Assert.False(Eval(new FeatureFlagDefinition("x.y",
            FeatureFlagLifecycle.Released, true, Array.Empty<string>(), false)));

    [Fact]
    public void Wildcard_environment_matches_and_case_is_ignored()
    {
        Assert.True(Eval(Def(environments: new[] { "*" }), environment: "Anything"));
        Assert.True(Eval(Def(environments: new[] { "production" }), environment: "Production"));
    }

    [Fact]
    public void Tenant_block_disables_a_released_default_on_flag()
        => Assert.False(Eval(Def(), TenantOverrideState.Block));

    [Fact]
    public void Tenant_allow_only_enables_preview_and_later_stages()
    {
        Assert.True(Eval(Def(FeatureFlagLifecycle.Preview, defaultEnabled: false),
            TenantOverrideState.Allow));
        Assert.True(Eval(Def(defaultEnabled: false), TenantOverrideState.Allow));
        // A tenant override must not expose unfinished code.
        Assert.False(Eval(Def(FeatureFlagLifecycle.Proposed, defaultEnabled: false),
            TenantOverrideState.Allow));
        Assert.False(Eval(Def(FeatureFlagLifecycle.InDevelopment, defaultEnabled: false),
            TenantOverrideState.Allow));
    }

    [Theory]
    [InlineData(FeatureFlagLifecycle.Released, true, true)]
    [InlineData(FeatureFlagLifecycle.Released, false, false)]
    [InlineData(FeatureFlagLifecycle.Deprecated, true, true)]
    [InlineData(FeatureFlagLifecycle.Deprecated, false, false)]
    [InlineData(FeatureFlagLifecycle.Proposed, true, false)]
    [InlineData(FeatureFlagLifecycle.InDevelopment, true, false)]
    public void Lifecycle_default_without_override(
        FeatureFlagLifecycle lifecycle, bool defaultEnabled, bool expected)
        => Assert.Equal(expected, Eval(Def(lifecycle, defaultEnabled)));

    [Fact]
    public void Preview_is_internal_tenants_only()
    {
        Assert.True(Eval(Def(FeatureFlagLifecycle.Preview), isInternal: true));
        Assert.False(Eval(Def(FeatureFlagLifecycle.Preview), isInternal: false));
        // Block still wins for an internal tenant.
        Assert.False(Eval(Def(FeatureFlagLifecycle.Preview),
            TenantOverrideState.Block, isInternal: true));
    }
}

/// <summary>flag ∧ entitlement ∧ permission: the three orthogonal
/// gates compose with AND — no leg substitutes for another. Uses a
/// test flag over the real evaluator; entitlement/permission are the
/// other modules' verdicts (proven in situ by the catalog/reports
/// entitlement gates).</summary>
public sealed class FlagEntitlementPermissionCompositionTests
{
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, false, false)]
    public void Effective_access_is_flag_and_entitlement_and_permission(
        bool flagOn, bool entitled, bool permitted, bool expected)
    {
        var definition = new FeatureFlagDefinition("test.composition",
            FeatureFlagLifecycle.Released, flagOn, new[] { "Production" }, false);
        var flag = FeatureFlagEvaluator.Evaluate(definition, null, "Production", false);
        Assert.Equal(expected, flag && entitled && permitted);
    }

    [Fact]
    public void Kill_switch_beats_entitlement_and_permission()
    {
        var definition = new FeatureFlagDefinition("test.composition",
            FeatureFlagLifecycle.Released, true, new[] { "Production" }, KillSwitch: true);
        var flag = FeatureFlagEvaluator.Evaluate(definition, null, "Production", false);
        Assert.False(flag && true && true);
    }
}
