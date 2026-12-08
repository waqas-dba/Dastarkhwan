using CoreKit.Identity.Constants;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Security;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;
using System.Text;

namespace CoreKit.Identity.Services;

public sealed class TokenService : ITokenService
{
    private static readonly HashSet<string> ReservedClaims = new(StringComparer.Ordinal)
    {
        "sub", "jti", "email", "name", "role", "permission", "iss", "aud", "exp", "nbf", "iat",
        IdentityClaimTypes.SecurityVersion
    };

    private readonly JwtOptions _options;
    private readonly TimeProvider _time;
    private readonly SigningCredentials _signingCredentials;
    private readonly JsonWebTokenHandler _handler = new();

    public TokenService(IOptions<JwtOptions> options, TimeProvider time)
    {
        _options = options.Value;
        _time = time;

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SigningKey));
        _signingCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
    }

    public AccessTokenResult CreateAccessToken(User user, IEnumerable<Claim>? extraClaims = null, string? audience = null, int? lifetimeMinutes = null)
    {
        var tokenAudience = audience ?? _options.Audience;
        var now = _time.GetUtcNow().UtcDateTime;
        var expires = now.AddMinutes(lifetimeMinutes ?? _options.AccessTokenMinutes);

        var claims = new List<Claim>
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(JwtRegisteredClaimNames.Email, user.Email),
            new Claim(JwtRegisteredClaimNames.Iss, _options.Issuer),
            new Claim(JwtRegisteredClaimNames.Aud, tokenAudience),
            new Claim(JwtRegisteredClaimNames.Iat, new DateTimeOffset(now).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
            new Claim(JwtRegisteredClaimNames.Nbf, new DateTimeOffset(now).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
            new Claim(JwtRegisteredClaimNames.Exp, new DateTimeOffset(expires).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
            new Claim(IdentityClaimTypes.SecurityVersion, user.SecurityVersion.ToString(), ClaimValueTypes.Integer32),
            // Key rotation: include the key ID in the JWT so validators can select
            // the correct verification key. The bearer middleware will use this kid
            // to look up the matching key from the key ring.
            new Claim("kid", _options.KeyId ?? "legacy")
        };

        if (!string.IsNullOrWhiteSpace(user.DisplayName))
            claims.Add(new Claim(IdentityClaimTypes.Name, user.DisplayName));

        // Other modules may add claims, but never overwrite the ones Identity owns.
        if (extraClaims is not null)
            foreach (var claim in extraClaims.Where(c => !ReservedClaims.Contains(c.Type)))
                claims.Add(new Claim(claim.Type, claim.Value));

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = expires,
            NotBefore = now,
            IssuedAt = now,
            SigningCredentials = _signingCredentials,
            Issuer = _options.Issuer,
            Audience = tokenAudience
        };

        var tokenString = _handler.CreateToken(tokenDescriptor);

        return new AccessTokenResult(tokenString, expires);
    }

    public GeneratedRefreshToken CreateRefreshToken()
    {
        var rawToken = OpaqueToken.Generate(64);
        var expires = _time.GetUtcNow().UtcDateTime.AddDays(_options.RefreshTokenDays);

        return new GeneratedRefreshToken(rawToken, HashRefreshToken(rawToken), expires);
    }

    public string HashRefreshToken(string rawToken) => OpaqueToken.Hash(rawToken);
}
