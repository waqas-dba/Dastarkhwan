namespace CoreKit.Catalog.Contracts;

/// <summary>
/// Structured menu activity ("Changes today", 2027-01-02): one row per
/// relevant catalog write, written in the SAME transaction as the write
/// (never parsed from audit text, never backfilled from old audit rows).
/// Category is one of "prices" | "sold" | "menu" (the drawer filters;
/// "check" is not a category — it selects Risk rows). Title/Detail are
/// plain words with name snapshots, so a deleted food stays readable.
/// OldValue/NewValue are display strings ("Rs 800", "Sold here",
/// "Sold out today") or null when a leg does not exist. IsLive says
/// customers see it now (branch exceptions and a menu put live) vs a
/// draft change waiting for Put live. TargetKind is one of
/// "prices" | "foods" | "menu"; TargetBranchId/TargetQuery let the
/// client open the exact Prices/Foods/Menu surface. BatchCount is the
/// grouped count for bulk/copy/reset rows (1 for a single change).
/// </summary>
public sealed record CatalogMenuActivityEventDto(
    Guid Id, DateTime OccurredAtUtc, string ActorName, string ActorRole,
    Guid? BranchId, string? BranchName, string Category,
    string Title, string? Detail, string? OldValue, string? NewValue,
    bool IsLive, bool Risk, int BatchCount,
    string TargetKind, Guid? TargetBranchId, string? TargetQuery,
    bool IsMine, bool IsSeen,
    // Structured deleted/removed flag, appended (Business activity).
    bool IsDeleted = false);

/// <summary>Today strip: latest 3 grouped rows for today in the shop
/// timezone, the unseen count (other people's changes only, all time
/// since last seen), and today's risk ("Check") count in caller scope.</summary>
public sealed record CatalogMenuActivityTodayDto(
    IReadOnlyList<CatalogMenuActivityEventDto> Items, int UnseenCount, int CheckCount);

/// <summary>Drawer page: newest first, cursor is the opaque
/// NextCursor of the previous page, NextCursor null at the end.</summary>
public sealed record CatalogMenuActivityPageDto(
    IReadOnlyList<CatalogMenuActivityEventDto> Items, string? NextCursor);

/// <summary>Sold-out mode values for the sold-out writes
/// (UpdateCatalogMenuItemRequest.SoldOutMode,
/// SetCatalogBranchOverrideRequest.SoldOutMode,
/// BulkAvailabilityRequest.SoldOutMode): "today" = back tomorrow
/// morning (shop timezone) by itself, read-time expiry, no job;
/// "until-turned-on" (or null, the legacy shape) = until staff turn
/// it back on. The mode only applies when turning sold out ON
/// (IsAvailable=false); turning back on clears any expiry.</summary>
public static class CatalogSoldOutModes
{
    public const string Today = "today";
    public const string UntilTurnedOn = "until-turned-on";
}

/// <summary>
/// Trusted menu-activity feed read for the Business tab's unified
/// shop+menu activity (2027-01-02). Explicit tenant, server callers
/// only — the composer authorizes the owner first; this port never
/// answers a request directly. Kind is the Business filter vocabulary
/// ("all" | "menu" | "price" | "deleted"; "shop" rows live in Store).
/// BranchId narrows to that branch PLUS shared (BranchId null) menu
/// changes, which affect every branch. Cursor is the unified feed's
/// (OccurredAtUtc, Id) position; rows answer newest first strictly
/// after it. Counts respect window/branch/search but not kind/cursor,
/// so filter chips stay stable while paging.
/// </summary>
public sealed record MenuActivityFeedQuery(
    Guid TenantId, DateTime? SinceUtc, Guid? BranchId, string? Search,
    string Kind, DateTime? CursorOccurredAtUtc, Guid? CursorId, int Limit);

public sealed record MenuActivityFeedRow(
    Guid Id, DateTime OccurredAtUtc, Guid? ActorId,
    string ActorName, string ActorRole,
    Guid? BranchId, string? BranchName, string Category,
    string Title, string? Detail, string? OldValue, string? NewValue,
    bool IsLive, bool Risk, bool IsDeleted, int BatchCount,
    string TargetKind, Guid? TargetBranchId, string? TargetQuery);

public sealed record MenuActivityFeedPage(
    IReadOnlyList<MenuActivityFeedRow> Rows,
    int MenuCount, int PriceCount, int DeletedCount);

public interface ICatalogMenuActivityReader
{
    Task<MenuActivityFeedPage> QueryMenuActivityAsync(
        MenuActivityFeedQuery query, CancellationToken ct = default);
}
