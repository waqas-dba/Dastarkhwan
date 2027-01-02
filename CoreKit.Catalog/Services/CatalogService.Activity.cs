using System.Globalization;
using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// Structured menu activity ("Changes today", 2027-01-02) + sold-out
/// today-only helpers. Events are staged on the same DbContext as the
/// write they describe, so they commit or roll back WITH it — never a
/// second save, never audit-text parsing, never backfilled.
///
/// Read scope (server-enforced): catalog.manage is the feed permission
/// (cashier/waiter/kitchen templates hold catalog.view only, so they
/// get no feed — 403). A tenant-scope manage holder (owner/manager)
/// sees every branch plus shared changes; a branch-only manage holder
/// sees their assigned branches plus shared changes (BranchId null),
/// which affect their branches too. Unseen excludes own changes.
/// </summary>
public sealed partial class CatalogService
{
    internal const int LargeBulkRiskCount = 20;

    private string? _actorRoleCache;

    private string ActorName =>
        _http.HttpContext?.User.FindFirst("name")?.Value is { Length: > 0 } name
            ? name
            : "Team member";

    /// <summary>Role snapshot for activity rows: the caller's real
    /// tenant role (Owner first), else their branch role for a branch
    /// event, else the honest generic. Resolved once per request.</summary>
    private async Task<string> ActorRoleAsync(Guid tenantId, Guid? branchId, CancellationToken ct)
    {
        if (_actorRoleCache is not null) return _actorRoleCache;
        var role = "Team member";
        if (_access is not null && ActorId is { } actorId && !IsSystemCall)
        {
            try
            {
                var tenantAccess = await _access.GetAccessAsync(
                    actorId, AccessScope.ForTenant(tenantId), ct);
                if (tenantAccess.IsOwner) role = "Owner";
                else if (tenantAccess.Roles.Count > 0) role = tenantAccess.Roles[0];
                else if (branchId is { } bid)
                {
                    var branchAccess = await _access.GetAccessAsync(
                        actorId, AccessScope.ForBranch(bid), ct);
                    if (branchAccess.Roles.Count > 0) role = branchAccess.Roles[0];
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A role lookup failure must never fail the menu write;
                // the generic label stands.
            }
        }
        return _actorRoleCache = role;
    }

    /// <summary>Stages one activity event on the current unit of work.
    /// Callers invoke this beside StageAudit, before the operation's
    /// single save. Risk is computed by the caller via the helpers
    /// below (large jump / Rs 0 / delete / large bulk).</summary>
    private async Task StageActivityAsync(
        Scope scope, string category, string title, string? detail,
        string? oldValue, string? newValue, bool isLive, bool risk,
        Guid? branchId, string? branchName, string targetKind,
        string? targetQuery, CancellationToken ct, int batchCount = 1,
        bool isDeleted = false)
    {
        _db.MenuActivityEvents.Add(new CatalogMenuActivityEvent
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            StoreId = scope.Store.StoreId,
            OccurredAtUtc = UtcNow,
            ActorId = ActorId,
            ActorName = ActorName,
            ActorRole = await ActorRoleAsync(scope.TenantId, branchId, ct),
            BranchId = branchId,
            BranchName = branchName,
            Category = category,
            Title = title.Length <= 300 ? title : title[..300],
            Detail = detail is { Length: > 500 } ? detail[..500] : detail,
            OldValue = oldValue,
            NewValue = newValue,
            IsLive = isLive,
            Risk = risk,
            IsDeleted = isDeleted,
            BatchCount = Math.Max(1, batchCount),
            TargetKind = targetKind,
            TargetBranchId = branchId,
            TargetQuery = targetQuery,
        });
    }

    /// <summary>Money display for activity old/new values.</summary>
    private static string Rs(decimal? value) => value is { } v
        ? "Rs " + v.ToString("#,##0.##", CultureInfo.InvariantCulture)
        : "No price";

