using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using CoreKit.Subscription.Contracts;
using Microsoft.Extensions.Caching.Memory;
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
    public async Task Employee_limit_distinguishes_configured_zero_from_unconfigured()
    {
        // D-154: configured 0 vs absent both limit 0, but usage must
        // tell them apart (plan prompt vs full).
        var configuredZero = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxEmployeesPerBranch, 0m);
        var zero = await Gate(configuredZero).GetEmployeeLimitAsync(TenantId);
        Assert.True(zero.IsConfigured);
        Assert.Equal(0, zero.Limit);

        var absent = await Gate(new FakeSubscriptionEntitlementReader())
            .GetEmployeeLimitAsync(TenantId);
        Assert.False(absent.IsConfigured);
        Assert.Equal(0, absent.Limit);

        var unlimited = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxEmployeesPerBranch, null, unlimited: true);
        var unlim = await Gate(unlimited).GetEmployeeLimitAsync(TenantId);
        Assert.True(unlim.IsConfigured);
        Assert.True(unlim.IsUnlimited);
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

    // ------------------------------------------------------------------
    // D-101 (DATA-03) generation-stamped freshness: the gate's cache keys
    // carry the EntitlementGenerationTracker pair, so a post-commit bump by
    // Subscription makes the very next read re-resolve — in both billing
    // directions — while unchanged reads stay memoised and other tenants'
    // entries survive a bump they were not part of.
    // ------------------------------------------------------------------

    private static MemoryCache RealCache() => new(new MemoryCacheOptions());

    [Fact]
    public async Task Unchanged_reads_are_memoised_across_gate_instances_sharing_the_cache()
    {
        using var cache = RealCache();
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 2m);
        var tracker = new EntitlementGenerationTracker();
        // Two gate instances over one IMemoryCache = two requests in the host:
        // the cross-request cache, not any instance state, must do the work.
        var first = new StoreEntitlementGate(reader, cache, null, tracker);
        var second = new StoreEntitlementGate(reader, cache, null, tracker);

        Assert.Equal(2, (await first.GetBranchLimitAsync(TenantId)).Limit);
        Assert.Equal(2, (await second.GetBranchLimitAsync(TenantId)).Limit);
        Assert.Equal(1, reader.GetEntitlementCallCount);
    }

    [Fact]
    public async Task Tenant_bump_makes_the_next_read_re_resolve_and_see_the_upgrade()
    {
        using var cache = RealCache();
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 2m);
        var tracker = new EntitlementGenerationTracker();
        var gate = new StoreEntitlementGate(reader, cache, null, tracker);

        Assert.Equal(2, (await gate.GetBranchLimitAsync(TenantId)).Limit);

        // The tenant's plan change lands (limit 2 -> 5) and Subscription
        // signals it after committing: the next read must see 5, not serve
        // the memoised 2 for the rest of the TTL (DATA-03, upgrade direction).
        reader.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5m);
        tracker.NotifyTenantEntitlementChanged(TenantId);

        Assert.Equal(5, (await gate.GetBranchLimitAsync(TenantId)).Limit);
        Assert.Equal(2, reader.GetEntitlementCallCount);
    }

    [Fact]
    public async Task Tenant_bump_makes_the_next_read_deny_after_suspension()
    {
        using var cache = RealCache();
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 5m);
        var tracker = new EntitlementGenerationTracker();
        var gate = new StoreEntitlementGate(reader, cache, null, tracker);

        Assert.Equal(5, (await gate.GetBranchLimitAsync(TenantId)).Limit);

        // Suspension: the reader now answers unconfigured (its suspended-row
        // exclusion), and the post-commit bump makes the gate ask again
        // instead of serving the granted 5 (DATA-03, suspend direction).
        reader.Script(new EffectiveEntitlementDto(StoreFeatureKeys.MaxBranches, EntitlementType.Numeric,
            Configured: false, Unlimited: false, null, null));
        tracker.NotifyTenantEntitlementChanged(TenantId);

        var limit = await gate.GetBranchLimitAsync(TenantId);
        Assert.Equal(0, limit.Limit);
        Assert.False(limit.AllowsCreation(0));
        Assert.Equal(2, reader.GetEntitlementCallCount);
    }

    [Fact]
    public async Task Global_bump_makes_every_tenant_re_resolve()
    {
        using var cache = RealCache();
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 2m);
        var tracker = new EntitlementGenerationTracker();
        var gate = new StoreEntitlementGate(reader, cache, null, tracker);
        var otherTenant = Guid.NewGuid();

        await gate.GetBranchLimitAsync(TenantId);
        await gate.GetBranchLimitAsync(otherTenant);
        Assert.Equal(2, reader.GetEntitlementCallCount);

        // A feature-catalogue change is platform-wide: the global bump must
        // re-resolve every tenant, not just one.
        tracker.NotifyFeatureEntitlementChanged(StoreFeatureKeys.MaxBranches);

        await gate.GetBranchLimitAsync(TenantId);
        await gate.GetBranchLimitAsync(otherTenant);
        Assert.Equal(4, reader.GetEntitlementCallCount);
    }

    [Fact]
    public async Task Tenant_bump_does_not_re_resolve_another_tenant()
    {
        using var cache = RealCache();
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptNumeric(StoreFeatureKeys.MaxBranches, 2m);
        var tracker = new EntitlementGenerationTracker();
        var gate = new StoreEntitlementGate(reader, cache, null, tracker);
        var otherTenant = Guid.NewGuid();

        await gate.GetBranchLimitAsync(TenantId);
        await gate.GetBranchLimitAsync(otherTenant);
        Assert.Equal(2, reader.GetEntitlementCallCount);

        tracker.NotifyTenantEntitlementChanged(TenantId);

        // Tenant A re-resolves; tenant B's memoised answer survives untouched.
        await gate.GetBranchLimitAsync(TenantId);
        Assert.Equal(3, reader.GetEntitlementCallCount);
        await gate.GetBranchLimitAsync(otherTenant);
        Assert.Equal(3, reader.GetEntitlementCallCount);
    }

    [Fact]
    public async Task Read_resolved_under_the_pre_bump_generation_is_never_served_after_the_bump()
    {
        using var cache = RealCache();
        // First resolution answers 2, every later one 5: if the post-bump read
        // returns 5, it re-resolved; the stored pre-bump 2 was never served.
        var reader = new GatedEntitlementReader(firstValue: 2m, laterValue: 5m);
        var tracker = new EntitlementGenerationTracker();
        var gate = new StoreEntitlementGate(reader, cache, null, tracker);

        var inFlight = gate.GetBranchLimitAsync(TenantId);
        await reader.Started.Task; // the resolution began under generation (0, 0)
        tracker.NotifyTenantEntitlementChanged(TenantId); // the bump lands mid-read
        reader.Release.TrySetResult();

        // The in-flight caller keeps the answer it resolved (2)…
        Assert.Equal(2, (await inFlight).Limit);
        // …but that answer was stored under the pre-bump generation, so the
        // next read re-resolves instead of serving it.
        Assert.Equal(5, (await gate.GetBranchLimitAsync(TenantId)).Limit);
        Assert.Equal(2, reader.CallCount);
    }

    /// <summary>A reader whose first call blocks until released, so a test can
    /// land a generation bump while a resolution is in flight. The first call
    /// answers <paramref name="firstValue"/>, later calls
    /// <paramref name="laterValue"/>. The fence members throw, exactly like
    /// <see cref="FakeSubscriptionEntitlementReader"/>.</summary>
    private sealed class GatedEntitlementReader : ISubscriptionEntitlementReader
    {
        private readonly decimal _firstValue;
        private readonly decimal _laterValue;

        public GatedEntitlementReader(decimal firstValue, decimal laterValue)
        {
            _firstValue = firstValue;
            _laterValue = laterValue;
        }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CallCount { get; private set; }

        public async Task<EffectiveEntitlementDto> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        {
            CallCount++;
            Started.TrySetResult();
            await Release.Task;
            return new EffectiveEntitlementDto(featureKey, EntitlementType.Numeric,
                Configured: true, Unlimited: false, null, CallCount == 1 ? _firstValue : _laterValue);
        }

        public Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
            => throw new NotSupportedException("Store must resolve features through GetEntitlementAsync only (STR-INT-002).");

        public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
            => throw new NotSupportedException("Banned in Store code (STR-INT-002 / D-048).");

        public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
            => throw new NotSupportedException("Store must resolve limits through GetEntitlementAsync only (STR-INT-002).");

        public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
            => throw new NotSupportedException("Store must resolve entitlements through GetEntitlementAsync only (STR-INT-002).");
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
