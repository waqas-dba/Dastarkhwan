using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — menu summary (OB-02). The explicit-tenant, read-only
/// readiness read over the store's DEFAULT menu: existence, publication,
/// unpublished changes, sellable published items in active named sections,
/// draft publish-problem codes, and the shadowing warning. It never
/// lazy-creates the default menu (absence is the answer onboarding needs,
/// not a row to repair), never writes, and reuses the publish composition
/// and serving-warning machinery verbatim so summary and publish-check
/// cannot disagree.
/// </summary>
public sealed partial class CatalogService
{
    public async Task<CatalogMenuSummaryDto> GetMenuSummaryAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        // Explicit-tenant system read (the resolver posture): the caller's
        // token may carry no tenant claim yet — resume before switch-tenant
        // must still answer truthfully — so every query names the tenant
        // (validated upstream against the caller's memberships) and opts
        // out of the ambient tenant filter. RLS system scope wraps the
        // whole read for the same reason.
        using var _ = _rls?.EnterSystem();
        var store = _stores is null ? null : await _stores.GetStoreByTenantAsync(tenantId, ct);
        if (store is null) return CatalogMenuSummaryDto.None;
        var menu = await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.StoreId == store.StoreId && x.IsDefault)
            .FirstOrDefaultAsync(ct);
        if (menu is null) return CatalogMenuSummaryDto.None;
        var scope = new Scope(tenantId, store);

        // Publication facts mirror ToDto's BE-07 honesty: a missing,
        // corrupt or foreign snapshot reads not-published with unpublished
        // changes (republish is the repair), never healthy-looking.
        var isPublished = false;
        var hasUnpublished = false;
        CatalogPublishedContent? liveContent = null;
        if (menu.PublishedSnapshotId is { } snapshotId)
        {
            var snapshot = await _db.PublishedMenus.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == snapshotId
                    && x.TenantId == tenantId && x.StoreId == store.StoreId, ct);
            var content = snapshot is null
                ? null
                : CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
            if (snapshot is not null && snapshot.MenuId == menu.Id && content is not null
                && content.SourceDraftVersion == snapshot.SourceDraftVersion)
            {
                liveContent = content;
                isPublished = menu.Status != CatalogMenuStatus.Archived;
                hasUnpublished = isPublished && snapshot.SourceDraftVersion != menu.Version;
            }
            else
            {
                hasUnpublished = true;
            }
        }

        // Sellable published: available, offered on a channel, in an active
        // NAMED section (snapshot sections are active by construction;
        // unsectioned items never count — category-mandatory), and the
        // product still exists and is active (a deleted/deactivated food
        // stops selling from the live menu immediately). A deal also needs
        // every component still active, the live Finished rule.
        var sellablePublished = 0;
        if (isPublished && liveContent is not null)
        {
            // Seasonal groups outside their window sell nothing today
            // (shop timezone = main branch's, Karachi default).
            var shopToday = CatalogSeasonalWindow.ShopToday(UtcNow,
                _branches is null ? null
                    : (await _branches.GetMainBranchAsync(tenantId, ct))?.Timezone);
            var sectionItems = liveContent.Sections
                .Where(s => !string.IsNullOrWhiteSpace(s.Name)
                    && CatalogSeasonalWindow.ShowsOn(s, shopToday))
                .SelectMany(s => s.Items)
                .Where(i => CatalogSoldOut.Effective(i, UtcNow)
                    && (i.DineIn || i.Takeaway || i.WhatsAppOrdering || i.Delivery))
                .ToArray();
            if (sectionItems.Length > 0)
            {
                var productIds = sectionItems.Select(i => i.ProductId)
                    .Concat(sectionItems.Where(i => i.IsDeal)
                        .SelectMany(i => i.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                        .Select(c => c.ProductId))
                    .Distinct().ToArray();
                var activeProductIds = (await _db.Products.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => productIds.Contains(x.Id) && x.StoreId == store.StoreId && x.IsActive)
                    .Select(x => x.Id).ToListAsync(ct)).ToHashSet();
                sellablePublished = sectionItems.Count(i => activeProductIds.Contains(i.ProductId)
                    && (!i.IsDeal || (i.Components is { Count: > 0 } components
                        && components.All(c => activeProductIds.Contains(c.ProductId)))));
            }
        }

        var hasActiveSection = await _db.MenuSections.AsNoTracking()
            .AnyAsync(x => x.MenuId == menu.Id && x.IsActive
                && x.Name.Trim() != "", ct);

        // Draft problem codes from the exact publish composition
        // (publish-check consistency by construction). An archived menu
        // cannot publish; its draft problems are not onboarding's concern.
        IReadOnlyList<string> draftProblemCodes = Array.Empty<string>();
        if (menu.Status != CatalogMenuStatus.Archived)
        {
            var composed = await ComposeForPublishAsync(scope, menu, ct);
            draftProblemCodes = composed.Problems
                .Select(p => p.Code).Distinct(StringComparer.Ordinal).ToArray();
        }

        var servingWarning = isPublished
            ? await ServingWarningForReadAsync(scope, menu, ct)
            : null;

        return new CatalogMenuSummaryDto(
            true, menu.Id, isPublished, menu.PublishedVersion, hasUnpublished,
            sellablePublished, hasActiveSection, draftProblemCodes, servingWarning);
    }
}