    /// <summary>Risk: a price more than 50% away from the price it
    /// replaces (the branch-price confirmation threshold), or Rs 0.</summary>
    private static bool PriceRisk(decimal? oldPrice, decimal? newPrice)
    {
        if (newPrice is 0m) return true;
        if (oldPrice is not { } old || newPrice is not { } next || old <= 0) return false;
        return next > old * 1.5m || next < old * 0.5m;
    }

    // -------------------------------------------------------------------
    // Sold out today only
    // -------------------------------------------------------------------

    /// <summary>Validates a sold-out mode value; returns the error or
    /// null. Unknown modes refuse — never silently treated as legacy.</summary>
    private static string? ValidateSoldOutMode(string? mode)
        => mode is null or CatalogSoldOutModes.Today or CatalogSoldOutModes.UntilTurnedOn
            ? null
            : "Sold out mode must be \"today\" or \"until-turned-on\".";

    /// <summary>The expiry a sold-out write stamps: tomorrow at shop
    /// midnight for "today" mode while turning sold out on; null in
    /// every other shape (available again, or until-turned-on).</summary>
    private async Task<DateTime?> SoldOutExpiryAsync(
        Scope scope, bool isAvailable, string? mode, Guid? branchId, CancellationToken ct)
    {
        if (isAvailable || mode != CatalogSoldOutModes.Today) return null;
        var timezoneId = await ShopTimezoneAsync(scope, branchId, ct);
        return TomorrowShopMidnightUtc(UtcNow, timezoneId);
    }

    private async Task<string?> ShopTimezoneAsync(Scope scope, Guid? branchId, CancellationToken ct)
    {
        if (_branches is null) return null;
        if (branchId is { } bid)
        {
            var branch = await _branches.GetBranchAsync(scope.TenantId, bid, ct);
            if (branch is not null) return branch.Timezone;
        }
        var main = await _branches.GetMainBranchAsync(scope.TenantId, ct);
        return main?.Timezone;
    }

