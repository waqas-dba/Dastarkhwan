using CoreKit.Identity.Common;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace CoreKit.Identity.Services;

/// <summary>Issues short-lived platform-only bearer tokens after password and TOTP verification.</summary>
internal sealed class PlatformAuthService : IPlatformAuthService
{
    private readonly IAuthService _auth;
    private readonly IUserRepository _users;
    private readonly IRefreshTokenRepository _refreshTokens;
    private readonly ITokenService _tokens;
    private readonly IPlatformMemberProvider _members;
    private readonly IdentityDbContext _db;
    private readonly JwtOptions _jwt;
    private readonly TimeProvider _time;
    private readonly IIdentityAdminAuthorizer _adminAuthorizer;
    private readonly ICurrentUserService _currentUser;
    private readonly ILogger<PlatformAuthService> _logger;

    public PlatformAuthService(IAuthService auth, IUserRepository users, IRefreshTokenRepository refreshTokens,
        ITokenService tokens, IPlatformMemberProvider members, IdentityDbContext db,
        IOptions<JwtOptions> jwt, TimeProvider time, IIdentityAdminAuthorizer adminAuthorizer,
        ICurrentUserService currentUser, ILogger<PlatformAuthService> logger)
    { _auth = auth; _users = users; _refreshTokens = refreshTokens; _tokens = tokens; _members = members; _db = db; _jwt = jwt.Value; _time = time; _adminAuthorizer = adminAuthorizer; _currentUser = currentUser; _logger = logger; }

    public async Task<IdentityResult<PlatformAuthResponse>> BeginMfaEnrollmentAsync(PlatformAuthRequest request, CancellationToken ct = default)
    {
        var user = await AuthenticateAndRevokeAsync(request, ct);
        if (user is null) return IdentityErrors.InvalidCredentials;
        if (user.PlatformTotpEnabled) return IdentityErrors.Conflict("Platform MFA is already enabled. Contact another platform owner to reset it.");
        var secret = Base32Encode(RandomNumberGenerator.GetBytes(20));
        user.PlatformTotpSecret = Protect(secret);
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

    private string Protect(string secret)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var clear = Encoding.UTF8.GetBytes(secret);
        var cipher = new byte[clear.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(EncryptionKey(), tag.Length);
        aes.Encrypt(nonce, clear, cipher, tag);
        return Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }

    private string Unprotect(string value)
    {
        var bytes = Convert.FromBase64String(value);
        var clear = new byte[bytes.Length - 28];
        using var aes = new AesGcm(EncryptionKey(), 16);
        aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), clear);
        return Encoding.UTF8.GetString(clear);
    }

    private byte[] EncryptionKey() => SHA256.HashData(Encoding.UTF8.GetBytes("Dastarkhwan.PlatformMfa.v1:" + _jwt.SigningKey));

    private bool TryFindMatchingStep(string secret, string? supplied, out long matchedStep)
    {
        matchedStep = -1;
        if (supplied is null || supplied.Length != 6 || supplied.Any(c => c is < '0' or > '9')) return false;
        var key = Base32Decode(secret);
        var current = _time.GetUtcNow().ToUnixTimeSeconds() / 30;
        var counter = new byte[8];
        long? latestMatch = null;
        for (var offset = -1; offset <= 1; offset++)
        {
            var step = current + offset;
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
            var hash = HMACSHA1.HashData(key, counter);
            var index = hash[^1] & 0x0f;
            var number = (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(index, 4)) & 0x7fffffff) % 1_000_000;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(number.ToString("D6")), Encoding.ASCII.GetBytes(supplied)))
                latestMatch = latestMatch is null ? step : Math.Max(latestMatch.Value, step);
        }
        if (latestMatch is null) return false;
        matchedStep = latestMatch.Value;
        return true;
    }

    private async Task<bool> TryConsumeStoredCodeAsync(Entities.User user, string? supplied, bool enableMfa, CancellationToken ct)
    {
        var encryptedSecret = user.PlatformTotpSecret;
        if (string.IsNullOrWhiteSpace(encryptedSecret)) return false;

        long step;
        try
        {
            if (!TryFindMatchingStep(Unprotect(encryptedSecret), supplied, out step)) return false;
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

    private static string Base32Encode(byte[] bytes)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var output = new StringBuilder(); uint buffer = 0; var bits = 0;
        foreach (var b in bytes) { buffer = (buffer << 8) | b; bits += 8; while (bits >= 5) { output.Append(alphabet[(int)((buffer >> (bits - 5)) & 31)]); bits -= 5; } }
        if (bits > 0) output.Append(alphabet[(int)((buffer << (5 - bits)) & 31)]);
        return output.ToString();
    }

    private static byte[] Base32Decode(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>(); uint buffer = 0; var bits = 0;
        foreach (var raw in text.TrimEnd('=')) { var value = alphabet.IndexOf(char.ToUpperInvariant(raw)); if (value < 0) throw new FormatException("Invalid TOTP secret."); buffer = (buffer << 5) | (uint)value; bits += 5; if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; } }
        return bytes.ToArray();
    }
}
