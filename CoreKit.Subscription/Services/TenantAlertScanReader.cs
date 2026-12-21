using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Trusted scan over the tenant alert inbox for Notifications
/// fan-out. Cross-tenant — the dispatch worker calls under RLS
/// system scope; identity and kind only, no money facts travel.
/// Cursor order is PostgreSQL uuid order (memcmp), i.e. canonical
/// "N"-string ordinal order: the EF comparison/ordering below
/// evaluates in uuid order on PostgreSQL (equivalent text order on
/// SQLite), and the Notifications fan-out compares cursor edges in
/// "N" ordinal terms — never Guid.CompareTo, whose ordering is a
/// runtime detail that must not define the cursor contract.
/// </summary>
public sealed class TenantAlertScanReader : ITenantAlertScanReader
{
    private readonly SubscriptionDbContext _db;

    public TenantAlertScanReader(SubscriptionDbContext db) => _db = db;

    public async Task<IReadOnlyList<TenantAlertScanDto>> ListSinceAsync(
        DateTime afterCreatedAtUtc, Guid afterId, int batch, CancellationToken ct = default)
    {
        var rows = await _db.TenantAlerts.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.CreatedAtUtc > afterCreatedAtUtc
                || (x.CreatedAtUtc == afterCreatedAtUtc && x.Id.CompareTo(afterId) > 0))
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(Math.Clamp(batch, 1, 1000))
            .ToListAsync(ct);
        return rows.Select(x => new TenantAlertScanDto(
            x.Id, x.TenantId, x.Kind, x.CreatedAtUtc)).ToArray();
    }

    public async Task<(DateTime CreatedAtUtc, Guid Id)?> GetLatestCursorAsync(
        CancellationToken ct = default)
    {
        var latest = await _db.TenantAlerts.IgnoreQueryFilters().AsNoTracking()
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Select(x => new { x.CreatedAtUtc, x.Id })
            .FirstOrDefaultAsync(ct);
        return latest is null ? null : (latest.CreatedAtUtc, latest.Id);
    }
}
