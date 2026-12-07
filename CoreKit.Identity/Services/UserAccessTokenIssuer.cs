using System.Security.Claims;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Services;

internal sealed class UserAccessTokenIssuer : IUserAccessTokenIssuer
{
    private readonly IUserRepository _users;
    private readonly ICurrentUserService _currentUser;
    private readonly ITokenService _tokens;
    private readonly IEnumerable<ITokenClaimsContributor> _claimsContributors;
    private readonly IdentityEmailVerificationOptions _emailOptions;

    public UserAccessTokenIssuer(
        IUserRepository users,
        ICurrentUserService currentUser,
        ITokenService tokens,
        IEnumerable<ITokenClaimsContributor> claimsContributors,
        IOptions<IdentityEmailVerificationOptions> emailOptions)
    {
        _users = users;
        _currentUser = currentUser;
        _tokens = tokens;
        _claimsContributors = claimsContributors;
        _emailOptions = emailOptions.Value;
    }

    public async Task<IssuedAccessToken?> IssueForCurrentUserAsync(CancellationToken ct = default)
    {
        if (!_currentUser.IsAuthenticated || _currentUser.UserId is not { } userId || userId == Guid.Empty)
            return null;

        var user = await _users.FindByIdAsync(userId, ct);
        if (user is null || !user.IsActive)
            return null;

        if (_emailOptions.RequireConfirmedEmail && !user.EmailConfirmed)
            return null;

        var extraClaims = new List<Claim>();
        foreach (var contributor in _claimsContributors)
        {
            var claims = await contributor.GetClaimsAsync(user.Id, ct);
            extraClaims.AddRange(claims);
        }

        var token = _tokens.CreateAccessToken(user, extraClaims);
        return new IssuedAccessToken(token.Token, token.ExpiresAt);
    }
}
