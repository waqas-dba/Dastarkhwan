using Microsoft.EntityFrameworkCore;

namespace CoreKit.Payments.Services;

public sealed partial class PaymentsService : CoreKit.Payments.Contracts.ITenantDataPurge
{
    /// <summary>F-04: COD rows/history die with the tenant's orders; audit
    /// logs are retained (forensic basis, no customer PII).</summary>
    public async Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        await _db.History.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.CodPayments.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
    }
}
