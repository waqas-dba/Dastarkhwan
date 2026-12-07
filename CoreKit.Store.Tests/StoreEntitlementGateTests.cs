using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using CoreKit.Subscription.Contracts;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-02 entitlement consumption (STR-INT-002, D-048): the gate's mapping from
/// EffectiveEntitlementDto shapes to fail-closed answers, its behaviour when the
/// reader is unwired or down (spec test matrix L-group: fail closed, no state, no
/// exception escaping), request-scoped memoisation (STR-NFR-003: exactly one reader
/// call per tenant/key per scope), and the source-scan pin that keeps the banned
/// numeric-limit shortcut out of CoreKit.Store permanently.
/// </summary>
public sealed class StoreEntitlementGateTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private const string ChannelKey = "store.channel_whatsapp";

    private static StoreEntitlementGate Gate(FakeSubscriptionEntitlementReader reader) => new(reader);

    [Fact]
    public async Task Configured_numeric_value_is_honoured()
    {
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 5m);

        var limit = await Gate(reader).GetBranchLimitAsync(TenantId);

        Assert.False(limit.IsUnlimited);
        Assert.Equal(5, limit.Limit);
        Assert.True(limit.AllowsCreation(4));
        Assert.False(limit.AllowsCreation(5));
    }

    [Fact]
    public async Task Fractional_numeric_value_is_floored()
    {
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 3.9m);

        var limit = await Gate(reader).GetBranchLimitAsync(TenantId);

        Assert.Equal(3, limit.Limit);
    }

    [Fact]
    public async Task Negative_numeric_value_clamps_to_zero()
    {
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, -2m);

        var limit = await Gate(reader).GetBranchLimitAsync(TenantId);

        Assert.False(limit.IsUnlimited);
        Assert.Equal(0, limit.Limit);
        Assert.False(limit.AllowsCreation(0));
    }

    [Fact]
    public async Task Unlimited_numeric_entitlement_skips_the_count_check()
    {
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, null, unlimited: true);

        var limit = await Gate(reader).GetBranchLimitAsync(TenantId);

        Assert.True(limit.IsUnlimited);
        Assert.True(limit.AllowsCreation(100_000));
    }

    [Fact]
    public async Task Unconfigured_feature_resolves_to_zero()
    {
        // Nothing scripted: the reader answers Configured=false, as it does both for a
        // plan that never granted the feature and for an expired subscription.
        var reader = new FakeSubscriptionEntitlementReader();

        var limit = await Gate(reader).GetBranchLimitAsync(TenantId);

        Assert.False(limit.IsUnlimited);
        Assert.Equal(0, limit.Limit);
    }

    [Fact]
    public async Task Non_numeric_type_resolves_to_zero_even_with_a_value_present()
    {
        // Mis-typed catalogue data: a Boolean-typed DTO carrying a numeric value must
        // not leak into the branch limit.
        var reader = new FakeSubscriptionEntitlementReader()
            .Script(new EffectiveEntitlementDto(StoreFeatureKeys.MaxBranches, EntitlementType.Boolean,
                Configured: true, Unlimited: false, BooleanValue: true, NumericValue: 7m));

        var limit = await Gate(reader).GetBranchLimitAsync(TenantId);

        Assert.False(limit.IsUnlimited);
        Assert.Equal(0, limit.Limit);
    }

    [Fact]
    public async Task Configured_numeric_with_null_value_resolves_to_zero()
    {
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, null);

        var limit = await Gate(reader).GetBranchLimitAsync(TenantId);

        Assert.False(limit.IsUnlimited);
        Assert.Equal(0, limit.Limit);
    }

    [Fact]
    public async Task Unwired_reader_resolves_to_zero_and_denies_features()
    {
        var gate = new StoreEntitlementGate();

        var limit = await gate.GetBranchLimitAsync(TenantId);

        Assert.False(limit.IsUnlimited);
        Assert.Equal(0, limit.Limit);
        Assert.False(await gate.HasFeatureAsync(TenantId, ChannelKey));
    }

    [Fact]
    public async Task Reader_failure_fails_closed_without_an_exception_escaping()
    {
        var reader = new FakeSubscriptionEntitlementReader { ThrowOnRead = true }
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 5m);
        var gate = Gate(reader);

        // Subscription down ⇒ fail closed, no state, nothing thrown (L-group).
        var limit = await gate.GetBranchLimitAsync(TenantId);
        Assert.False(limit.IsUnlimited);
        Assert.Equal(0, limit.Limit);
        Assert.False(await gate.HasFeatureAsync(TenantId, ChannelKey));
    }

    [Fact]
    public async Task Resolutions_are_memoised_per_tenant_and_key_within_the_scope()
    {
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 5m);
        var gate = Gate(reader);

        var first = await gate.GetBranchLimitAsync(TenantId);
        var second = await gate.GetBranchLimitAsync(TenantId);

        Assert.Equal(first, second);
        Assert.Equal(1, reader.GetEntitlementCallCount);

        // A different tenant is a different memoisation entry: one more call, no more.
        await gate.GetBranchLimitAsync(Guid.NewGuid());
        Assert.Equal(2, reader.GetEntitlementCallCount);
    }

    [Fact]
    public async Task Boolean_feature_requires_a_configured_true_boolean_entitlement()
    {
        var granted = new FakeSubscriptionEntitlementReader().ScriptBoolean(ChannelKey, true);
        Assert.True(await Gate(granted).HasFeatureAsync(TenantId, ChannelKey));

        var explicitlyOff = new FakeSubscriptionEntitlementReader().ScriptBoolean(ChannelKey, false);
        Assert.False(await Gate(explicitlyOff).HasFeatureAsync(TenantId, ChannelKey));

        var unconfigured = new FakeSubscriptionEntitlementReader();
        Assert.False(await Gate(unconfigured).HasFeatureAsync(TenantId, ChannelKey));

        // A Numeric entitlement under a boolean question never grants the feature.
        var misTyped = new FakeSubscriptionEntitlementReader().ScriptNumeric(ChannelKey, 1m);
        Assert.False(await Gate(misTyped).HasFeatureAsync(TenantId, ChannelKey));
    }

    // ------------------------------------------------------------------
    // D-060 (Theme G / QA-8) logging pins: fail-closed ANOMALY denials are
    // logged (Warning, or Error for a reader exception); configured answers —
    // grants and legitimate plan-state denials alike — are not.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Unconfigured_denial_logs_a_warning_naming_tenant_key_and_reason()
    {
        var logger = new CapturingLogger<StoreEntitlementGate>();
        var gate = new StoreEntitlementGate(new FakeSubscriptionEntitlementReader(), null, logger);

        var limit = await gate.GetBranchLimitAsync(TenantId);

        Assert.Equal(0, limit.Limit);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(TenantId.ToString(), warning.Message);
        Assert.Contains(StoreFeatureKeys.MaxBranches, warning.Message);
        Assert.Contains("unconfigured", warning.Message);
    }

    [Fact]
    public async Task Reader_failure_logs_an_error_with_the_exception_and_still_fails_closed()
    {
        var logger = new CapturingLogger<StoreEntitlementGate>();
        var reader = new FakeSubscriptionEntitlementReader { ThrowOnRead = true }
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 5m);
        var gate = new StoreEntitlementGate(reader, null, logger);

        var limit = await gate.GetBranchLimitAsync(TenantId);

        Assert.Equal(0, limit.Limit);
        var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.IsType<InvalidOperationException>(error.Error);
        Assert.Contains(TenantId.ToString(), error.Message);
    }

    [Fact]
    public async Task Grants_and_configured_plan_state_denials_log_no_warning()
    {
        var logger = new CapturingLogger<StoreEntitlementGate>();

        var numericGrant = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 5m);
        Assert.Equal(5, (await new StoreEntitlementGate(numericGrant, null, logger).GetBranchLimitAsync(TenantId)).Limit);

        var booleanGrant = new FakeSubscriptionEntitlementReader().ScriptBoolean(ChannelKey, true);
        Assert.True(await new StoreEntitlementGate(booleanGrant, null, logger).HasFeatureAsync(TenantId, ChannelKey));

        // A configured FALSE is a legitimate plan state, not a fail-closed
        // anomaly: the resolver asks on anonymous read paths, so it must not
        // produce a warning per page view (D-060 scoping).
        var configuredOff = new FakeSubscriptionEntitlementReader().ScriptBoolean(ChannelKey, false);
        Assert.False(await new StoreEntitlementGate(configuredOff, null, logger).HasFeatureAsync(TenantId, ChannelKey));

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Memoised_denial_logs_once_per_key_not_per_ask()
    {
        var logger = new CapturingLogger<StoreEntitlementGate>();
        var gate = new StoreEntitlementGate(new FakeSubscriptionEntitlementReader(), null, logger);

        await gate.GetBranchLimitAsync(TenantId);
        await gate.GetBranchLimitAsync(TenantId);
        await gate.HasFeatureAsync(TenantId, StoreFeatureKeys.MaxBranches);

        // One resolution of (tenant, key) ⇒ one warning, however often re-asked.
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public void Store_sources_contain_no_banned_numeric_limit_shortcut()
    {
        // STR-INT-002 / D-048 fencing pin: the reader's numeric-limit convenience
        // method (whose null conflates "unconfigured" with "unlimited") must have zero
        // occurrences anywhere in CoreKit.Store sources — the gate's single
        // GetEntitlementAsync call site is the only entitlement read Store may make.
        const string banned = "GetNumeric" + "LimitAsync";
        var storeDir = LocateStoreProjectDirectory();

        var offenders = Directory
            .EnumerateFiles(storeDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment is "obj" or "bin"))
            .Where(path => File.ReadAllText(path).Contains(banned, StringComparison.Ordinal))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Banned entitlement shortcut found in CoreKit.Store sources: {string.Join(", ", offenders)}");
    }

    /// <summary>Walks up from the test assembly's directory until the sibling
    /// CoreKit.Store project is found, so the scan is independent of the working
    /// directory the test host was launched from.</summary>
    private static string LocateStoreProjectDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "CoreKit.Store");
            if (File.Exists(Path.Combine(candidate, "CoreKit.Store.csproj")))
                return candidate;
        }
        throw new InvalidOperationException(
            $"Could not locate the CoreKit.Store project above '{AppContext.BaseDirectory}'.");
    }
}
