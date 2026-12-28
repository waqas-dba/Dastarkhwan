using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Authorization;

/// <summary>
/// kitchen.display gate decision (D-175), extracted from the
/// endpoint wiring so the fail-closed rule is unit-testable,
/// mirroring AdvancedReportsEntitlementGate: strict Boolean-true
/// only (a mis-typed Numeric value never grants), direct reader
/// call (no cache — revocation is immediate on the next poll),
/// permission leg first at the endpoint, entitlement second here,
/// tenant resolved from trusted context only (never branch id or
/// body fields).
///
/// Scope is the kitchen BOARD screen only: the kitchen queue and
/// kitchen transitions to Preparing/Ready. It deliberately does
/// NOT gate cooking itself — Orders-page Preparing/Ready, order
/// reads/changes/counts/notifications/export/summary, table
/// sessions, fulfillment advance, delivery transitions and
/// kitchen ticket printing all stay reachable without the key
/// (R-08 bypass inventory, dispositioned at the routes), or a
/// Basic shop without the board could not trade.
///
/// Cutover: "legacy_included" (entitled shop whose pinned version
/// has no explicit kitchen.display value yet) passes, so existing
/// boards never switch off because the key was added; explicit
/// false denies. Fail closed on every other shape — no resolved
/// tenant, reader absent or throwing, not_included, paused.
/// </summary>
public static class KitchenBoardEntitlementGate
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
            var access = await entitlements.GetKitchenBoardAccessAsync(tenantId, ct);
            return access.State is "included" or "legacy_included";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
