using System.Globalization;
using System.Text;
using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Identity.Contracts;
using CoreKit.Store.Contracts;

namespace Dastarkhwan.Integration.Business;

/// <summary>One unified Business-tab activity row (shop + menu).</summary>
public sealed record BusinessActivityItemDto(
    Guid Id, string Source, DateTime OccurredAtUtc,
    string? ActorName, string? ActorRole,
    Guid? BranchId, string? BranchName, string Category,
    string Title, string? Detail, string? OldValue, string? NewValue,
    bool? IsLive, bool Risk, int BatchCount,
    string TargetKind, Guid? TargetBranchId, string? TargetQuery,
    bool IsMine, bool IsDeleted, string? Operation);

public sealed record BusinessActivityCountsDto(
    int All, int Menu, int Shop, int Price, int Deleted);

public sealed record BusinessActivityPageDto(
    IReadOnlyList<BusinessActivityItemDto> Items, string? NextCursor,
    int TotalCount, BusinessActivityCountsDto Counts,
    string Range, DateTime? SinceUtc, int PageSize);

public sealed record BusinessActivityResult(
    BusinessActivityPageDto? Page, string? ErrorCode, string? ErrorMessage,
    int HttpStatus = 200)
{
    public bool IsSuccess => Page is not null;
}

/// <summary>
/// Business tab "Who changed what" (2027-01-02): one newest-first
/// feed over the structured menu-activity projection (Catalog) and
/// the shop audit (Store, enriched into plain rows by its reader).
/// Whole-business record: OWNER only, fresh-checked server-side —
/// branch managers/cashiers get 403 however the client renders it.
/// Default window is the last 1 month (30 rolling days); "today" is
/// the shop timezone's today (main branch), 7/90 rolling days,
/// "all" unbounded. Cursor pagination merges both sources on
/// (OccurredAtUtc, Id) newest-first; the cursor is opaque.
/// Shop rows have no stored actor name/role or old/new values: the
/// actor is enriched from Identity/Access at read time and stays
/// null when unknown — never faked. Menu rows carry their
/// write-time actor snapshot.
/// </summary>
public sealed class BusinessActivityService
{
    private readonly ICatalogMenuActivityReader _menu;
    private readonly IStoreActivityReader _shop;
    private readonly IAccessService _access;
    private readonly IBranchResolver _branches;
    private readonly IUserContactReader? _contacts;
    private readonly TimeProvider _time;

    public BusinessActivityService(
        ICatalogMenuActivityReader menu, IStoreActivityReader shop,
        IAccessService access, IBranchResolver branches,
        IUserContactReader? contacts = null, TimeProvider? time = null)
    {
        _menu = menu;
        _shop = shop;
        _access = access;
        _branches = branches;
        _contacts = contacts;
        _time = time ?? TimeProvider.System;
    }

    public async Task<BusinessActivityResult> GetAsync(
        Guid tenantId, Guid actorId,
        string? cursor, string? q, string? kind, Guid? branchId,
        string? range, int? pageSize, CancellationToken ct = default)
    {
        kind = string.IsNullOrWhiteSpace(kind) ? "all" : kind.Trim().ToLowerInvariant();
        if (kind is not ("all" or "menu" or "shop" or "price" or "deleted"))
            return Fail("store.validation", "kind must be all, menu, shop, price or deleted.", 400);
        range = string.IsNullOrWhiteSpace(range) ? "30" : range.Trim().ToLowerInvariant();
        if (range is not ("today" or "7" or "30" or "90" or "all"))
            return Fail("store.validation", "range must be today, 7, 30, 90 or all.", 400);
        var size = pageSize ?? 20;
        if (size is not (10 or 20 or 50))
            return Fail("store.validation", "pageSize must be 10, 20 or 50.", 400);
        if (!TryParseCursor(cursor, out var cursorAt, out var cursorId))
            return Fail("store.validation", "The cursor is not valid.", 400);

        // Owner only, fresh: a revoked owner loses the feed at once.
        var access = await _access.GetFreshAccessAsync(
            actorId, AccessScope.ForTenant(tenantId), ct);
        if (!access.IsMember || !access.IsOwner)
            return Fail("store.forbidden",
                "Business activity is owner-only. Ask the owner.", 403);

        var branches = await _branches.ListBranchesAsync(tenantId, ct);
        if (branchId is { } wanted && branches.All(b => b.BranchId != wanted))
            return Fail("store.not_found", "The branch was not found.", 404);

        var now = _time.GetUtcNow().UtcDateTime;
        DateTime? since = range switch
        {
            "all" => null,
            "today" => ShopTodayStartUtc(branches, now),
            "7" => now.AddDays(-7),
            "90" => now.AddDays(-90),
            _ => now.AddDays(-30),
        };

        var limit = size + 1;
        var menuPage = await _menu.QueryMenuActivityAsync(new MenuActivityFeedQuery(
            tenantId, since, branchId, q, kind, cursorAt, cursorId, limit), ct);
        var shopPage = await _shop.QueryStoreActivityAsync(new StoreActivityFeedQuery(
            tenantId, since, branchId, q, kind, cursorAt, cursorId, limit), ct);

        var merged = menuPage.Rows.Select(r => (Row: (object)r, r.OccurredAtUtc, r.Id))
            .Concat(shopPage.Rows.Select(r => (Row: (object)r, r.OccurredAtUtc, r.Id)))
            .OrderByDescending(x => x.OccurredAtUtc)
            .ThenByDescending(x => x.Id)
            .ToArray();
        var taken = merged.Take(size).ToArray();
        var nextCursor = merged.Length > size && taken.Length > 0
            ? EncodeCursor(taken[^1].OccurredAtUtc, taken[^1].Id)
            : null;

        var items = new List<BusinessActivityItemDto>(taken.Length);
        var shopActors = taken.Select(x => x.Row)
            .OfType<StoreActivityFeedRow>()
            .Where(r => r.ActorId is not null)
            .Select(r => r.ActorId!.Value).Distinct().ToArray();
        var actorNames = await ActorNamesAsync(shopActors, ct);
        var actorRoles = await ActorRolesAsync(tenantId, shopActors, ct);

        foreach (var entry in taken)
        {
            switch (entry.Row)
            {
                case MenuActivityFeedRow r:
                    items.Add(new BusinessActivityItemDto(
                        r.Id, "menu", r.OccurredAtUtc, r.ActorName, r.ActorRole,
                        r.BranchId, r.BranchName, r.Category, r.Title, r.Detail,
                        r.OldValue, r.NewValue, r.IsLive, r.Risk, r.BatchCount,
                        r.TargetKind, r.TargetBranchId, r.TargetQuery,
                        r.ActorId == actorId, r.IsDeleted, null));
                    break;
                case StoreActivityFeedRow r:
                    items.Add(new BusinessActivityItemDto(
                        r.Id, "shop", r.OccurredAtUtc,
                        r.ActorId is { } aid ? actorNames.GetValueOrDefault(aid) : null,
                        r.ActorId is { } rid ? actorRoles.GetValueOrDefault(rid) : null,
                        r.BranchId, r.BranchName, r.Category, r.Title, r.Detail,
                        null, null, r.IsLive, r.Risk, 1,
                        r.TargetKind, r.TargetBranchId, r.TargetQuery,
                        r.ActorId == actorId, r.IsDeleted, r.Operation));
                    break;
            }
        }

        var counts = new BusinessActivityCountsDto(
            menuPage.MenuCount + menuPage.PriceCount + menuPage.DeletedCount
                + shopPage.ShopCount + shopPage.DeletedCount,
            menuPage.MenuCount, shopPage.ShopCount, menuPage.PriceCount,
            menuPage.DeletedCount + shopPage.DeletedCount);
        var total = kind switch
        {
            "menu" => counts.Menu,
            "shop" => counts.Shop,
            "price" => counts.Price,
            "deleted" => counts.Deleted,
            _ => counts.All,
        };
        return new BusinessActivityResult(
            new BusinessActivityPageDto(items, nextCursor, total, counts, range, since, size),
            null, null);
    }

