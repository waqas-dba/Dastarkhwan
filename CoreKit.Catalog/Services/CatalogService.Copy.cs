using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — copy/duplicate (B-23) and hard delete (B-25(a)), D-128.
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
        var source = await ProductRowAsync(scope!, productId, ct);
        if (source is null)
            return Fail<CatalogProductDetailDto>("catalog.not_found", "Product was not found.", 404);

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
        // archived menus are skipped — an archived menu accepts no edits.
        var placements = await _db.MenuItems.AsNoTracking()
            .Where(x => x.ProductId == productId)
            .Include(x => x.BranchOverrides).ToListAsync(ct);
        var placementMenuIds = placements.Select(x => x.MenuId).Distinct().ToArray();
        var placementMenus = await _db.Menus
            .Where(x => placementMenuIds.Contains(x.Id)).ToListAsync(ct);
        var editableMenus = placementMenus
            .Where(x => x.Status != CatalogMenuStatus.Archived)
            .ToDictionary(x => x.Id);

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
            var itemCopy = new CatalogMenuItem
            {
                Id = Guid.NewGuid(), MenuId = placement.MenuId, SectionId = placement.SectionId,
                ProductId = copy.Id, DisplayOrder = placement.DisplayOrder, IsAvailable = placement.IsAvailable,
                Price = placement.Price, Description = placement.Description,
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
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
            // A new placement changes what the menu's next publish produces.
            TouchMenu(menu);
        }
        StageAudit(scope.Store.StoreId, "catalog.product_copied", "product", copy.Id,
            $"copied from {source.Id:N}");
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
        var sectionMap = new Dictionary<Guid, Guid>();
        foreach (var section in sections)
        {
            var sectionCopy = new CatalogMenuSection
            {
                Id = Guid.NewGuid(), MenuId = copy.Id, Name = section.Name,
                DisplayOrder = section.DisplayOrder, IsActive = section.IsActive, CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            sectionMap[section.Id] = sectionCopy.Id;
            _db.MenuSections.Add(sectionCopy);
        }
        foreach (var item in items)
        {
            var itemCopy = new CatalogMenuItem
            {
                Id = Guid.NewGuid(), MenuId = copy.Id,
                SectionId = item.SectionId is { } sid && sectionMap.TryGetValue(sid, out var mapped)
                    ? mapped : null,
                ProductId = item.ProductId, DisplayOrder = item.DisplayOrder,
                Price = item.Price, Description = item.Description, IsAvailable = item.IsAvailable,
                DineIn = item.DineIn, Takeaway = item.Takeaway,
                WhatsAppOrdering = item.WhatsAppOrdering, Delivery = item.Delivery,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.MenuItems.Add(itemCopy);
            foreach (var branchOverride in item.BranchOverrides)
                _db.BranchItemOverrides.Add(new CatalogBranchItemOverride
                {
                    Id = Guid.NewGuid(), MenuItemId = itemCopy.Id, BranchId = branchOverride.BranchId,
                    Price = branchOverride.Price, IsAvailable = branchOverride.IsAvailable,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
        }
        foreach (var branchId in branchIds)
            _db.MenuBranches.Add(new CatalogMenuBranch
            {
                Id = Guid.NewGuid(), MenuId = copy.Id, BranchId = branchId,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            });
        StageAudit(scope.Store.StoreId, "catalog.menu_copied", "menu", copy.Id,
            $"copied from {source.Id:N}");
        if (await TrySaveAsync<CatalogMenuDetailDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Catalog menu {MenuId} copied to {CopyId} in store {StoreId}.",
            source.Id, copy.Id, scope.Store.StoreId);
        return CatalogResult<CatalogMenuDetailDto>.Success(await BuildDetailAsync(copy, ct));
    }

    // ---------------------------------------------------------------------------
    // Hard delete (B-25(a))
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<bool>> DeleteProductAsync(Guid productId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var row = await ProductRowAsync(scope!, productId, ct);
        if (row is null) return Fail<bool>("catalog.not_found", "Product was not found.", 404);

        // Deal (2026-12-15): a product inside a deal cannot be deleted
        // under it — delete the deal first (or remove this food from the
        // deal). Deactivation stays allowed and makes the deal Finished.
        if (await _db.DealComponents.AnyAsync(x => x.ComponentProductId == productId, ct))
            return Fail<bool>("catalog.product_in_deal",
                "This food is inside a deal and cannot be deleted. Delete the deal first, or remove this food from the deal.", 409);

        // The guard: a product that has been ordered is NEVER hard-deleted —
        // order history snapshots name it, and deactivation is its path. The
        // question is asked over the product's placements (order lines name
        // placements, not products) through the Orders port, and it fails
        // CLOSED: no checker wired, or a checker that throws, refuses the
        // delete exactly like a positive answer.
        var placements = await _db.MenuItems.Where(x => x.ProductId == productId).ToListAsync(ct);
        if (placements.Count > 0)
        {
            bool hasOrders;
            if (_orderedProducts is null) hasOrders = true;
            else
            {
                try
                {
                    hasOrders = await _orderedProducts.HasOrdersAsync(
                        scope.TenantId, placements.Select(x => x.Id).ToArray(), ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    hasOrders = true;
                }
            }
            if (hasOrders)
                return Fail<bool>("catalog.product_has_orders",
                    "This product has been ordered and cannot be deleted; deactivate it instead.", 409);
        }

        // Never ordered: the product and everything it owns go — placements
        // (their branch overrides cascade) and variants (cascade). Add-on
        // groups are shared (2026-12-16): a group used ONLY by this food
        // is deleted with it; a shared group survives with only this
        // food's assignment removed and its origin cleared.
        var menuIds = placements.Select(x => x.MenuId).Distinct().ToArray();
        _db.MenuItems.RemoveRange(placements);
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
        _db.Products.Remove(row);
        if (menuIds.Length > 0)
        {
            var menus = await _db.Menus.Where(x => menuIds.Contains(x.Id)).ToListAsync(ct);
            foreach (var menu in menus) TouchMenu(menu);
        }
        StageAudit(scope.Store.StoreId, "catalog.product_deleted", "product", row.Id, null);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Catalog product {ProductId} hard-deleted in store {StoreId}.",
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
