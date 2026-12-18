using CoreKit.Subscription.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

public sealed partial class SubscriptionService : ITenantDataPurge
{
    /// <summary>Audit F-04: subscription, overrides and alerts are purged.
    /// Invoices, manual payments, money corrections (MVP-05) and audit logs are RETAINED as financial
    /// records (amounts/references, no customer PII) — the retention basis
    /// recorded in D-149. Invoice/payment FKs to the subscription are
    /// composite Restrict, so retained rows keep their subscription row:
    /// when billing history exists the subscription row is retained with
    /// it and only overrides/alerts go.</summary>
    public async Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
    {
        // M-5: system scope so purge works post-RLS; idempotent.
        using var _ = _rls?.EnterSystem();
        await _db.TenantAlerts.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        var subIds = _db.Subscriptions.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Id);
        await _db.Overrides.IgnoreQueryFilters()
            .Where(x => subIds.Contains(x.SubscriptionId)).ExecuteDeleteAsync(ct);
        var hasBilling = await _db.Invoices.IgnoreQueryFilters()
            .AnyAsync(x => x.TenantId == tenantId, ct)
            || await _db.Payments.IgnoreQueryFilters().AnyAsync(x => x.TenantId == tenantId, ct);
        if (!hasBilling)
            await _db.Subscriptions.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
    }
}
