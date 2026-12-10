using CoreKit.Access.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Entities;

namespace Dastarkhwan.Integration.Onboarding;

public interface IOnboardingStatusService
{
    /// <summary>Null when the caller is not an authenticated, active user.</summary>
    Task<OnboardingStatus?> GetAsync(CancellationToken ct = default);
}

/// <summary>
/// Reads the caller's state from the database through public Identity and Tenant contracts,
/// never from JWT claims, so a stale token cannot skip a stage.
/// </summary>
public sealed class OnboardingStatusService : IOnboardingStatusService
{
    private readonly IAuthService _auth;
    private readonly ITenantMembershipQuery _memberships;
    private readonly ITenantInfoProvider _tenants;
    private readonly IRlsSystemScope? _rls;

    public OnboardingStatusService(
        IAuthService auth, ITenantMembershipQuery memberships, ITenantInfoProvider tenants,
        IRlsSystemScope? rls = null)
    {
        _auth = auth;
        _memberships = memberships;
        _tenants = tenants;
        // Optional, the IRlsSystemScope pattern: null (and a no-op) while RLS
        // is disabled, so the service constructs and runs identically.
        _rls = rls;
    }

    public async Task<OnboardingStatus?> GetAsync(CancellationToken ct = default)
    {
        // RLS system scope (RLS plan §5): the status read lists the caller's
        // OWN memberships before any tenant scope exists for the request —
        // under the tenant_isolation policy those rows are invisible without
        // the system branch, so a user who already has a business would be
        // told forever that they still need to create one. Same treatment as
        // OnboardingBusinessService and TenantRoleReconciliation.
        using var _ = _rls?.EnterSystem();

        var current = await _auth.GetCurrentUserAsync(ct);
        if (current.IsFailure)
            return null;

        var user = current.Value;
        if (!user.IsActive)
            return null;

        if (!user.EmailConfirmed)
            return new OnboardingStatus(
                OnboardingStages.VerifyEmail, false, null, Array.Empty<OnboardingTenant>());

        var activeMemberships = (await _memberships.ListForUserAsync(user.Id, ct))
            .Where(m => m.IsActive)
            .ToList();

        var tenantIds = activeMemberships.Select(m => m.TenantId).Distinct().ToList();
        var infos = await _tenants.GetByIdsAsync(tenantIds, ct);

        var tenants = new List<OnboardingTenant>();
        foreach (var membership in activeMemberships)
        {
            if (!infos.TryGetValue(membership.TenantId, out var info) || info.Status == TenantStatus.Archived)
                continue;

            tenants.Add(new OnboardingTenant(
                info.Id, info.Name, info.Status.ToString(), membership.IsOwner));
        }

        var preferred = tenants.Count == 0
            ? null
            : await _memberships.FindPreferredActiveTenantIdAsync(user.Id, ct);

        return new OnboardingStatus(
            tenants.Count == 0 ? OnboardingStages.CreateBusiness : OnboardingStages.Ready,
            true,
            preferred,
            tenants);
    }
}
