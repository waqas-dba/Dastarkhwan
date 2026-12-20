using System.Collections.Concurrent;
using CoreKit.FeatureFlags.Contracts;

namespace CoreKit.FeatureFlags.Services;

/// <summary>Module options bound at composition: the host environment
/// name evaluation matches against each flag's allowlist, and the
/// internal/test tenant ids Preview flags evaluate on for (config
/// "FeatureFlags:InternalTenantIds" — platform operations data, not
/// tenant-writable; a named pilot tenant that is not internal gets a
/// tenant Allow override instead).</summary>
public sealed class FeatureFlagOptions
{
    public string EnvironmentName { get; set; } = "Production";
    public IReadOnlyCollection<Guid> InternalTenantIds { get; set; } = Array.Empty<Guid>();
}

/// <summary>One immutable evaluation snapshot: every definition plus
/// every tenant override, loaded together so evaluation never mixes
/// two generations.</summary>
public sealed record FeatureFlagSnapshot(
    long Generation,
    DateTimeOffset LoadedAtUtc,
    IReadOnlyDictionary<string, FeatureFlagDefinition> Definitions,
    IReadOnlyDictionary<(string Key, Guid TenantId), TenantOverrideState> Overrides);

/// <summary>
/// Generation cache (the D-101 entitlement pattern, VER-02): the
/// snapshot is served from memory; any write in this process bumps the
/// generation and drops the snapshot, so the next evaluation reloads
/// and the change — kill switch included — is effective immediately.
/// The 30-second TTL is the backstop for a write made by ANOTHER
/// process (or directly in the database): emergency-disable latency
/// is therefore at most 30 seconds, and zero in the writing process
/// (the single-instance deployment has only that process).
/// </summary>
public sealed class FeatureFlagSnapshotCache
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private FeatureFlagSnapshot? _snapshot;
    private long _generation;
    private readonly ConcurrentDictionary<string, byte> _warnedUnknownKeys = new(StringComparer.Ordinal);

    public long Generation => Volatile.Read(ref _generation);

    public bool TryGetFresh(DateTimeOffset now, out FeatureFlagSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_snapshot is { } current
                && current.Generation == _generation
                && now - current.LoadedAtUtc < Ttl)
            {
                snapshot = current;
                return true;
            }
        }
        snapshot = null!;
        return false;
    }

    /// <summary>Install a loaded snapshot. <paramref name="generationAtLoadStart"/>
    /// is the generation captured BEFORE the database load began: if a
    /// write bumped the generation while the load was in flight (kill
    /// switch included), the loaded data may predate that write, so it
    /// is stamped with the captured generation and NOT installed —
    /// the in-flight caller may use it for its own evaluation (the
    /// StoreEntitlementGate D-101 precedent), but no later evaluation
    /// is ever served it; the next read reloads. Stamping with the
    /// generation current at store time would have laundered stale
    /// data into a fresh snapshot.</summary>
    public FeatureFlagSnapshot Store(
        IReadOnlyDictionary<string, FeatureFlagDefinition> definitions,
        IReadOnlyDictionary<(string Key, Guid TenantId), TenantOverrideState> overrides,
        DateTimeOffset now,
        long generationAtLoadStart)
    {
        lock (_gate)
        {
            var snapshot = new FeatureFlagSnapshot(
                generationAtLoadStart, now, definitions, overrides);
            if (generationAtLoadStart == _generation)
                _snapshot = snapshot;
            return snapshot;
        }
    }

    /// <summary>Called after every successful write: the next
    /// evaluation reloads from the database.</summary>
    public void BumpGeneration()
    {
        lock (_gate)
        {
            _generation++;
            _snapshot = null;
        }
    }

    /// <summary>True exactly once per unknown key per process, so the
    /// fail-closed warning is logged once, not per request.</summary>
    public bool ShouldWarnUnknown(string key) => _warnedUnknownKeys.TryAdd(key, 0);
}
