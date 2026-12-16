using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — the staff published-menu read (B7, 2026-12-11). Staff
/// order-taking (new order, table add-food) previously had only the DRAFT
/// menu detail to read: unpublished edits, no branch override composition,
/// and prices checkout would not charge. This read serves the PUBLISHED
/// snapshot with the validator's own primary-menu selection and branch
/// assignment rule, branch price/availability composed, Guids carried for
/// order lines. Permission-true for order-takers: any of catalog.view /
/// orders.create / orders.update — a cashier/waiter who may ring up an order
/// may read the menu they ring it from, without gaining catalog editing.
/// </summary>
public sealed partial class CatalogService
{
    /// <summary>The any-of set for the staff menu read. orders.* names are
    /// Orders' permissions, named here as strings exactly as Store names
    /// tables.* — the checker resolves names, modules stay decoupled.</summary>
    internal static readonly string[] StaffMenuPermissions =
        { CatalogPermissionNames.View, "orders.create", "orders.update" };

    public async Task<CatalogResult<CatalogStaffMenuDto>> GetStaffPublishedMenuAsync(
        Guid? branchId = null, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAnyAsync<CatalogStaffMenuDto>(
            StaffMenuPermissions, ct);
        if (failure is not null) return failure;
        if (branchId is { } namedBranch
            && await ResolveOwnBranchAsync(scope!, namedBranch, ct) is null)
            return Fail<CatalogStaffMenuDto>("catalog.not_found", "Branch was not found.", 404);
        // D-153: a named branch's composed menu needs a staff permission there.
        if (branchId is { } staffBranch && _branchGuard is not null && !IsSystemCall)
        {
            var allowed = false;
            foreach (var permission in StaffMenuPermissions)
            {
                if (await _branchGuard.HasPermissionForBranchAsync(staffBranch, permission, fresh: false, ct))
                { allowed = true; break; }
            }
            if (!allowed)
                return Fail<CatalogStaffMenuDto>(ForbiddenCode, ForbiddenMessage, 403);
        }

        // The validator's selection, verbatim: the store's menus with a
        // published snapshot, default first, then display order; a branch
        // read additionally requires assignment (empty = all branches).
        var menus = await _db.Menus.AsNoTracking()
            .Where(x => x.TenantId == scope!.TenantId && x.StoreId == scope.Store.StoreId
                && x.PublishedSnapshotId != null && x.Status == CatalogMenuStatus.Draft)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        if (menus.Count > 0)
        {
            var snapshotIds = menus.Select(m => m.PublishedSnapshotId!.Value).Distinct().ToArray();
            var snapshots = await _db.PublishedMenus.AsNoTracking()
                .Where(x => snapshotIds.Contains(x.Id)
                    && x.TenantId == scope!.TenantId && x.StoreId == scope.Store.StoreId)
                .ToDictionaryAsync(x => x.Id, ct);
            foreach (var menu in menus)
            {
                if (!snapshots.TryGetValue(menu.PublishedSnapshotId!.Value, out var snapshot)) continue;
                if (snapshot.MenuId != menu.Id) continue;
                var content = CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
                if (content is null) continue;
                if (branchId is { } bid && content.BranchIds.Count > 0
                    && !content.BranchIds.Contains(bid))
                    continue;
                // Deal (2026-12-15): live component availability — a
                // deal with a deactivated component reads Finished
                // (IsAvailable=false) for staff exactly as for
                // customers. One query for every component id.
                var dealItems = content.Sections.SelectMany(x => x.Items)
                    .Concat(content.UnsectionedItems).Where(x => x.IsDeal).ToArray();
                var finishedDeals = new HashSet<Guid>();
                if (dealItems.Length > 0)
                {
                    var componentIds = dealItems
                        .SelectMany(x => x.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                        .Select(c => c.ProductId).Distinct().ToArray();
                    var activeIds = componentIds.Length == 0
                        ? new HashSet<Guid>()
                        : (await _db.Products.AsNoTracking()
                            .Where(x => x.TenantId == scope!.TenantId
                                && x.StoreId == scope.Store.StoreId
                                && componentIds.Contains(x.Id) && x.IsActive)
                            .Select(x => x.Id).ToListAsync(ct)).ToHashSet();
                    finishedDeals = dealItems
                        .Where(x => x.Components is null
                            || x.Components.Any(c => !activeIds.Contains(c.ProductId)))
                        .Select(x => x.MenuItemId).ToHashSet();
                }
                return CatalogResult<CatalogStaffMenuDto>.Success(
                    ProjectStaffMenu(menu, content, branchId, finishedDeals));
            }
        }
        return Fail<CatalogStaffMenuDto>("catalog.menu_not_published",
            "No published menu is available for this branch yet. Publish the menu first.", 404);
    }

    private static CatalogStaffMenuDto ProjectStaffMenu(
        CatalogMenu menu, CatalogPublishedContent content, Guid? branchId,
        IReadOnlySet<Guid> finishedDealMenuItemIds)
    {
        CatalogStaffMenuItemDto Project(CatalogPublishedItem item)
        {
            var branchOverride = branchId is { } id
                ? item.BranchOverrides.FirstOrDefault(x => x.BranchId == id)
                : null;
            // PRICE-LEG SEPARATION: base leg, then composed display.
            // Product discount (2026-12-15), the public projection's
            // semantics verbatim: Price/DisplayPrice discounted (mandatory
            // minimum never discounted), Original* the undiscounted twins
            // — what staff see is what the validator charges.
            var originalPrice = CatalogPricing.ResolveBasePrice(
                branchOverride?.Price, item.ItemPrice, item.ProductBasePrice);
            var mandatoryMinimum = CatalogPricing.MandatoryModifierMinimum(
                item.ModifierGroups.Select(
                    g => (g.MinSelections, g.Modifiers.Select(m =>
                        CatalogPublishedModifierPricing.EffectiveDelta(m, branchId)))));
            var originalDisplayPrice = CatalogPricing.ResolveDisplayPrice(
                branchOverride?.Price, item.ItemPrice, item.ProductBasePrice,
                item.Variants.Select(v => v.Price), mandatoryMinimum);
            var price = originalPrice is { } leg
                ? CatalogPricing.ApplyDiscount(leg, item.DiscountEnabled,
                    item.DiscountType, item.DiscountValue)
                : (decimal?)null;
            var displayPrice = CatalogPricing.ResolveDisplayPrice(
                null, price, null,
                item.Variants.Select(v => CatalogPricing.ApplyDiscount(v.Price,
                    item.DiscountEnabled, item.DiscountType, item.DiscountValue)),
                mandatoryMinimum);
            return new CatalogStaffMenuItemDto(
                item.MenuItemId, item.ProductId, item.Name, item.Description, item.ImageUrl,
                price, displayPrice,
                item.Currency,
                item.IsAvailable && branchOverride?.IsAvailable != false
                    && !finishedDealMenuItemIds.Contains(item.MenuItemId),
                item.DineIn, item.Takeaway, item.WhatsAppOrdering, item.Delivery,
                item.Variants.Select(v => new CatalogStaffVariantDto(
                    v.VariantId, v.Name,
                    CatalogPricing.ApplyDiscount(v.Price, item.DiscountEnabled,
                        item.DiscountType, item.DiscountValue),
                    OriginalPrice: v.Price)).ToArray(),
                item.ModifierGroups.Select(g => new CatalogStaffModifierGroupDto(
                    g.GroupId, g.Name, g.IsRequired,
                    g.MinSelections, g.MaxSelections,
                    g.Modifiers.Select(m => new CatalogStaffModifierDto(
                        m.ModifierId, m.Name,
                        CatalogPublishedModifierPricing.EffectiveDelta(m, branchId))).ToArray())).ToArray(),
                OriginalPrice: originalPrice,
                OriginalDisplayPrice: originalDisplayPrice,
                DiscountEnabled: item.DiscountEnabled,
                DiscountType: item.DiscountType,
                DiscountValue: item.DiscountValue,
                IsDeal: item.IsDeal,
                Components: item.IsDeal
                    ? (item.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                        .Select(c => new CatalogDealComponentSnapshotDto(c.Name, c.Quantity))
                        .ToArray()
                    : null,
                SavingsAmount: item.IsDeal
                    ? CatalogPricing.DealSavings(
                        (item.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                            .Select(c => (c.Quantity, c.UnitPrice)), price)
                    : null);
        }

        var sections = new List<CatalogStaffMenuSectionDto>();
        if (content.UnsectionedItems.Count > 0)
            sections.Add(new CatalogStaffMenuSectionDto(null,
                content.UnsectionedItems.Select(Project).ToArray()));
        foreach (var section in content.Sections.OrderBy(s => s.DisplayOrder))
            sections.Add(new CatalogStaffMenuSectionDto(section.Name, section.Items.Select(Project).ToArray()));
        return new CatalogStaffMenuDto(menu.Id, menu.PublishedVersion,
            menu.PublishedAtUtc, branchId, sections);
    }
}
