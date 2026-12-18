using CoreKit.Catalog.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — atomic menu reorder (P4/QA-04). The builder used to move
/// a section/item with N sequential full-replace PUTs: non-atomic, each
/// bumping the draft revision and auditing, with no reliable rollback when
/// one failed halfway. This operation takes the menu's FULL ordered section
/// ids and per-section ordered item ids, validates they are an exact
/// permutation of the menu's current sections/items, and applies the new
/// order (including moving an item to the section it is listed under) in one
/// save: one TouchMenu revision bump, one audit row. Anything that is not an
/// exact permutation — a missing, extra, duplicated or foreign id — refuses
/// the WHOLE reorder with catalog.validation and changes nothing; a foreign
/// id is indistinguishable from a missing one (no existence oracle).
/// </summary>
public sealed partial class CatalogService
{
    public async Task<CatalogResult<CatalogMenuDetailDto>> ReorderMenuAsync(
        Guid menuId, ReorderCatalogMenuRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDetailDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogMenuDetailDto>("catalog.validation", "The reorder details are required.");
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogMenuDetailDto>(scope!, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        if (await FirstValidationErrorAsync(_reorderMenuValidator, request, ct) is { } error)
            return Fail<CatalogMenuDetailDto>("catalog.validation", error);
        if (CheckStamp<CatalogMenuDetailDto>(request.ConcurrencyStamp, menu!.ConcurrencyStamp) is { } stale)
            return stale;

        var sections = await _db.MenuSections.Where(x => x.MenuId == menu.Id).ToListAsync(ct);
        var items = await _db.MenuItems.Where(x => x.MenuId == menu.Id).ToListAsync(ct);

        CatalogResult<CatalogMenuDetailDto> NotPermutation(string message)
            => Fail<CatalogMenuDetailDto>("catalog.validation", message);

        // Sections: exact permutation of every section on the menu (active or
        // not — the builder orders the whole draft, hidden groups included).
        if (request.SectionIds.Count != sections.Count
            || !request.SectionIds.ToHashSet().SetEquals(sections.Select(x => x.Id)))
            return NotPermutation(
                "The reorder must list every section of this menu exactly once; reload the menu and try again.");

        // Item lists: one entry per section, plus the unsectioned entry when
        // unsectioned items exist (an empty unsectioned entry is also fine).
        var entrySectionIds = request.ItemsBySection.Select(e => e.SectionId).ToHashSet();
        var expectedEntries = request.SectionIds.Select(id => (Guid?)id).ToHashSet();
        if (!expectedEntries.IsSubsetOf(entrySectionIds)
            || entrySectionIds.Any(id => id is not null && !expectedEntries.Contains(id)))
            return NotPermutation(
                "The reorder must list the items of every section of this menu; reload the menu and try again.");
        var listedItemIds = request.ItemsBySection.SelectMany(e => e.ItemIds).ToArray();
        if (listedItemIds.Length != items.Count
            || !listedItemIds.ToHashSet().SetEquals(items.Select(x => x.Id)))
            return NotPermutation(
                "The reorder must list every item of this menu exactly once; reload the menu and try again.");
        if (!entrySectionIds.Contains(null) && items.Any(x => x.SectionId is null))
            return NotPermutation(
                "The reorder must list the unsectioned items of this menu; reload the menu and try again.");

        // FA-BE-02: reorder is a write path like add/update — it must not
        // unsection a grouped food (category-mandatory, owner 2026-12-16).
        // A legacy already-unsectioned item may stay in the null entry and
        // be reordered there; only grouped -> null is refused, with the
        // same message the update path uses.
        var reorderItemsById = items.ToDictionary(x => x.Id);
        foreach (var entry in request.ItemsBySection.Where(e => e.SectionId is null))
            if (entry.ItemIds.Any(id => reorderItemsById[id].SectionId is not null))
                return Fail<CatalogMenuDetailDto>("catalog.validation",
                    "Pick a group for this food, or make a new group.");

        // A move must not land a product twice in one section (the placement
        // duplicate rule the add/update paths enforce).
        var itemsById = items.ToDictionary(x => x.Id);
        foreach (var entry in request.ItemsBySection)
        {
            var productIds = entry.ItemIds.Select(id => itemsById[id].ProductId).ToArray();
            if (productIds.Distinct().Count() != productIds.Length)
                return Fail<CatalogMenuDetailDto>("catalog.duplicate_item",
                    "That reorder would place the same product twice in one section.", 409);
        }

        // BE-15: a reorder that changes nothing (same section order, same
        // item order and placement) is a no-op success — no revision bump,
        // no audit, no false unpublished-changes signal.
        var sectionsById = sections.ToDictionary(x => x.Id);
        var changed = false;
        for (var i = 0; i < request.SectionIds.Count; i++)
            if (sectionsById[request.SectionIds[i]].DisplayOrder != i) changed = true;
        foreach (var entry in request.ItemsBySection)
            for (var i = 0; i < entry.ItemIds.Count; i++)
            {
                var item = itemsById[entry.ItemIds[i]];
                if (item.SectionId != entry.SectionId || item.DisplayOrder != i) changed = true;
            }
        if (!changed)
            return CatalogResult<CatalogMenuDetailDto>.Success(await BuildDetailAsync(menu, ct, scope));

        for (var i = 0; i < request.SectionIds.Count; i++)
        {
            var section = sectionsById[request.SectionIds[i]];
            if (section.DisplayOrder != i)
            {
                section.DisplayOrder = i;
                Touch(section);
            }
        }
        foreach (var entry in request.ItemsBySection)
            for (var i = 0; i < entry.ItemIds.Count; i++)
            {
                var item = itemsById[entry.ItemIds[i]];
                if (item.SectionId != entry.SectionId || item.DisplayOrder != i)
                {
                    item.SectionId = entry.SectionId;
                    item.DisplayOrder = i;
                    Touch(item);
                }
            }
        TouchMenu(menu);
        StageAudit(scope!.Store.StoreId, "catalog.menu_reordered", "menu", menu.Id,
            $"{sections.Count} sections, {items.Count} items");
        try
        {
            if (await TrySaveAsync<CatalogMenuDetailDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // The placement partial-unique backstop fired (a concurrent move
            // won the same section slot): the standard duplicate answer.
            _db.ChangeTracker.Clear();
            return Fail<CatalogMenuDetailDto>("catalog.duplicate_item",
                "That reorder would place the same product twice in one section.", 409);
        }
        return CatalogResult<CatalogMenuDetailDto>.Success(await BuildDetailAsync(menu, ct, scope));
    }
}
