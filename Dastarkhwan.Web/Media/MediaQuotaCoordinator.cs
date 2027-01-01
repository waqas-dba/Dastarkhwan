namespace Dastarkhwan.Web.Media;

/// <summary>Which quota refused a reservation (plain refusal kinds
/// for the endpoint's message; never internal detail).</summary>
public enum MediaQuotaRefusal
{
    None,
    TenantQuotaExceeded,
    GlobalQuotaExceeded,
    UsageUnknown,
}

/// <summary>
/// Process-wide media quota coordination (media lifecycle Phase D):
/// ONE short ledger lock coordinating the per-tenant quota and the
/// optional global (whole-VPS) quota together, so parallel uploads
/// — same tenant or different tenants — can never each pass their
/// check and jointly overshoot either limit. Single-VPS deployment,
/// in-process only, no Redis (the same boundary the per-tenant
/// media lock already documents).
///
/// Performance shape (review M5): the lock guards ONLY the
/// in-memory ledger (reservations + cached usage) — no filesystem
/// scan ever runs inside it, and reservation disposal never blocks
/// on a semaphore. Usage is cached in-process and reconciled by
/// the acts that change it: a committed reservation moves its
/// bytes from reserved into cached usage, an explicit delete
/// subtracts its bytes (<see cref="NotifyDeleted"/>), and any act
/// whose byte delta is uncertain invalidates the cache
/// (<see cref="Invalidate"/>). A cache entry is (re)scanned —
/// OUTSIDE the lock — when it is unknown or older than
/// <see cref="CacheTtl"/> (periodic refresh catches out-of-band
/// changes); the scan is installed only if the ledger did not
/// change while it ran, otherwise it is retried, so a scan can
/// never overwrite fresher reconciled numbers with a stale
/// snapshot. Unknown usage (scan failure) still refuses: an
/// upload is never admitted on a guess.
///
/// Semantics:
/// - Media:GlobalQuotaBytes unset/0 = NOT CONFIGURED: no global cap
///   is enforced and the platform dashboard reports it as not
///   configured (null quota/percent/warning). It is never derived
///   from disk size and no percentage-of-disk is hardcoded. The
///   per-tenant quota is always enforced either way.
/// - A reservation covers the original + all variants before any
///   byte is written. The caller commits it after a successful
///   save (bytes move reserved -> cached usage) or disposes it
///   uncommitted after a failure/rollback (bytes simply release).
///   Disposal is idempotent and non-blocking.
/// </summary>
public sealed class MediaQuotaCoordinator
{
    /// <summary>How long a scanned usage value is trusted before
    /// the next reservation re-scans (outside the lock). In-process
    /// uploads/deletes reconcile the cache immediately, so the TTL
    /// only bounds how stale an out-of-band disk change can be.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private readonly object _ledger = new();
    private readonly Dictionary<string, long> _reservedByTenant = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Bytes, DateTime RefreshedAtUtc)>
        _cachedTenantUsage = new(StringComparer.Ordinal);
    private long _reservedGlobal;
    private (long Bytes, DateTime RefreshedAtUtc)? _cachedGlobalUsage;
    // Bumped on every ledger mutation; a scan installs its result
    // only when the version it started from is still current.
    private long _version;

    /// <summary>Warning thresholds (percent of configured capacity),
    /// highest crossed wins; 0 = below 80%.</summary>
    public static int WarningLevelFor(double? percentUsed)
    {
        if (percentUsed is not { } percent) return 0;
        return percent >= 100 ? 100
            : percent >= 95 ? 95
            : percent >= 90 ? 90
            : percent >= 80 ? 80
            : 0;
    }

    /// <summary>Percent used (one decimal), or null when the quota
    /// is not configured / not positive.</summary>
    public static double? PercentUsed(long usedBytes, long? quotaBytes)
        => quotaBytes is > 0
            ? Math.Round(usedBytes * 100.0 / quotaBytes.Value, 1)
            : null;

    /// <summary>The platform-health global-quota view, three
    /// distinguishable states (the caller always reports the
    /// configured quota itself alongside these):
    /// - quota null/not positive = NOT CONFIGURED: remaining,
    ///   percent and warning all null;
    /// - quota configured but usage unknown (null) = COULD NOT
    ///   CHECK: remaining, percent and warning all null WHILE the
    ///   reported quota is non-null — that combination, never a
    ///   warning level of 0, is the unknown signal the dashboard
    ///   renders as "could not check";
    /// - both known: remaining (never negative), percent used and
    ///   the 80/90/95/100 warning level.</summary>
    public static (long? RemainingBytes, double? PercentUsed, int? WarningLevel)
        GlobalQuotaHealth(long? usedBytes, long? quotaBytes)
    {
        if (quotaBytes is not > 0 || usedBytes is not { } used)
            return (null, null, null);
        var percent = PercentUsed(used, quotaBytes);
        return (Math.Max(0, quotaBytes.Value - used), percent,
            WarningLevelFor(percent));
    }

    /// <summary>
    /// Checks tenant + global quotas against cached/reconciled
    /// usage (scanning outside the ledger lock only when a value
    /// is unknown or past <see cref="CacheTtl"/>) and, when
    /// admitted, records a reservation for
    /// <paramref name="newBytes"/> (original + variants). The
    /// caller commits the reservation after a successful save and
    /// disposes it either way.
    /// </summary>
    public async Task<(MediaQuotaReservation? Reservation, MediaQuotaRefusal Refusal,
        long TenantUsageBytes, long GlobalUsageBytes)> TryReserveAsync(
        string tenantScope, long newBytes,
        long tenantQuotaBytes, long? globalQuotaBytes,
        Func<Task<long?>> readTenantUsageBytes,
        Func<Task<long?>> readGlobalUsageBytes,
        CancellationToken ct = default)
    {
        // Bounded scan retries: each retry means another upload/
        // delete reconciled the ledger mid-scan. Exhausting them
        // answers UsageUnknown (fail closed), never a guess.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            long versionAtStart;
            bool needTenantScan, needGlobalScan;
            lock (_ledger)
            {
                versionAtStart = _version;
                var now = DateTime.UtcNow;
                needTenantScan = !_cachedTenantUsage.TryGetValue(tenantScope, out var tenant)
                    || now - tenant.RefreshedAtUtc >= CacheTtl;
                needGlobalScan = globalQuotaBytes is > 0
                    && (_cachedGlobalUsage is not { } global
                        || now - global.RefreshedAtUtc >= CacheTtl);
            }

            // Scans run OUTSIDE the lock: a full-tree walk must
            // never stall other tenants' reservations/disposals.
            // A scan that fails OR throws is unknown usage (fail
            // closed) — this method never throws for a storage
            // failure; only caller cancellation propagates.
            long? scannedTenant = null, scannedGlobal = null;
            try
            {
                if (needTenantScan)
                {
                    scannedTenant = await readTenantUsageBytes();
                    if (scannedTenant is null)
                        return (null, MediaQuotaRefusal.UsageUnknown, 0, 0);
                }
                if (needGlobalScan)
                {
                    scannedGlobal = await readGlobalUsageBytes();
                    if (scannedGlobal is null)
                        return (null, MediaQuotaRefusal.UsageUnknown, 0, 0);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return (null, MediaQuotaRefusal.UsageUnknown, 0, 0);
            }

            lock (_ledger)
            {
                // Recheck presence/freshness/version UNDER this
                // second lock (re-review race): between the first
                // check and here another act may have invalidated
                // the cache (partial delete/rollback), committed,
                // released or deleted — including the no-scan
                // window between the two locks, where the entry
                // this attempt counted on can simply be gone.
                // Reading it unconditionally would throw; instead:
                // a scan installs only when the version it started
                // from is still current (a moved ledger holds
                // fresher reconciled numbers a stale snapshot must
                // never overwrite), and whatever is then present
                // and fresh is what this reservation is judged
                // against. Missing/stale either way retries —
                // the next attempt re-scans outside the lock —
                // and exhausting the bounded retries answers
                // UsageUnknown. Never a throw, never a guess.
                var now = DateTime.UtcNow;
                if (_version == versionAtStart)
                {
                    if (needTenantScan && scannedTenant is { } tenantScan)
                        _cachedTenantUsage[tenantScope] = (tenantScan, now);
                    if (needGlobalScan && scannedGlobal is { } globalScan)
                        _cachedGlobalUsage = (globalScan, now);
                }
                if (!_cachedTenantUsage.TryGetValue(tenantScope, out var tenantEntry)
                    || now - tenantEntry.RefreshedAtUtc >= CacheTtl)
                    continue;
                long globalUsage = 0;
                if (globalQuotaBytes is > 0)
                {
                    if (_cachedGlobalUsage is not { } globalEntry
                        || now - globalEntry.RefreshedAtUtc >= CacheTtl)
                        continue;
                    globalUsage = globalEntry.Bytes;
                }

                var tenantUsage = tenantEntry.Bytes;
                var tenantReserved = _reservedByTenant.GetValueOrDefault(tenantScope);
                if (tenantUsage + tenantReserved + newBytes > tenantQuotaBytes)
                    return (null, MediaQuotaRefusal.TenantQuotaExceeded, tenantUsage, 0);

                if (globalQuotaBytes is > 0
                    && globalUsage + _reservedGlobal + newBytes > globalQuotaBytes.Value)
                    return (null, MediaQuotaRefusal.GlobalQuotaExceeded,
                        tenantUsage, globalUsage);

                _reservedByTenant[tenantScope] = tenantReserved + newBytes;
                _reservedGlobal += newBytes;
                _version++;
                return (new MediaQuotaReservation(this, tenantScope, newBytes),
                    MediaQuotaRefusal.None, tenantUsage, globalUsage);
            }
        }
        return (null, MediaQuotaRefusal.UsageUnknown, 0, 0);
    }

    /// <summary>Successful save: the reserved bytes are now on
    /// disk, so they move from reserved into cached usage (when
    /// known) instead of vanishing until the next scan.</summary>
    internal void Commit(string tenantScope, long bytes)
    {
        lock (_ledger)
        {
            ReleaseReservedLocked(tenantScope, bytes);
            if (_cachedTenantUsage.TryGetValue(tenantScope, out var tenant))
                _cachedTenantUsage[tenantScope] =
                    (tenant.Bytes + bytes, tenant.RefreshedAtUtc);
            if (_cachedGlobalUsage is { } global)
                _cachedGlobalUsage = (global.Bytes + bytes, global.RefreshedAtUtc);
            _version++;
        }
    }

    /// <summary>Failed/rolled-back save: the held space simply
    /// releases. Non-blocking — a plain ledger lock, never a
    /// semaphore wait on a disposal path.</summary>
    internal void Release(string tenantScope, long bytes)
    {
        lock (_ledger)
        {
            ReleaseReservedLocked(tenantScope, bytes);
            _version++;
        }
    }

    private void ReleaseReservedLocked(string tenantScope, long bytes)
    {
        var remaining = _reservedByTenant.GetValueOrDefault(tenantScope) - bytes;
        if (remaining <= 0) _reservedByTenant.Remove(tenantScope);
        else _reservedByTenant[tenantScope] = remaining;
        _reservedGlobal = Math.Max(0, _reservedGlobal - bytes);
    }

    /// <summary>An explicit delete removed
    /// <paramref name="bytes"/> (original + variants) from disk:
    /// subtract them from cached usage so the freed space is
    /// admissible immediately, without a re-scan. A subtraction
    /// that would go negative means the cache no longer describes
    /// the disk — invalidate instead of clamping to a guess.</summary>
    public void NotifyDeleted(string tenantScope, long bytes)
    {
        if (bytes <= 0) return;
        lock (_ledger)
        {
            if (_cachedTenantUsage.TryGetValue(tenantScope, out var tenant))
            {
                if (tenant.Bytes >= bytes)
                    _cachedTenantUsage[tenantScope] =
                        (tenant.Bytes - bytes, tenant.RefreshedAtUtc);
                else
                    _cachedTenantUsage.Remove(tenantScope);
            }
            if (_cachedGlobalUsage is { } global)
            {
                if (global.Bytes >= bytes)
                    _cachedGlobalUsage = (global.Bytes - bytes, global.RefreshedAtUtc);
                else
                    _cachedGlobalUsage = null;
            }
            _version++;
        }
    }

    /// <summary>The byte delta of an act is uncertain (partial
    /// rollback/delete): drop the cached values so the next
    /// reservation re-scans outside the lock. Fail-closed —
    /// unknown is re-measured, never guessed.</summary>
    public void Invalidate(string tenantScope)
    {
        lock (_ledger)
        {
            _cachedTenantUsage.Remove(tenantScope);
            _cachedGlobalUsage = null;
            _version++;
        }
    }

    /// <summary>Fresh cached usage for hopeless-case prechecks
    /// (import-url): values are null when unknown/stale, in which
    /// case the caller falls back to its own scan. Never scans.</summary>
    public (long? TenantBytes, long? GlobalBytes) CachedUsageSnapshot(
        string tenantScope)
    {
        lock (_ledger)
        {
            var now = DateTime.UtcNow;
            long? tenant = _cachedTenantUsage.TryGetValue(tenantScope, out var t)
                && now - t.RefreshedAtUtc < CacheTtl ? t.Bytes : null;
            long? global = _cachedGlobalUsage is { } g
                && now - g.RefreshedAtUtc < CacheTtl ? g.Bytes : null;
            return (tenant, global);
        }
    }

    /// <summary>Currently reserved bytes (diagnostics/tests).</summary>
    public (long Global, long ForTenant) ReservedSnapshot(string tenantScope)
    {
        lock (_ledger)
        {
            return (_reservedGlobal, _reservedByTenant.GetValueOrDefault(tenantScope));
        }
    }
}

/// <summary>One admitted quota reservation. Commit exactly once
/// after a successful save (reserved bytes become cached usage);
/// dispose uncommitted after a failure/rollback (bytes release).
/// Both are idempotent and non-blocking.</summary>
public sealed class MediaQuotaReservation : IDisposable
{
    private readonly MediaQuotaCoordinator _coordinator;
    private readonly string _tenantScope;
    private readonly long _bytes;
    private int _settled;

    internal MediaQuotaReservation(
        MediaQuotaCoordinator coordinator, string tenantScope, long bytes)
    {
        _coordinator = coordinator;
        _tenantScope = tenantScope;
        _bytes = bytes;
    }

    public void Commit()
    {
        if (Interlocked.Exchange(ref _settled, 1) == 0)
            _coordinator.Commit(_tenantScope, _bytes);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _settled, 1) == 0)
            _coordinator.Release(_tenantScope, _bytes);
    }
}
