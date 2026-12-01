using System.Security.Claims;

namespace CoreKit.Identity.Contracts;

/// <summary>
/// Allows a host or integration layer to add custom claims to issued access tokens
/// without CoreKit.Identity depending on external authorization or tenant modules.
/// Reserved identity claims (sub, jti, email, name, role, permission, secver, iss, aud, exp, nbf, iat)
/// are ignored by TokenService.
/// </summary>
public interface ITokenClaimsContributor
{
    Task<IReadOnlyCollection<Claim>> GetClaimsAsync(Guid userId, CancellationToken ct = default);
}
