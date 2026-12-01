using System.Security.Claims;
using CoreKit.Access.Contracts;
using CoreKit.Identity.Contracts;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Bridges Access-contract token claim contributors (<see cref="IAccessTokenClaimsContributor"/>)
/// to Identity's module-owned <see cref="ITokenClaimsContributor"/> port so CoreKit.Identity has
/// zero compile-time dependency on CoreKit.Access.Contracts.
/// </summary>
public sealed class AccessTokenClaimsContributorAdapter : ITokenClaimsContributor
{
    private readonly IEnumerable<IAccessTokenClaimsContributor> _contributors;

    public AccessTokenClaimsContributorAdapter(IEnumerable<IAccessTokenClaimsContributor> contributors)
    {
        _contributors = contributors;
    }

    public async Task<IReadOnlyCollection<Claim>> GetClaimsAsync(Guid userId, CancellationToken ct = default)
    {
        var result = new List<Claim>();
        var empty = Array.Empty<string>();

        foreach (var contributor in _contributors)
        {
            var claims = await contributor.GetClaimsAsync(userId, empty, empty, ct);
            if (claims.Count > 0)
                result.AddRange(claims);
        }

        return result;
    }
}
