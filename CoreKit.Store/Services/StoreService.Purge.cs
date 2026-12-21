using CoreKit.Store.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Services;

public sealed partial class StoreService : ITenantDataPurge
{
    /// <summary>Audit F-04: delete the tenant's store tree (releases slug,
    /// aliases and custom-domain hosts). Grandchild rows carry no TenantId,
    /// so they are deleted through their branch/store subqueries. Audit
    /// logs retained.</summary>
    public async Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
    {
        // M-5: system scope so purge works post-RLS; idempotent.
        using var _ = _rls?.EnterSystem();
        var storeIds = _db.Stores.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Id);
        var branchIds = _db.Branches.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Id);
        await _db.StoreQrs.IgnoreQueryFilters()
            .Where(x => storeIds.Contains(x.StoreId)).ExecuteDeleteAsync(ct);
        await _db.BranchTableQrs.IgnoreQueryFilters()
            .Where(x => branchIds.Contains(x.BranchId)).ExecuteDeleteAsync(ct);
        await _db.BranchTables.IgnoreQueryFilters()
            .Where(x => branchIds.Contains(x.BranchId)).ExecuteDeleteAsync(ct);
        await _db.BranchSections.IgnoreQueryFilters()
            .Where(x => branchIds.Contains(x.BranchId)).ExecuteDeleteAsync(ct);
        await _db.BranchHours.IgnoreQueryFilters()
            .Where(x => branchIds.Contains(x.BranchId)).ExecuteDeleteAsync(ct);
        await _db.BranchSpecialHours.IgnoreQueryFilters()
            .Where(x => branchIds.Contains(x.BranchId)).ExecuteDeleteAsync(ct);
        await _db.Branches.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.Boundaries.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.BranchDineInVerifications.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        // Tenant deletion removes policy drafts and publication history.
        // Orders retain their independent placement-time terms snapshots.
        // Clear the CurrentVersionId pointers first (restrictive FK to the
        // version rows), then delete versions, then the policy rows.
        await _db.CustomerPolicies.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CurrentVersionId, (Guid?)null), ct);
        await _db.CustomerPolicyVersions.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.CustomerPolicies.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        // Domains/configs/aliases cascade from the store row.
        await _db.Stores.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
    }
}