    /// <summary>Tomorrow 00:00 in the shop timezone, as UTC. Falls
    /// back to Asia/Karachi, then UTC — the seasonal-window discipline.</summary>
    internal static DateTime TomorrowShopMidnightUtc(DateTime utcNow, string? timezoneId)
    {
        foreach (var id in new[] { timezoneId, "Asia/Karachi" })
        {
            if (!string.IsNullOrWhiteSpace(id)
                && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
            {
                var localToday = TimeZoneInfo.ConvertTimeFromUtc(
                    DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone).Date;
                var tomorrowLocal = DateTime.SpecifyKind(
                    localToday.AddDays(1), DateTimeKind.Unspecified);
                try { return TimeZoneInfo.ConvertTimeToUtc(tomorrowLocal, zone); }
                catch (ArgumentException)
                {
                    // DST swallows midnight: use the offset at local noon.
                    var offset = zone.GetUtcOffset(tomorrowLocal.AddHours(12));
                    return DateTime.SpecifyKind(tomorrowLocal - offset, DateTimeKind.Utc);
                }
            }
        }
        return DateTime.SpecifyKind(utcNow.Date.AddDays(1), DateTimeKind.Utc);
    }

    /// <summary>Shop-local today as a UTC window [from, to).</summary>
    private async Task<(DateTime FromUtc, DateTime ToUtc)> ShopTodayWindowAsync(
        Scope scope, CancellationToken ct)
    {
        var timezoneId = await ShopTimezoneAsync(scope, branchId: null, ct);
        var to = TomorrowShopMidnightUtc(UtcNow, timezoneId);
        // Yesterday's boundary is today's expiry minus one shop day;
        // recompute from (to - 1 tick) so DST days stay exact.
        var from = TomorrowShopMidnightUtc(to.AddTicks(-1).AddDays(-1), timezoneId);
        return (from, to);
    }

    // -------------------------------------------------------------------
    // Reads
    // -------------------------------------------------------------------

    /// <summary>Feed scope: null branch set = tenant manage (all);
    /// otherwise the assigned branches holding catalog.manage.
    /// Failure = no feed (403).</summary>
    private async Task<(CatalogResult<T>? Failure, Scope? Scope, IReadOnlyList<Guid>? Branches)>
        ResolveActivityScopeAsync<T>(CancellationToken ct)
    {
        // catalog.manage read: standard (non-fresh) check; the branch
        // union in GuardTenantAsync admits branch-only holders, and
        // AuthorizedBranchIdsAsync below narrows them. No menu
        // entitlement leg: looking at what changed is a read (the
        // D-146F reads-stay-open rule), and a no-plan shop's Today
        // simply does not render the card.
        var (failure, scope) = await ResolveScopeAsync<T>(
            CatalogPermissionNames.Manage, fresh: false, ct,
            requireMenuEntitlement: false, branchIds: Array.Empty<Guid>());
        // ResolveScopeAsync with an empty branch set demands tenant
        // manage; branch-only managers must still read their feed, so
        // retry through the any-branch shape when that refused.
        if (failure is not null && _branchGuard is not null && !IsSystemCall
            && failure.Failure?.Code == ForbiddenCode)
        {
            var authorized = await _branchGuard.AuthorizedBranchIdsAsync(
                CatalogPermissionNames.Manage, ct);
            if (authorized is { Count: > 0 })
            {
                (failure, scope) = await ResolveScopeAsync<T>(
                    CatalogPermissionNames.Manage, fresh: false, ct,
                    requireMenuEntitlement: false, branchIds: authorized.ToArray());
                if (failure is null) return (null, scope, authorized);
            }
            return (failure, null, null);
        }
        if (failure is not null) return (failure, null, null);
        if (IsSystemCall || _branchGuard is null) return (null, scope, null);
        var branches = await _branchGuard.AuthorizedBranchIdsAsync(
            CatalogPermissionNames.Manage, ct);
        return (null, scope, branches);
    }

    private IQueryable<CatalogMenuActivityEvent> ScopedActivity(
        Scope scope, IReadOnlyList<Guid>? branches)
    {
        var q = _db.MenuActivityEvents.AsNoTracking()
            .Where(x => x.StoreId == scope.Store.StoreId);
        if (branches is not null)
            q = q.Where(x => x.BranchId == null || branches.Contains(x.BranchId.Value));
        return q;
    }

    private async Task<DateTime?> SeenThroughAsync(Scope scope, CancellationToken ct)
        => ActorId is { } actorId
            ? await _db.MenuActivitySeen.AsNoTracking()
                .Where(x => x.TenantId == scope.TenantId && x.UserId == actorId)
                .Select(x => (DateTime?)x.SeenThroughUtc)
                .FirstOrDefaultAsync(ct)
            : null;

    private CatalogMenuActivityEventDto ToActivityDto(
        CatalogMenuActivityEvent row, DateTime? seenThroughUtc)
    {
        var isMine = ActorId is { } actorId && row.ActorId == actorId;
        return new CatalogMenuActivityEventDto(
            row.Id, row.OccurredAtUtc, row.ActorName, row.ActorRole,
            row.BranchId, row.BranchName, row.Category, row.Title,
            row.Detail, row.OldValue, row.NewValue, row.IsLive, row.Risk,
            row.BatchCount, row.TargetKind, row.TargetBranchId,
            row.TargetQuery, isMine,
            isMine || (seenThroughUtc is { } seen && row.OccurredAtUtc <= seen),
            row.IsDeleted);
    }

    public async Task<CatalogResult<CatalogMenuActivityTodayDto>> GetMenuActivityTodayAsync(
        CancellationToken ct = default)
    {
        var (failure, scope, branches) =
            await ResolveActivityScopeAsync<CatalogMenuActivityTodayDto>(ct);
        if (failure is not null) return failure;
        var (fromUtc, toUtc) = await ShopTodayWindowAsync(scope!, ct);
        var q = ScopedActivity(scope!, branches);
        var items = await q
            .Where(x => x.OccurredAtUtc >= fromUtc && x.OccurredAtUtc < toUtc)
            .OrderByDescending(x => x.Seq)
            .Take(3)
            .ToListAsync(ct);
        var checkCount = await q.CountAsync(
            x => x.Risk && x.OccurredAtUtc >= fromUtc && x.OccurredAtUtc < toUtc, ct);
        var seenThrough = await SeenThroughAsync(scope!, ct);
        var unseenQuery = q.Where(x => ActorId == null || x.ActorId != ActorId);
        if (seenThrough is { } seen)
            unseenQuery = unseenQuery.Where(x => x.OccurredAtUtc > seen);
        var unseenCount = await unseenQuery.CountAsync(ct);
        return CatalogResult<CatalogMenuActivityTodayDto>.Success(
            new CatalogMenuActivityTodayDto(
                items.Select(x => ToActivityDto(x, seenThrough)).ToArray(),
                unseenCount, checkCount));
    }

    public async Task<CatalogResult<CatalogMenuActivityPageDto>> ListMenuActivityAsync(
        string? cursor, string? q, string? kind, CancellationToken ct = default)
    {
        var (failure, scope, branches) =
            await ResolveActivityScopeAsync<CatalogMenuActivityPageDto>(ct);
        if (failure is not null) return failure;
        if (kind is not null and not ("prices" or "sold" or "menu" or "check"))
            return Fail<CatalogMenuActivityPageDto>(
                "catalog.validation", "kind must be prices, sold, menu or check.");
        var query = ScopedActivity(scope!, branches);
        if (kind == "check") query = query.Where(x => x.Risk);
        else if (kind is not null) query = query.Where(x => x.Category == kind);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var needle = q.Trim().ToLower();
            query = query.Where(x =>
                x.Title.ToLower().Contains(needle)
                || (x.Detail != null && x.Detail.ToLower().Contains(needle))
                || x.ActorName.ToLower().Contains(needle)
                || (x.BranchName != null && x.BranchName.ToLower().Contains(needle)));
        }
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!long.TryParse(cursor, out var cursorSeq) || cursorSeq <= 0)
                return Fail<CatalogMenuActivityPageDto>(
                    "catalog.validation", "The cursor is not valid.");
            query = query.Where(x => x.Seq < cursorSeq);
        }
        const int pageSize = 30;
        var rows = await query
            .OrderByDescending(x => x.Seq)
            .Take(pageSize + 1)
            .ToListAsync(ct);
        var seenThrough = await SeenThroughAsync(scope!, ct);
        var page = rows.Take(pageSize).ToArray();
        return CatalogResult<CatalogMenuActivityPageDto>.Success(
            new CatalogMenuActivityPageDto(
                page.Select(x => ToActivityDto(x, seenThrough)).ToArray(),
                rows.Count > pageSize ? page[^1].Seq.ToString(CultureInfo.InvariantCulture) : null));
    }

    public async Task<CatalogResult<bool>> MarkMenuActivitySeenAsync(
        CancellationToken ct = default)
    {
        var (failure, scope, _) = await ResolveActivityScopeAsync<bool>(ct);
        if (failure is not null) return failure;
        if (ActorId is not { } actorId)
            return Fail<bool>(ForbiddenCode, ForbiddenMessage, 403);
        var row = await _db.MenuActivitySeen.FirstOrDefaultAsync(
            x => x.TenantId == scope!.TenantId && x.UserId == actorId, ct);
        if (row is null)
        {
            row = new CatalogMenuActivitySeen
            {
                Id = Guid.NewGuid(), TenantId = scope!.TenantId,
                StoreId = scope.Store.StoreId, UserId = actorId,
            };
            _db.MenuActivitySeen.Add(row);
        }
        row.SeenThroughUtc = UtcNow;
        row.UpdatedAtUtc = UtcNow;
        try
        {
            if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Concurrent first mark-seen won the unique index; the
            // winner's stamp is the same "now" truth.
            _db.ChangeTracker.Clear();
        }
        return CatalogResult<bool>.Success(true);
    }
}
