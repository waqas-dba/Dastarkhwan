using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — copy/duplicate (B-23) and permanent delete (B-25(a),
/// D-128; order-history rule reversed by the owner 2026-12-16).
/// Copy is a deep copy under a new identity EXCEPT add-on groups, which
/// are SHARED since reusable groups (2026-12-16): the copy is assigned
/// the same store-level groups, so a later group edit changes both
/// foods — that is the point of a reusable group. Copies start
/// safe: a copied product is INACTIVE and a copied menu is an unpublished
/// DRAFT (never the default), so nothing a copy carries can go live without
/// the merchant's own activate/publish step.
/// </summary>
public sealed partial class CatalogService
{
    private const string CopySuffix = " (Copy)";

    /// <summary>The copy's name: the source name plus the suffix, truncated so
    /// the result always fits the 160-character name columns.</summary>
    private static string CopyName(string name)
        => name.Length + CopySuffix.Length <= 160
            ? name + CopySuffix
            : name[..(160 - CopySuffix.Length)] + CopySuffix;

    // ---------------------------------------------------------------------------
    // Product copy (B-23)
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogProductDetailDto>> CopyProductAsync(
        Guid productId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogProductDetailDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        // Assign/delete race lock: the copy inherits the source
        // picture URL, so source read + copy save hold the media
        // lock the delete scan runs under.
        await using var mediaLock = await AcquireMediaLockAsync(scope!.TenantId, ct);
        var source = await ProductRowAsync(scope!, productId, ct);
        if (source is null)
            return Fail<CatalogProductDetailDto>("catalog.not_found", "Product was not found.", 404);
        // catalog.deals: copying a deal creates a NEW deal.
        if (source.IsDeal
            && await EnsureDealsEntitlementAsync<CatalogProductDetailDto>(ct) is { } dealsDenied)
            return dealsDenied;

        var variants = await _db.ProductVariants.AsNoTracking()
            .Where(x => x.ProductId == productId)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id).ToListAsync(ct);
        var groupAssignments = await _db.ProductModifierGroups.AsNoTracking()
            .Where(x => x.ProductId == productId)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.GroupId)
            .ToListAsync(ct);
        var assignedGroupIds = groupAssignments.Select(x => x.GroupId).ToHashSet();
        // Legacy origin groups with no assignment row ride the copy too.
        var legacyGroupIds = await _db.ModifierGroups.AsNoTracking()
            .Where(x => x.ProductId == productId)
            .Select(x => new { x.Id, x.DisplayOrder }).ToListAsync(ct);
        // The product's placements ride the copy ("branch assignments" in the
        // B-23 spec are the placements' per-branch overrides): each placement
        // is recreated for the copy on the same menu/section with the same
        // price, descriptions, availability and channel legs, and its branch
        // overrides are recreated against the NEW placement. Placements on
        // archived menus are skipped — an archived menu accepts no edits —
        // and so are legacy UNSECTIONED placements (below): the guard only
        // proves SOME grouped placement exists, so a mixed-placement food
        // must not recreate its ungrouped placements for the copy.
        var placements = await _db.MenuItems.AsNoTracking()
            .Where(x => x.ProductId == productId)
            .Include(x => x.BranchOverrides).ToListAsync(ct);
        var placementMenuIds = placements.Select(x => x.MenuId).Distinct().ToArray();
        var placementMenus = await _db.Menus
            .Where(x => placementMenuIds.Contains(x.Id)).ToListAsync(ct);
        var editableMenus = placementMenus
            .Where(x => x.Status != CatalogMenuStatus.Archived)
            .ToDictionary(x => x.Id);
        // Owner rule 2026-12-16 (F-01): a copy is a new food, so it must
        // land in a group like any other create. A source with no grouped
        // placement on an editable menu (legacy unsectioned/unplaced, or
        // grouped only on an archived menu) is refused until it is put in
        // a group — the copy never mints a new uncategorised food. The
        // source itself stays editable exactly as before.
        if (!placements.Any(x => x.SectionId is not null && editableMenus.ContainsKey(x.MenuId)))
            return Fail<CatalogProductDetailDto>("catalog.validation",
                "Put this food in a group first, then copy it.");

        var copy = new CatalogProduct
        {
            Id = Guid.NewGuid(), TenantId = scope!.TenantId, StoreId = scope.Store.StoreId,
            Name = CopyName(source.Name), Description = source.Description, ImageUrl = source.ImageUrl, PrepNotes = source.PrepNotes,
            BasePrice = source.BasePrice, Currency = source.Currency,
            // The discount is part of the product profile and copies with
            // it; the copy still starts inactive, so it cannot go live
            // discounted without the merchant's activation.
            DiscountEnabled = source.DiscountEnabled, DiscountType = source.DiscountType,
            DiscountValue = source.DiscountValue,
            // Deal (2026-12-15): the copy is a deal with the same
            // composition (same component products) when the source is.
            IsDeal = source.IsDeal,
            // The copy starts INACTIVE (B-23 design default) even when the
            // source is live: activation is the merchant's explicit step.
            IsActive = false,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.Products.Add(copy);
        if (source.IsDeal)
        {
            var components = await _db.DealComponents.AsNoTracking()
                .Where(x => x.DealProductId == productId)
                .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id).ToListAsync(ct);
            foreach (var component in components)
                _db.DealComponents.Add(new CatalogDealComponent
                {
                    Id = Guid.NewGuid(), DealProductId = copy.Id,
                    ComponentProductId = component.ComponentProductId,
                    Quantity = component.Quantity, DisplayOrder = component.DisplayOrder,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
        }
        // A deal has no sizes and no add-on groups (review M-5): copying
        // a deal that still carries legacy variants/groups must not mint
        // a second deal in that forbidden state — composition (above)
        // and placements (below) are the deal copy.
        if (!source.IsDeal)
        {
            foreach (var variant in variants)
                _db.ProductVariants.Add(new CatalogProductVariant
                {
                    Id = Guid.NewGuid(), ProductId = copy.Id, Name = variant.Name, Price = variant.Price,
                    DisplayOrder = variant.DisplayOrder, IsActive = variant.IsActive,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
            // Shared groups: assign the SAME groups to the copy (same
            // per-food order), never deep-copy them.
            foreach (var assignment in groupAssignments)
                _db.ProductModifierGroups.Add(new CatalogProductModifierGroup
                {
                    Id = Guid.NewGuid(), ProductId = copy.Id, GroupId = assignment.GroupId,
                    DisplayOrder = assignment.DisplayOrder,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
            foreach (var legacy in legacyGroupIds.Where(x => !assignedGroupIds.Contains(x.Id)))
                _db.ProductModifierGroups.Add(new CatalogProductModifierGroup
                {
                    Id = Guid.NewGuid(), ProductId = copy.Id, GroupId = legacy.Id,
                    DisplayOrder = legacy.DisplayOrder,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
        }
        foreach (var placement in placements)
        {
            if (!editableMenus.TryGetValue(placement.MenuId, out var menu)) continue;
            // Category-mandatory (F-01): never recreate a placement with
            // no group. The source's legacy unsectioned placement stays
            // exactly as it is; only the copy is kept grouped-only.
            if (placement.SectionId is null) continue;
            var itemCopy = new CatalogMenuItem
            {
                Id = Guid.NewGuid(), MenuId = placement.MenuId, SectionId = placement.SectionId,
                ProductId = copy.Id, DisplayOrder = placement.DisplayOrder, IsAvailable = placement.IsAvailable,
                Price = placement.Price, Description = placement.Description,
                SoldOutUntilUtc = placement.SoldOutUntilUtc,
                DineIn = placement.DineIn, Takeaway = placement.Takeaway,
                WhatsAppOrdering = placement.WhatsAppOrdering, Delivery = placement.Delivery,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.MenuItems.Add(itemCopy);
            foreach (var branchOverride in placement.BranchOverrides)
                _db.BranchItemOverrides.Add(new CatalogBranchItemOverride
                {
                    Id = Guid.NewGuid(), MenuItemId = itemCopy.Id, BranchId = branchOverride.BranchId,
                    Price = branchOverride.Price, IsAvailable = branchOverride.IsAvailable,
                    SoldOutUntilUtc = branchOverride.SoldOutUntilUtc,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
            // A new placement changes what the menu's next publish produces.
            TouchMenu(menu);
        }
        StageAudit(scope.Store.StoreId, "catalog.product_copied", "product", copy.Id,
            $"copied from {source.Id:N}");
        await StageActivityAsync(scope, "menu",
            copy.IsDeal ? $"Deal added: {copy.Name}" : $"Food added: {copy.Name}",
            $"Copied from {source.Name}", null, Rs(copy.BasePrice), isLive: false,
            risk: copy.BasePrice is 0m, branchId: null, branchName: null,
            targetKind: "foods", targetQuery: copy.Name, ct);
        if (await TrySaveAsync<CatalogProductDetailDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Catalog product {ProductId} copied to {CopyId} in store {StoreId}.",
            source.Id, copy.Id, scope.Store.StoreId);
        return CatalogResult<CatalogProductDetailDto>.Success(
            await BuildProductDetailAsync(copy, ct));
    }

    // ---------------------------------------------------------------------------
    // Menu copy (B-23)
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogMenuDetailDto>> CopyMenuAsync(
        Guid menuId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDetailDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var source = await MenuRowAsync(scope!, menuId, ct);
        if (source is null)
            return Fail<CatalogMenuDetailDto>("catalog.not_found", "Menu was not found.", 404);
        if (source.Status == CatalogMenuStatus.Archived)
            return Fail<CatalogMenuDetailDto>("catalog.menu_archived",
                "An archived menu cannot be copied.", 409);
        await EnsureDefaultMenuAsync(scope, ct);

        var sections = await _db.MenuSections.AsNoTracking()
            .Where(x => x.MenuId == menuId)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id).ToListAsync(ct);
        var items = await _db.MenuItems.AsNoTracking()
            .Where(x => x.MenuId == menuId)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id)
            .Include(x => x.BranchOverrides).ToListAsync(ct);
        var branchIds = await MenuBranchIdsAsync(menuId, ct);

        var copy = new CatalogMenu
        {
            Id = Guid.NewGuid(), TenantId = scope.TenantId, StoreId = scope.Store.StoreId,
            Name = CopyName(source.Name), Description = source.Description, DisplayOrder = source.DisplayOrder,
            // A copy is never the store's default and never published: it is
            // a fresh DRAFT with no snapshot pointer (B-23 design default),
            // even when the source menu is live.
            IsDefault = false, Status = CatalogMenuStatus.Draft,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.Menus.Add(copy);
        var copiedAnyItem = false;
        var sectionMap = new Dictionary<Guid, Guid>();
        foreach (var section in sections)
        {
            var sectionCopy = new CatalogMenuSection
            {
                Id = Guid.NewGuid(), MenuId = copy.Id, Name = section.Name,
                DisplayOrder = section.DisplayOrder, IsActive = section.IsActive,
                ShowFrom = section.ShowFrom, ShowTo = section.ShowTo, CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            sectionMap[section.Id] = sectionCopy.Id;
            _db.MenuSections.Add(sectionCopy);
        }
        foreach (var item in items)
        {
            // Category-mandatory (F-01), same rule as product copy: a
            // copied placement is a food ADDED to the new draft menu, so
            // it must land in a group. Legacy unsectioned items (and any
            // item whose section is not on this menu, which previously
            // fell back to SectionId=null) are skipped rather than
            // recreated ungrouped in the draft, where they could be
            // published as-is. The source menu is untouched; the
            // merchant regroups the food there and copies again, or adds
            // it to the draft with a group.
            if (item.SectionId is not { } sid
                || !sectionMap.TryGetValue(sid, out var mapped)) continue;
            var itemCopy = new CatalogMenuItem
            {
                Id = Guid.NewGuid(), MenuId = copy.Id,
                SectionId = mapped,
                ProductId = item.ProductId, DisplayOrder = item.DisplayOrder,
                Price = item.Price, Description = item.Description, IsAvailable = item.IsAvailable,
                SoldOutUntilUtc = item.SoldOutUntilUtc,
                DineIn = item.DineIn, Takeaway = item.Takeaway,
                WhatsAppOrdering = item.WhatsAppOrdering, Delivery = item.Delivery,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.MenuItems.Add(itemCopy);
            copiedAnyItem = true;
            foreach (var branchOverride in item.BranchOverrides)
                _db.BranchItemOverrides.Add(new CatalogBranchItemOverride
                {
                    Id = Guid.NewGuid(), MenuItemId = itemCopy.Id, BranchId = branchOverride.BranchId,
                    Price = branchOverride.Price, IsAvailable = branchOverride.IsAvailable,
                    SoldOutUntilUtc = branchOverride.SoldOutUntilUtc,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
        }
        // Phase 4 (D5d): a copy that carries foods is an unpublished draft
        // from this moment; an empty copy has nothing waiting, so no stamp.
        if (copiedAnyItem) copy.DraftChangedAtUtc = UtcNow;
        foreach (var branchId in branchIds)
            _db.MenuBranches.Add(new CatalogMenuBranch
            {
                Id = Guid.NewGuid(), MenuId = copy.Id, BranchId = branchId,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            });
        StageAudit(scope.Store.StoreId, "catalog.menu_copied", "menu", copy.Id,
            $"copied from {source.Id:N}");
        await StageActivityAsync(scope, "menu",
            $"Menu copied: {copy.Name}", $"Copied from {source.Name}",
            null, null, isLive: false, risk: items.Count >= LargeBulkRiskCount,
            branchId: null, branchName: null,
            targetKind: "menu", targetQuery: copy.Name, ct,
            batchCount: Math.Max(1, items.Count));
        if (await TrySaveAsync<CatalogMenuDetailDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Catalog menu {MenuId} copied to {CopyId} in store {StoreId}.",
            source.Id, copy.Id, scope.Store.StoreId);
        return CatalogResult<CatalogMenuDetailDto>.Success(await BuildDetailAsync(copy, ct));
    }

    // ---------------------------------------------------------------------------
    // Permanent delete (B-25(a); owner reversal 2026-12-16)
    // ---------------------------------------------------------------------------

    /// <summary>Permanently deletes a product, ordered or not. Order
    /// history is snapshot-complete (name/variant/modifiers/deal
    /// components/prices as sold) and no order table holds an FK to
    /// Catalog, so history needs no protection from this delete — the
    /// former catalog.product_has_orders guard and its Orders checker
    /// port are retired. The one remaining refusal is a product inside
    /// a deal (409 catalog.product_in_deal, naming the deal(s)): the
    /// owner updates or deletes the deal first, so a live bundle never
    /// silently changes contents. Everything the product owns goes in
    /// the same single save; published snapshot rows are history and
    /// are NOT rewritten — the public/staff/validator reads live-check
    /// product existence, so the deleted food stops selling from the
    /// live menu immediately, without a forced republish. A repeat
    /// delete answers the plain store-scoped 404.</summary>
    public async Task<CatalogResult<bool>> DeleteProductAsync(Guid productId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var row = await ProductRowAsync(scope!, productId, ct);
        if (row is null) return Fail<bool>("catalog.not_found", "Product was not found.", 404);

        // Deal (2026-12-15): a product inside a deal cannot be deleted
        // under it — delete the deal first (or remove this food from
        // the deal). The refusal names the blocking deal(s) in plain
        // words and carries their ids as the failure's offending ids
        // (the A-08 shape the endpoint already maps to itemIds), so
        // the merchant is never left guessing which deal to fix.
        // Deactivation stays allowed and makes the deal Finished.
        var blockingDealIds = await _db.DealComponents.AsNoTracking()
            .Where(x => x.ComponentProductId == productId)
            .Select(x => x.DealProductId).Distinct().ToArrayAsync(ct);
        if (blockingDealIds.Length > 0)
        {
            var dealNames = await _db.Products.AsNoTracking()
                .Where(x => blockingDealIds.Contains(x.Id)
                    && x.StoreId == scope!.Store.StoreId)
                .OrderBy(x => x.Name).Select(x => x.Name).ToArrayAsync(ct);
            var named = dealNames.Length > 0
                ? $" It is inside: {string.Join(", ", dealNames.Select(n => $"\"{n}\""))}."
                : string.Empty;
            return CatalogResult<bool>.Fail("catalog.product_in_deal",
                $"This food is inside a deal and cannot be deleted.{named} Delete the deal first, or remove this food from the deal.",
                409, blockingDealIds);
        }

        // The product and everything it owns go in ONE save (atomic):
        // placements with their branch sold-here/price overrides,
        // variants, add-on assignments, a deleted deal's own
        // composition, and the product row. Add-on groups are shared
        // (2026-12-16): a group used ONLY by this food is deleted with
        // it (modifiers + branch choice prices included); a shared
        // group survives with only this food's assignment removed and
        // its origin cleared. Rows are removed explicitly rather than
        // left to FK cascades, so every provider behaves identically.
        var placements = await _db.MenuItems.Where(x => x.ProductId == productId).ToListAsync(ct);
        var menuIds = placements.Select(x => x.MenuId).Distinct().ToArray();
        if (placements.Count > 0)
        {
            var placementIds = placements.Select(x => x.Id).ToArray();
            var branchOverrides = await _db.BranchItemOverrides
                .Where(x => placementIds.Contains(x.MenuItemId)).ToListAsync(ct);
            _db.BranchItemOverrides.RemoveRange(branchOverrides);
            _db.MenuItems.RemoveRange(placements);
        }
        var variants = await _db.ProductVariants
            .Where(x => x.ProductId == productId).ToListAsync(ct);
        var variantIds = variants.Select(v => v.Id).ToArray();
        var branchSizePrices = await _db.BranchVariantOverrides
            .Where(x => variantIds.Contains(x.VariantId)).ToListAsync(ct);
        _db.BranchVariantOverrides.RemoveRange(branchSizePrices);
        _db.ProductVariants.RemoveRange(variants);
        var groupIds = (await AssignedGroupIdsForProductAsync(productId, ct)).ToArray();
        if (groupIds.Length > 0)
        {
            var assignments = await _db.ProductModifierGroups
                .Where(x => groupIds.Contains(x.GroupId)).ToListAsync(ct);
            var sharedGroupIds = assignments
                .Where(x => x.ProductId != productId).Select(x => x.GroupId).ToHashSet();
            var groups = await _db.ModifierGroups
                .Where(x => groupIds.Contains(x.Id)).ToListAsync(ct);
            foreach (var group in groups)
            {
                if (sharedGroupIds.Contains(group.Id))
                {
                    if (group.ProductId == productId)
                    {
                        group.ProductId = null;
                        Touch(group);
                    }
                }
                else
                {
                    var modifiers = await _db.Modifiers
                        .Where(x => x.GroupId == group.Id).ToListAsync(ct);
                    var modifierIds = modifiers.Select(x => x.Id).ToArray();
                    var branchPrices = await _db.BranchModifierOverrides
                        .Where(x => modifierIds.Contains(x.ModifierId)).ToListAsync(ct);
                    _db.BranchModifierOverrides.RemoveRange(branchPrices);
                    _db.Modifiers.RemoveRange(modifiers);
                    _db.ModifierGroups.Remove(group);
                }
            }
            _db.ProductModifierGroups.RemoveRange(
                assignments.Where(x => x.ProductId == productId));
        }
        // A deleted deal's composition goes with it (the FK cascades;
        // removing the rows explicitly keeps every provider identical).
        var ownComponents = await _db.DealComponents
            .Where(x => x.DealProductId == productId).ToListAsync(ct);
        _db.DealComponents.RemoveRange(ownComponents);
        // Staged import rows matched to this food must not dangle at a
        // deleted id: clear the match in the same save (an undecided
        // row then confirms as a new food; an explicit update-matched
        // row fails that row safely, exactly as a dangling match did).
        var matchedImportRows = await _db.ImportRows
            .Where(x => x.MatchedProductId == productId
                && x.Session.TenantId == scope!.TenantId
                && x.Session.StoreId == scope.Store.StoreId)
            .ToListAsync(ct);
        foreach (var importRow in matchedImportRows)
            importRow.MatchedProductId = null;
        _db.Products.Remove(row);
        if (menuIds.Length > 0)
        {
            var menus = await _db.Menus.Where(x => menuIds.Contains(x.Id)).ToListAsync(ct);
            foreach (var menu in menus) TouchMenu(menu);
        }
        // The audit reason carries the product name (the deleted-row
        // convention: section/group/variant/modifier deletes do the
        // same) — after permanent deletion this row is the record of
        // WHAT was removed, not only which id.
        StageAudit(scope.Store.StoreId, "catalog.product_deleted", "product", row.Id, row.Name);
        await StageActivityAsync(scope, "menu",
            row.IsDeal ? $"Deal deleted: {row.Name}" : $"Food deleted: {row.Name}",
            "Deleted for good", Rs(row.BasePrice), "Deleted",
            isLive: true, risk: true, branchId: null, branchName: null,
            targetKind: "foods", targetQuery: row.Name, ct, isDeleted: true);
        if (await TrySaveAsync<bool>(ct) is { } conflict)
        {
            // A simultaneous duplicate delete loses the concurrency
            // race on the product/menu stamps; when the product is
            // already gone the outcome is the same plain 404 a
            // sequential repeat delete answers — never a 409 for a
            // food that no longer exists. A conflict with the product
            // still present is a genuine concurrent edit: keep the 409.
            return await ProductRowAsync(scope, productId, ct) is null
                ? Fail<bool>("catalog.not_found", "Product was not found.", 404)
                : conflict;
        }
        _logger?.LogInformation("Catalog product {ProductId} permanently deleted in store {StoreId}.",
            row.Id, scope.Store.StoreId);
        return CatalogResult<bool>.Success(true);
    }

    /// <summary>Group ids a food uses: assignments union legacy origin.</summary>
    private async Task<IReadOnlyList<Guid>> AssignedGroupIdsForProductAsync(
        Guid productId, CancellationToken ct)
    {
        var ids = await _db.ProductModifierGroups.AsNoTracking()
            .Where(x => x.ProductId == productId)
            .Select(x => x.GroupId).Distinct().ToListAsync(ct);
        var legacy = await _db.ModifierGroups.AsNoTracking()
            .Where(x => x.ProductId == productId).Select(x => x.Id).ToListAsync(ct);
        foreach (var id in legacy)
            if (!ids.Contains(id)) ids.Add(id);
        return ids;
    }
}
