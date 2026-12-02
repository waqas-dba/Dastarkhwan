using CoreKit.Identity.Common;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Security;
using CoreKit.Identity.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using System.Security.Claims;
using System.Security.Cryptography;

namespace CoreKit.Identity.Services;

/// <summary>Issues short-lived platform-only bearer tokens after password and TOTP verification.</summary>
internal sealed class PlatformAuthService : IPlatformAuthService
{
    private readonly IAuthService _auth;
    private readonly IUserRepository _users;
    private readonly IRefreshTokenRepository _refreshTokens;
    private readonly ITokenService _tokens;
    private readonly PlatformTotpAuthenticator _totp;
    private readonly IPlatformMemberProvider _members;
    private readonly IdentityDbContext _db;
    private readonly JwtOptions _jwt;
    private readonly TimeProvider _time;
    private readonly IIdentityAdminAuthorizer _adminAuthorizer;
    private readonly ICurrentUserService _currentUser;
    private readonly ILogger<PlatformAuthService> _logger;

    public PlatformAuthService(IAuthService auth, IUserRepository users, IRefreshTokenRepository refreshTokens,
        ITokenService tokens, PlatformTotpAuthenticator totp, IPlatformMemberProvider members, IdentityDbContext db,
        IOptions<JwtOptions> jwt, TimeProvider time, IIdentityAdminAuthorizer adminAuthorizer,
        ICurrentUserService currentUser, ILogger<PlatformAuthService> logger)
    {
        _auth = auth;
        _users = users;
        _refreshTokens = refreshTokens;
        _tokens = tokens;
        _totp = totp;
        _members = members;
        _db = db;
        _jwt = jwt.Value;
        _time = time;
        _adminAuthorizer = adminAuthorizer;
        _currentUser = currentUser;
        _logger = logger;
    }

    public async Task<IdentityResult<PlatformAuthResponse>> BeginMfaEnrollmentAsync(PlatformAuthRequest request, CancellationToken ct = default)
    {
        var user = await AuthenticateAndRevokeAsync(request, ct);
        if (user is null) return IdentityErrors.InvalidCredentials;
        if (user.PlatformTotpEnabled) return IdentityErrors.Conflict("Platform MFA is already enabled. Contact another platform owner to reset it.");
        var secret = _totp.CreateSecret();
        user.PlatformTotpSecret = _totp.ProtectSecret(secret);
        user.PlatformTotpEnabled = false;
        user.PlatformTotpLastUsedStep = null;
        await _db.SaveChangesAsync(ct);
        var label = Uri.EscapeDataString($"Dastarkhwan:{user.Email}");
        var issuer = Uri.EscapeDataString("Dastarkhwan");
        return CoreKit.Identity.Common.IdentityResult.Success(new PlatformAuthResponse(null, null,
            $"otpauth://totp/{label}?secret={secret}&issuer={issuer}&digits=6&period=30"));
    }

    public async Task<IdentityResult<PlatformAuthResponse>> ConfirmMfaEnrollmentAsync(PlatformAuthRequest request, CancellationToken ct = default)
    {
        var user = await AuthenticateAndRevokeAsync(request, ct);
        if (user?.PlatformTotpSecret is null || user.PlatformTotpEnabled ||
            !await TryConsumeStoredCodeAsync(user, request.Code, enableMfa: true, ct))
            return IdentityErrors.InvalidCredentials;
        return IssuePlatformToken(user);
    }

    public async Task<IdentityResult<PlatformAuthResponse>> LoginAsync(PlatformAuthRequest request, CancellationToken ct = default)
    {
        var user = await AuthenticateAndRevokeAsync(request, ct);
        if (user?.PlatformTotpEnabled != true || string.IsNullOrWhiteSpace(user.PlatformTotpSecret) ||
            !await TryConsumeStoredCodeAsync(user, request.Code, enableMfa: false, ct))
            return IdentityErrors.InvalidCredentials;
        return IssuePlatformToken(user);
    }

