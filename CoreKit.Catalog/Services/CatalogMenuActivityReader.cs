using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// Trusted menu-activity feed read (Business tab unified activity).
/// Explicit tenant predicate on every query; the tenant query filter
/// is bypassed only because the composer has already authorized the
/// owner for exactly this tenant. Never expose to request input
/// directly (the StoreBranchFactsReader posture).
/// </summary>
public sealed class CatalogMenuActivityReader : ICatalogMenuActivityReader
{
    private readonly CatalogDbContext _db;
    public CatalogMenuActivityReader(CatalogDbContext db) => _db = db;

    public async Task<MenuActivityFeedPage> QueryMenuActivityAsync(
        MenuActivityFeedQuery query, CancellationToken ct = default)
    {
        var scoped = _db.MenuActivityEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == query.TenantId);
        if (query.SinceUtc is { } since)
            scoped = scoped.Where(x => x.OccurredAtUtc >= since);
        if (query.BranchId is { } branchId)
            scoped = scoped.Where(x => x.BranchId == null || x.BranchId == branchId);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var needle = query.Search.Trim().ToLower();
            scoped = scoped.Where(x =>
                x.Title.ToLower().Contains(needle)
                || (x.Detail != null && x.Detail.ToLower().Contains(needle))
                || x.ActorName.ToLower().Contains(needle)
                || (x.BranchName != null && x.BranchName.ToLower().Contains(needle)));
        }

        var menuCount = await scoped.CountAsync(
            x => !x.IsDeleted && x.Category != "prices", ct);
        var priceCount = await scoped.CountAsync(
            x => !x.IsDeleted && x.Category == "prices", ct);
        var deletedCount = await scoped.CountAsync(x => x.IsDeleted, ct);

        var filtered = query.Kind switch
        {
            "menu" => scoped.Where(x => !x.IsDeleted && x.Category != "prices"),
            "price" => scoped.Where(x => !x.IsDeleted && x.Category == "prices"),
            "deleted" => scoped.Where(x => x.IsDeleted),
            "shop" => scoped.Where(x => false),
            _ => scoped,
        };
        if (query.CursorOccurredAtUtc is { } cursorAt && query.CursorId is { } cursorId)
            filtered = filtered.Where(x =>
                x.OccurredAtUtc < cursorAt
                || (x.OccurredAtUtc == cursorAt && x.Id.CompareTo(cursorId) < 0));

        var rows = await filtered
            .OrderByDescending(x => x.OccurredAtUtc)
            .ThenByDescending(x => x.Id)
            .Take(Math.Clamp(query.Limit, 1, 200))
            .Select(x => new MenuActivityFeedRow(
                x.Id, x.OccurredAtUtc, x.ActorId, x.ActorName, x.ActorRole,
                x.BranchId, x.BranchName,
                x.IsDeleted ? "deleted" : x.Category == "prices" ? "price" : "menu",
                x.Title, x.Detail, x.OldValue, x.NewValue,
                x.IsLive, x.Risk, x.IsDeleted, x.BatchCount,
                x.TargetKind, x.TargetBranchId, x.TargetQuery))
            .ToListAsync(ct);
        return new MenuActivityFeedPage(rows, menuCount, priceCount, deletedCount);
    }
}
