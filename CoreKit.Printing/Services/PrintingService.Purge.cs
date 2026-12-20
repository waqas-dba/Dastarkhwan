using CoreKit.Printing.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Printing.Services;

public sealed partial class PrintingService : ITenantDataPurge
{
    public async Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
    {
        // System scope so purge works post-RLS. Idempotent: re-running
        // deletes nothing. Audit logs are retained (forensic basis,
        // no customer PII — the Delivery precedent).
        using var _ = _rls?.EnterSystem();
        await _db.BranchSettings.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
    }
}
