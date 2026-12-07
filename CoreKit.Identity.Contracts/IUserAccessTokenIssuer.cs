namespace CoreKit.Identity.Contracts;

/// <summary>Freshly minted access token for an already-authenticated user.</summary>
public sealed record IssuedAccessToken(string AccessToken, DateTime AccessTokenExpiresAt);

/// <summary>
/// Re-issues an access token for the currently signed-in active user (re-running
/// registered <c>ITokenClaimsContributor</c>s such as tenant membership claims)
/// after onboarding or tenant switching (H4 / §8.2). Returns null when there is
/// no active, eligible signed-in user.
/// </summary>
public interface IUserAccessTokenIssuer
{
    Task<IssuedAccessToken?> IssueForCurrentUserAsync(CancellationToken ct = default);
}
