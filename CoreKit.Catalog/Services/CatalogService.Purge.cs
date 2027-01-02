using CoreKit.Catalog.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

public sealed partial class CatalogService : ITenantDataPurge
{
    public async Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
    {
        // M-5: system scope so purge works post-RLS; idempotent.
        using var _ = _rls?.EnterSystem();
        var menuIds = _db.Menus.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).Select(x => x.Id);
        await _db.BranchItemOverrides.IgnoreQueryFilters()
            .Where(x => _db.MenuItems.Any(i => i.Id == x.MenuItemId && menuIds.Contains(i.MenuId)))
            .ExecuteDeleteAsync(ct);
        await _db.MenuItems.IgnoreQueryFilters().Where(x => menuIds.Contains(x.MenuId)).ExecuteDeleteAsync(ct);
        await _db.MenuBranches.IgnoreQueryFilters().Where(x => menuIds.Contains(x.MenuId)).ExecuteDeleteAsync(ct);
        await _db.PublishedMenus.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.Menus.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        // Deal compositions first: the component leg RESTRICTS, so a bulk
        // product delete could otherwise be refused by a deal row whose
        // own product is in the same delete set.
        var productIds = _db.Products.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Id);
        await _db.DealComponents.IgnoreQueryFilters()
            .Where(x => productIds.Contains(x.DealProductId)).ExecuteDeleteAsync(ct);
        // Reusable groups (2026-12-16): branch choice prices, choices,
        // assignments and the store-level groups themselves — explicit
        // order, never relying on cascade through the product delete
        // (the origin leg is SET NULL, so groups would otherwise survive).
        var groupIds = _db.ModifierGroups.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Id);
        var modifierIds = _db.Modifiers.IgnoreQueryFilters()
            .Where(x => groupIds.Contains(x.GroupId)).Select(x => x.Id);
        await _db.BranchModifierOverrides.IgnoreQueryFilters()
            .Where(x => modifierIds.Contains(x.ModifierId)).ExecuteDeleteAsync(ct);
        await _db.Modifiers.IgnoreQueryFilters()
            .Where(x => groupIds.Contains(x.GroupId)).ExecuteDeleteAsync(ct);
        await _db.ProductModifierGroups.IgnoreQueryFilters()
            .Where(x => groupIds.Contains(x.GroupId) || productIds.Contains(x.ProductId))
            .ExecuteDeleteAsync(ct);
        await _db.ModifierGroups.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        var variantIds = _db.ProductVariants.IgnoreQueryFilters()
            .Where(x => productIds.Contains(x.ProductId)).Select(x => x.Id);
        await _db.BranchVariantOverrides.IgnoreQueryFilters()
            .Where(x => variantIds.Contains(x.VariantId)).ExecuteDeleteAsync(ct);
        await _db.Products.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.ImportSessions.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        // Prices smart batch idempotency records carry result state
        // (branch prices) — they purge with the tenant, unlike audit.
        await _db.BranchDifferenceBatches.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        // Menu activity + seen state carry staff/branch names — purge.
        await _db.MenuActivityEvents.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.MenuActivitySeen.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
    }
}
