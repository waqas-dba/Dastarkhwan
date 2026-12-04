using CoreKit.Identity.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Constants;
using System.Security.Claims;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Adds the user's tenant to the access token Identity issues, so every later request carries it in a signed claim.
/// A user with several tenants gets their default one. A user with none gets no claim.
/// Implements Identity's single token-claims contract directly (D-032); it never used the
/// roles/permissions parameters of the retired Access-side contract — the former adapter
/// always passed empty collections for them.
/// </summary>
public sealed class TenantClaimsContributor : ITokenClaimsContributor
{
    private readonly ITenantMembershipQuery _members;

    public TenantClaimsContributor(ITenantMembershipQuery members) => _members = members;

    public async Task<IReadOnlyCollection<Claim>> GetClaimsAsync(
        Guid userId,
        CancellationToken ct = default)
    {
        var tenantId = await _members.FindPreferredActiveTenantIdAsync(userId, ct);

        return tenantId is { } id
            ? new[] { new Claim(TenantClaimTypes.TenantId, id.ToString()) }
            : Array.Empty<Claim>();
    }
}
