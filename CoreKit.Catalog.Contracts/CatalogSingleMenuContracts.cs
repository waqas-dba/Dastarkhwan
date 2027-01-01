namespace CoreKit.Catalog.Contracts;

/// <summary>
/// Single-menu facade (Phase 2): the merchant-facing "one menu" read
/// over the legacy multi-menu storage. Legacy menus stay internal —
/// this facade merges every non-archived menu's groups and foods into
/// one list (a food placed on several legacy menus appears ONCE, with
/// every placement named), and publish-all-serving puts every serving
/// menu live atomically. Existing per-menu endpoints remain the
/// internal/legacy surface; nothing here deletes or rewrites them.
/// </summary>
public sealed record CatalogMergedMenuDto(
    IReadOnlyList<CatalogMergedGroupDto> Groups,
    IReadOnlyList<CatalogMergedFoodDto> Foods,
    // Internal legacy menus behind the facade (ids/names/state only,
    // so the UI can say "changes waiting" without exposing menus).
    IReadOnlyList<CatalogMergedLegacyMenuDto> LegacyMenus,
    bool HasUnpublishedChanges,
    bool IsPublished);

/// <summary>One merged group: sections of the same name (case-insensitive)
/// across legacy menus read as one group. ShowFrom/ShowTo are the
/// seasonal window when every same-name section agrees; when they
/// disagree the widest window is reported and WindowsAgree is false —
/// the per-section truth stays on each placement's section.</summary>
public sealed record CatalogMergedGroupDto(
    string Name, int DisplayOrder, bool IsActive,
    DateOnly? ShowFrom, DateOnly? ShowTo, bool WindowsAgree,
    IReadOnlyList<Guid> SectionIds, IReadOnlyList<Guid> MenuIds);

/// <summary>One food, merged across legacy menus: the product once,
/// every placement (menu/section/price/availability) and every branch
/// price/selling override on those placements. Branch overrides are
/// filtered to the caller's authorized branches (D-153), exactly like
/// the per-menu override reads.</summary>
public sealed record CatalogMergedFoodDto(
    CatalogProductDto Product,
    IReadOnlyList<CatalogMergedPlacementDto> Placements,
    IReadOnlyList<CatalogBranchItemOverrideDto> BranchOverrides);

public sealed record CatalogMergedPlacementDto(
    Guid MenuItemId, Guid MenuId, string MenuName,
    Guid? SectionId, string? SectionName,
    int DisplayOrder, decimal? Price, bool IsAvailable,
    bool DineIn, bool Takeaway, bool WhatsAppOrdering, bool Delivery);

public sealed record CatalogMergedLegacyMenuDto(
    Guid MenuId, string Name, bool IsDefault, bool IsPublished,
    bool HasUnpublishedChanges, int PublishedVersion);

/// <summary>Publish-all-serving outcome: every serving menu (the
/// default menu plus every already-published menu) validated first,
/// then published in ONE transaction — all live or none changed.
/// Unchanged menus are skipped without a version bump (order codes
/// stay valid); never-published non-default legacy menus are not
/// serving and are reported skipped, never silently put live.</summary>
public sealed record CatalogPublishAllResultDto(
    IReadOnlyList<CatalogPublishAllMenuResultDto> Menus,
    IReadOnlyList<string> Warnings);

public sealed record CatalogPublishAllMenuResultDto(
    Guid MenuId, string Name, string Outcome, int PublishedVersion);
