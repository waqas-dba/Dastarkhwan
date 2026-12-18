namespace CoreKit.Catalog.Contracts;

/// <summary>
/// The default menu's readiness facts in one read (OB-02), composed inside
/// Catalog: whether the default menu exists at all (absence is a fact,
/// never repaired by this read — no lazy creation), whether it is live,
/// its published version, whether the draft has unpublished changes, how
/// many published items customers can actually order from an active named
/// section (unsectioned-only published items do NOT count toward
/// first-menu readiness — category-mandatory), the draft's publish-problem
/// codes (the same composition publish-check answers), and the shadowing
/// warning when another published menu is what customers mainly see.
/// DraftProblemCodes are codes only; messages stay on publish-check.
/// </summary>
public sealed record CatalogMenuSummaryDto(
    bool HasMenu,
    Guid? MenuId,
    bool IsPublished,
    int PublishedVersion,
    bool HasUnpublishedChanges,
    int SellablePublishedItemCount,
    bool HasActiveSection,
    IReadOnlyList<string> DraftProblemCodes,
    string? ServingWarning)
{
    /// <summary>The no-menu answer (also the no-store answer: a tenant
    /// without a store has no menu, indistinguishably).</summary>
    public static CatalogMenuSummaryDto None { get; } = new(
        false, null, false, 0, false, 0, false, Array.Empty<string>(), null);
}

/// <summary>
/// Server-side menu-summary read for other modules (OB-02), on the
/// resolver terms: explicit tenant from server-side association (a
/// validated membership), trusted callers only, missing store/menu
/// answers <see cref="CatalogMenuSummaryDto.None"/> — never an error,
/// never a created row. Read-only and uncached: publishing flips the
/// very next read.
/// </summary>
public interface ICatalogMenuSummaryReader
{
    Task<CatalogMenuSummaryDto> GetMenuSummaryAsync(
        Guid tenantId, CancellationToken ct = default);
}
