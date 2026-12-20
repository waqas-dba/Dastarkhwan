using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Authorization;

/// <summary>
/// reports.advanced gate decision (owner 2026-12-20), extracted from
/// the endpoint filter so the fail-closed rule is unit-testable: the
/// five detailed report routes require the plan's advanced-reports
/// entitlement; the basic summary and the orders CSV export never
/// pass through here. Strict Boolean-true only, exactly like the
/// catalog.deals gate: the reader's HasFeatureAsync would also grant
/// a mis-typed Numeric entitlement (unlimited or &gt; 0), which must
/// never open a Boolean key. Fail closed on every other shape — no
/// resolved tenant, reader absent or throwing, key unconfigured,
/// mis-typed, valueless or Boolean false.
/// </summary>
public static class AdvancedReportsEntitlementGate
{
    public static async Task<bool> IsEntitledAsync(
        ICurrentTenant? tenant,
        ISubscriptionEntitlementReader? entitlements,
        CancellationToken ct = default)
    {
        if (tenant is not { IsResolved: true, Id: { } tenantId } || entitlements is null)
            return false;
        try
        {
            var entitlement = await entitlements.GetEntitlementAsync(
                tenantId, KnownEntitlementKeys.ReportsAdvanced, ct);
            return entitlement.Configured
                && entitlement.Type == EntitlementType.Boolean
                && entitlement.BooleanValue == true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
