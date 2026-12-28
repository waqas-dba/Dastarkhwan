using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// CT-05 (D-176): automatic statement generation in the lifecycle
/// sweep. Each pass finds tenants that may owe a statement —
/// an open/closed Live interval (due canonical slices, pending
/// interval finals) or an expired/cancelled latest episode with
/// unstatemented live rows before its end (episode final) — and
/// drives the trusted generator per tenant, bounded per pass.
/// Exactly-once is the generator's own operation-key/period-unique/
/// claim-stamp protocol, so the sweep, the manual generate-due
/// endpoint and a second worker instance can race safely: losers
/// re-derive to the standing statements. Flag-off tenants generate
/// nothing (the generator refuses) — automation never enables
/// charging, and the born-dark flag stays dark until the owner's
/// go-live gates clear. One tenant's failure never stops the pass.
///
/// Fix cycle 1 P2 (cursor): candidates rotate by tenant id past a
/// process-wide cursor instead of always taking the oldest 200
/// intervals, which starved every tenant beyond the first page
/// forever. The cursor is in-memory per process (multi-instance
/// workers each rotate independently; the generator's
/// exactly-once protocol makes overlap safe) and wraps to the
/// start when a pass reaches the end.
/// </summary>
public sealed class CommissionStatementSweepService
{
    private readonly SubscriptionDbContext _db;
    private readonly ICommissionStatementGenerator _generator;
    private readonly TimeProvider _time;

    private static readonly object CursorLock = new();
    private static Guid? _cursor;

    /// <summary>Test seam: reset the rotating cursor.</summary>
    public static void ResetCursorForTests()
    {
        lock (CursorLock) _cursor = null;
    }

    public CommissionStatementSweepService(SubscriptionDbContext db,
        ICommissionStatementGenerator generator, TimeProvider time)
    {
        _db = db;
        _generator = generator;
        _time = time;
    }

    public sealed record SweepResult(
        int TenantsScanned, int StatementsGenerated, int EpisodeFinals,
        int Blocked, int Errors,
        IReadOnlyList<Guid>? TenantIds = null);

    public async Task<SweepResult> RunAsync(int maxTenants = 200,
        CancellationToken ct = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        // Candidate tenants: any Live interval (due slices / pending
        // finals derive inside the generator) — bounded per pass,
        // rotating by tenant id past the cursor so no tenant is
        // starved behind a fixed first page.
        var limit = Math.Clamp(maxTenants, 1, 1000);
        Guid? cursor;
        lock (CursorLock) cursor = _cursor;
        // Ids-only scan (one Guid per Live tenant), then sort and
        // rotate in memory. The sort MUST be Guid.CompareTo, the
        // same order the cursor search below uses: database uuid
        // ordering is a provider detail (PostgreSQL memcmp, SQLite
        // text, translation quirks) that must not define the
        // cursor contract — a list ordered by the database and
        // then searched with CompareTo only rotates correctly
        // while the two orders happen to agree, and a disagreement
        // wraps past tenants and starves them. Sorting in memory
        // makes sort and search agree by construction. The id
        // list is small at the supported scale.
        var allIds = await _db.CommissionEnablements.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.Mode == CommissionEnablementModes.Live)
            .Select(x => x.TenantId)
            .Distinct()
            .ToListAsync(ct);
        allIds.Sort((a, b) => a.CompareTo(b));
        var startIndex = cursor is { } after
            ? allIds.FindIndex(x => x.CompareTo(after) > 0)
            : 0;
        if (startIndex < 0) startIndex = 0;
        var tenantIds = allIds.Skip(startIndex).Take(limit)
            .Concat(allIds.Take(Math.Min(startIndex, Math.Max(0,
                limit - (allIds.Count - startIndex)))))
            .ToList();
        if (tenantIds.Count > 0)
            lock (CursorLock) _cursor = tenantIds[^1];

        var generated = 0;
        var episodeFinals = 0;
        var blocked = 0;
        var errors = 0;
        foreach (var tenantId in tenantIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var episodeEnd = await EpisodeFinalEndAsync(tenantId, now, ct);
                var result = episodeEnd is { } end
                    ? await _generator.GenerateEpisodeFinalAsync(
                        tenantId, end, actorId: null, ct)
                    : await _generator.GenerateDueAsync(tenantId, null, ct);
                generated += result.Generated.Count;
                if (result.Generated.Any(x =>
                        x.Kind == CommissionStatementKinds.EpisodeFinal))
                    episodeFinals++;
                if (result.BlockedReason is not null
                    && result.BlockedReason != "subscription.commission_disabled")
                    blocked++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Per-tenant isolation: the next pass retries; the
                // generator's exactly-once protocol makes retry safe.
                errors++;
                _db.ChangeTracker.Clear();
            }
        }
        return new SweepResult(tenantIds.Count, generated, episodeFinals,
            blocked, errors, tenantIds);
    }

    /// <summary>The episode-final end instant when the tenant's
    /// latest episode has expired/cancelled, no newer episode has
    /// started, and unstatemented live rows (or a watermark behind
    /// the end) remain before that end. Null otherwise — canonical
    /// due generation is then the whole job.</summary>
    private async Task<DateTime?> EpisodeFinalEndAsync(
        Guid tenantId, DateTime now, CancellationToken ct)
    {
        var episodes = await _db.Subscriptions.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.TenantId == tenantId)
            .ToListAsync(ct);
        if (episodes.Count == 0) return null;
        var latest = CommissionStatementCore.LatestEpisode(episodes);
        if (latest is null) return null;
        if (latest.Status is not (SubscriptionStatus.Expired
                or SubscriptionStatus.Cancelled))
            return null;
        var end = latest.CancelledAtUtc
            ?? latest.GraceEndsAtUtc
            ?? latest.CurrentPeriodEndsAtUtc;
        if (end is not { } episodeEnd || episodeEnd > now) return null;
        // A newer episode starting after this end means the shop
        // traded on; canonical slices own the chain again.
        if (episodes.Any(x => x.Id != latest.Id
                && x.StartsAtUtc >= episodeEnd))
            return null;
        var watermark = await _db.CommissionTenantStates.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.TenantId == tenantId)
            .Select(x => x.LastStatementPeriodEndUtc)
            .FirstOrDefaultAsync(ct);
        if (watermark is { } w && w >= episodeEnd) return null;
        var hasRows = await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().AnyAsync(x => x.TenantId == tenantId
                && !x.IsShadow && x.StatementId == null
                && x.CompletedAtUtc < episodeEnd, ct)
            || await _db.CommissionAdjustments.IgnoreQueryFilters()
                .AsNoTracking().AnyAsync(x => x.TenantId == tenantId
                    && !x.IsShadow && x.StatementId == null
                    && x.CreatedAtUtc < episodeEnd, ct);
        // Even with no rows, a watermark behind the end owes the
        // zero-row advance so the chain does not rescan forever;
        // the generator decides that as SkippedZero.
        return hasRows || watermark is not null ? episodeEnd : null;
    }
}
