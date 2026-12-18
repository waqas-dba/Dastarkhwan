using CoreKit.Orders.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

public sealed partial class OrderService : ITenantDataPurge
{
    /// <summary>Audit F-04: orders (items/history/payments cascade),
    /// customers + addresses (PII), sessions, notifications, counters.
    /// Data-erasure logs retained (append-only forensic basis).</summary>
    public async Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
    {
        // M-5: system scope so purge works post-RLS; idempotent.
        using var _ = _rls?.EnterSystem();
        await _db.OrderNotifications.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        // MVP-04 check audit rows go with the orders they describe.
        await _db.SuspiciousReviews.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.Orders.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.TableSessions.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.Customers.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await _db.OrderCounters.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
    }
}
