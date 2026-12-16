using CoreKit.Delivery.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Delivery.Services;

public sealed partial class DeliveryService : ITenantDataPurge
{
    public async Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
    {
        // M-5: system scope so purge works post-RLS (history DELETE is
        // system-policy-only). Idempotent: re-running deletes nothing.
        using var _ = _rls?.EnterSystem();
        await _db.AssignmentHistory.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.History.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.Jobs.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.Zones.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.BranchSettings.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
    }
}