    public async Task<CoreKit.Identity.Common.IdentityResult> ResetMfaAsync(Guid targetUserId, CancellationToken ct = default)
    {
        if (!_currentUser.IsAuthenticated || _currentUser.UserId is not { } actorId || actorId == targetUserId ||
            !await _adminAuthorizer.IsAllowedAsync(CoreKit.Identity.Contracts.IdentityAdminOperation.UpdateUsers, ct))
            return IdentityErrors.Forbidden("A different platform administrator with user-update permission must perform the reset.");
        if (!await _members.IsPlatformMemberAsync(targetUserId, ct))
            return IdentityErrors.NotFound("Platform member");
        var user = await _users.FindForUpdateAsync(targetUserId, ct);
        if (user is null) return IdentityErrors.NotFound("User");
        user.PlatformTotpSecret = null;
        user.PlatformTotpEnabled = false;
        user.PlatformTotpLastUsedStep = null;
        await _db.SaveChangesAsync(ct);
        _logger.LogWarning("Platform MFA reset: actor={ActorUserId} target={TargetUserId}", actorId, targetUserId);
        return CoreKit.Identity.Common.IdentityResult.Success();
    }

    private async Task<Entities.User?> AuthenticateAndRevokeAsync(PlatformAuthRequest request, CancellationToken ct)
    {
        var login = await _auth.LoginAsync(new LoginRequest
        {
            Email = request.Email ?? string.Empty,
            Password = request.Password ?? string.Empty,
            CaptchaToken = request.CaptchaToken
        }, ct);
        if (login.IsFailure) return null;
        await _refreshTokens.RevokeByHashAsync(_tokens.HashRefreshToken(login.Value.RefreshToken), "platform_login", _time.GetUtcNow().UtcDateTime, ct);
        var user = await _users.FindForUpdateAsync(login.Value.User.Id, ct);
        if (user is null || !await _members.IsPlatformMemberAsync(user.Id, ct))
            return null;
        return user;
    }

    private IdentityResult<PlatformAuthResponse> IssuePlatformToken(Entities.User user)
    {
        var expires = _time.GetUtcNow().UtcDateTime.AddMinutes(_jwt.PlatformAccessTokenMinutes);
        var token = _tokens.CreateAccessToken(user, [new Claim("platform_admin", "true")], _jwt.PlatformAudience, _jwt.PlatformAccessTokenMinutes);
        return CoreKit.Identity.Common.IdentityResult.Success(new PlatformAuthResponse(token.Token, token.ExpiresAt));
    }

    private async Task<bool> TryConsumeStoredCodeAsync(Entities.User user, string? supplied, bool enableMfa, CancellationToken ct)
    {
        var encryptedSecret = user.PlatformTotpSecret;
        if (string.IsNullOrWhiteSpace(encryptedSecret)) return false;

        long step;
        try
        {
            if (!_totp.TryFindMatchingStep(_totp.UnprotectSecret(encryptedSecret), supplied, out step)) return false;
        }
        catch (CryptographicException)
        {
            _logger.LogError("Stored platform MFA data could not be decrypted for user {UserId}.", user.Id);
            return false;
        }
        catch (FormatException)
        {
            _logger.LogError("Stored platform MFA data was invalid for user {UserId}.", user.Id);
            return false;
        }

        var userAtExpectedMfaState = _db.Users.Where(x => x.Id == user.Id &&
            x.PlatformTotpSecret == encryptedSecret && x.PlatformTotpEnabled == user.PlatformTotpEnabled &&
            (x.PlatformTotpLastUsedStep == null || x.PlatformTotpLastUsedStep < step));
        var updated = enableMfa
            ? await userAtExpectedMfaState.ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.PlatformTotpLastUsedStep, (long?)step)
                .SetProperty(x => x.PlatformTotpEnabled, true), ct)
            : await userAtExpectedMfaState.ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.PlatformTotpLastUsedStep, (long?)step), ct);

        if (updated != 1) return false;
        user.PlatformTotpLastUsedStep = step;
        if (enableMfa) user.PlatformTotpEnabled = true;
        return true;
    }

}