    private async Task<IReadOnlyDictionary<Guid, string>> ActorNamesAsync(
        Guid[] actorIds, CancellationToken ct)
    {
        if (_contacts is null || actorIds.Length == 0)
            return new Dictionary<Guid, string>();
        try
        {
            var contacts = await _contacts.GetContactsAsync(actorIds, ct);
            return contacts
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Value.DisplayName))
                .ToDictionary(kv => kv.Key, kv => kv.Value.DisplayName!);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Enrichment failure leaves the name null, never faked,
            // and never fails the feed.
            return new Dictionary<Guid, string>();
        }
    }

    private async Task<IReadOnlyDictionary<Guid, string>> ActorRolesAsync(
        Guid tenantId, Guid[] actorIds, CancellationToken ct)
    {
        var roles = new Dictionary<Guid, string>();
        foreach (var actorId in actorIds)
        {
            try
            {
                var access = await _access.GetAccessAsync(
                    actorId, AccessScope.ForTenant(tenantId), ct);
                if (access.IsOwner) roles[actorId] = "Owner";
                else if (access.Roles.Count > 0) roles[actorId] = access.Roles[0];
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Role stays null for this row.
            }
        }
        return roles;
    }

    private static DateTime ShopTodayStartUtc(
        IReadOnlyList<StoreBranchSummary> branches, DateTime nowUtc)
    {
        var timezoneId = branches.FirstOrDefault(b => b.IsMain)?.Timezone
            ?? branches.FirstOrDefault()?.Timezone ?? "Asia/Karachi";
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(timezoneId); }
        catch (Exception) { zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi"); }
        var local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
        var midnight = new DateTime(local.Year, local.Month, local.Day, 0, 0, 0,
            DateTimeKind.Unspecified);
        // DST-swallowed midnight: step to the first valid instant.
        while (zone.IsInvalidTime(midnight)) midnight = midnight.AddMinutes(30);
        return TimeZoneInfo.ConvertTimeToUtc(midnight, zone);
    }

    private static string EncodeCursor(DateTime occurredAtUtc, Guid id)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(
            occurredAtUtc.Ticks.ToString(CultureInfo.InvariantCulture)
            + ":" + id.ToString("N")))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryParseCursor(
        string? cursor, out DateTime? occurredAtUtc, out Guid? id)
    {
        occurredAtUtc = null;
        id = null;
        if (string.IsNullOrWhiteSpace(cursor)) return true;
        try
        {
            var text = cursor.Trim().Replace('-', '+').Replace('_', '/');
            text = text.PadRight(text.Length + (4 - text.Length % 4) % 4, '=');
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(text));
            var parts = decoded.Split(':');
            if (parts.Length != 2
                || !long.TryParse(parts[0], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var ticks)
                || ticks <= 0 || ticks > DateTime.MaxValue.Ticks
                || !Guid.TryParseExact(parts[1], "N", out var guid))
                return false;
            occurredAtUtc = new DateTime(ticks, DateTimeKind.Utc);
            id = guid;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static BusinessActivityResult Fail(string code, string message, int status)
        => new(null, code, message, status);
}
