using System.Security.Claims;
using CoreKit.Access.Contracts;
using CoreKit.Identity.Common;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Services;

public sealed class SessionIssuer : ISessionIssuer
{
    private readonly ITokenService _tokens;
    private readonly IRefreshTokenRepository _refreshTokenRepository;
    private readonly TimeProvider _time;
    private readonly IEnumerable<IAccessTokenClaimsContributor> _claimsContributors;
    private readonly JwtOptions _jwt;

    public SessionIssuer(
        ITokenService tokens,
        IRefreshTokenRepository refreshTokenRepository,
        TimeProvider time,
        IEnumerable<IAccessTokenClaimsContributor> claimsContributors,
        IOptions<JwtOptions> jwt)
    {
        _tokens = tokens;
        _refreshTokenRepository = refreshTokenRepository;
        _time = time;
        _claimsContributors = claimsContributors;
        _jwt = jwt.Value;
    }

    public Task<IdentityResult<LoginResponse>> IssueForLoginAsync(
        User user, int expectedSecurityVersion, CancellationToken ct = default)
        => IssueCoreAsync(user, expectedSecurityVersion, requireUnlocked: true, IdentityErrors.InvalidCredentials,
            familyId: null, oldTokenId: null, familyStartedAt: null, ct);

    public Task<IdentityResult<LoginResponse>> IssueForRefreshAsync(
        User user, int expectedSecurityVersion, Guid familyId,
        DateTime? familyStartedAt = null, CancellationToken ct = default)
        => IssueCoreAsync(user, expectedSecurityVersion, requireUnlocked: false, IdentityErrors.InvalidRefreshToken,
            familyId, oldTokenId: null, familyStartedAt, ct);

    public Task<IdentityResult<LoginResponse>> RotateAsync(
        User user, int expectedSecurityVersion, Guid oldTokenId, Guid familyId,
        DateTime? familyStartedAt = null, CancellationToken ct = default)
        => IssueCoreAsync(user, expectedSecurityVersion, requireUnlocked: false, IdentityErrors.InvalidRefreshToken,
            familyId, oldTokenId, familyStartedAt, ct);

    private async Task<IdentityResult<LoginResponse>> IssueCoreAsync(
        User user,
        int expectedSecurityVersion,
        bool requireUnlocked,
        Common.IdentityError failure,
        Guid? familyId,
        Guid? oldTokenId,
        DateTime? familyStartedAt,
        CancellationToken ct)
    {
        // Collect extra claims from all registered contributors.
        var extraClaims = new List<Claim>();
        var roles = Array.Empty<string>();
        var permissions = Array.Empty<string>();

        foreach (var contributor in _claimsContributors)
        {
            var claims = await contributor.GetClaimsAsync(user.Id, roles, permissions, ct);
            extraClaims.AddRange(claims);
        }

        var accessToken = _tokens.CreateAccessToken(user, extraClaims);
        var refreshToken = _tokens.CreateRefreshToken();
        var now = _time.GetUtcNow().UtcDateTime;

        // Preserve the family ID for rotation; generate one for initial login.
        var tokenFamilyId = familyId ?? Guid.NewGuid();
        var startedAt = familyStartedAt ?? now;

        // Sliding expiry, but never beyond the absolute session cap measured from the original login.
        var expiresAt = refreshToken.ExpiresAt;
        if (_jwt.RefreshTokenAbsoluteDays > 0)
        {
            var cap = startedAt.AddDays(_jwt.RefreshTokenAbsoluteDays);
            if (expiresAt > cap)
                expiresAt = cap;
        }

        if (expiresAt <= now)
            return failure;

        var newToken = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = refreshToken.TokenHash,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            FamilyId = tokenFamilyId,
            FamilyStartedAt = startedAt
        };

        GuardedIssuanceResult issuance;
        RotationResult? rotation = null;

        if (oldTokenId.HasValue)
        {
            rotation = await _refreshTokenRepository.TryRotateAsync(
                user.Id,
                oldTokenId.Value,
                tokenFamilyId,
                expectedSecurityVersion,
                now,
                RefreshTokenRevokedReasons.Rotated,
                TimeSpan.FromSeconds(Math.Max(_jwt.RefreshReuseGraceSeconds, 0)),
                newToken,
                ct);

            issuance = rotation switch
            {
                RotationResult.Rotated => GuardedIssuanceResult.Issued,
                RotationResult.InsertFailed => GuardedIssuanceResult.InsertFailed,
                _ => GuardedIssuanceResult.UserUnavailable
            };
        }
        else
        {
            issuance = await _refreshTokenRepository.TryIssueGuardedAsync(
                user.Id, expectedSecurityVersion, requireUnlocked, now, newToken, ct);
        }

        if (issuance != GuardedIssuanceResult.Issued)
        {
            if (rotation is RotationResult.ReplayDetected or RotationResult.ConcurrentRotation)
                return IdentityErrors.InvalidRefreshToken;
            return failure;
        }

        return Common.IdentityResult.Success(new LoginResponse
        {
            AccessToken = accessToken.Token,
            AccessTokenExpiresAt = accessToken.ExpiresAt,
            RefreshToken = refreshToken.RawToken,
            RefreshTokenExpiresAt = expiresAt,
            User = IdentityMapper.ToDto(user)
        });
    }
}
