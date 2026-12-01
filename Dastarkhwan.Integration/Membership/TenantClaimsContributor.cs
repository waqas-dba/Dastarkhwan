using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Constants;
using System.Security.Claims;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Adds the user's tenant to the access token Identity issues, so every later request carries it in a signed claim.
/// A user with several tenants gets their default one. A user with none gets no claim.
/// </summary>
public sealed class TenantClaimsContributor : IAccessTokenClaimsContributor
{
    private readonly ITenantMembershipQuery _members;

    public TenantClaimsContributor(ITenantMembershipQuery members) => _members = members;

    public async Task<IReadOnlyCollection<Claim>> GetClaimsAsync(
        Guid userId,
        IEnumerable<string> roles,
        IEnumerable<string> permissions,
        CancellationToken ct = default)
    {
        var tenantId = await _members.FindPreferredActiveTenantIdAsync(userId, ct);

        return tenantId is { } id
            ? new[] { new Claim(TenantClaimTypes.TenantId, id.ToString()) }
            : Array.Empty<Claim>();
    }
}