using CoreKit.Identity.Constants;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Repositories;
using CoreKit.Identity.Security;
using CoreKit.Identity.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;
using System.Security.Claims;
using System.Security.Cryptography;
using FluentValidation;
using CoreKit.Identity.Validation;

namespace CoreKit.Identity.Services;

/// <summary>Issues short-lived platform-only bearer tokens after password and TOTP verification.</summary>
internal sealed class PlatformAuthService : IPlatformAuthService
{
    private const string PlatformAdminClaim = "platform_admin";

    private readonly IAuthService _auth;
    private readonly IUserRepository _users;
    private readonly IRefreshTokenRepository _refreshTokens;
    private readonly ITokenService _tokens;
    private readonly PlatformTotpAuthenticator _totp;
    private readonly IPlatformMemberProvider _members;
    private readonly IdentityDbContext _db;
    private readonly JwtOptions _jwt;
    private readonly PlatformTotpOptions _totpOptions;
    private readonly TimeProvider _time;
    private readonly IIdentityAdminAuthorizer _adminAuthorizer;
    private readonly ICurrentUserService _currentUser;
    private readonly ILogger<PlatformAuthService> _logger;
    private readonly IIdentityAuditRecorder _audit;
    private readonly IMemoryCache? _cache;
    private readonly PlatformTokenRevocation _tokenRevocation;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IValidator<PlatformAuthRequest> _authValidator;

    public PlatformAuthService(IAuthService auth, IUserRepository users, IRefreshTokenRepository refreshTokens,
        ITokenService tokens, PlatformTotpAuthenticator totp, IPlatformMemberProvider members, IdentityDbContext db,
        IOptions<JwtOptions> jwt, IOptions<PlatformTotpOptions> totpOptions, TimeProvider time, IIdentityAdminAuthorizer adminAuthorizer,
        ICurrentUserService currentUser, ILogger<PlatformAuthService> logger, IIdentityAuditRecorder audit,
        PlatformTokenRevocation tokenRevocation, IHttpContextAccessor httpContextAccessor, IMemoryCache? cache = null,
        IValidator<PlatformAuthRequest>? authValidator = null)
    {
        _auth = auth;
        _users = users;
        _refreshTokens = refreshTokens;
        _tokens = tokens;
        _totp = totp;
        _members = members;
        _db = db;
        _jwt = jwt.Value;
        _totpOptions = totpOptions.Value;
        _time = time;
        _adminAuthorizer = adminAuthorizer;
        _currentUser = currentUser;
        _logger = logger;
        _cache = cache;
        _audit = audit;
        _tokenRevocation = tokenRevocation;
        _httpContextAccessor = httpContextAccessor;
        _authValidator = authValidator ?? new PlatformAuthRequestValidator();
    }

    public async Task<IdentityResult<PlatformAuthResponse>> BeginMfaEnrollmentAsync(PlatformAuthRequest request, CancellationToken ct = default)
    {
        // Audit A-04: password alone must not enroll an attacker-controlled
        // authenticator. Beginning enrollment requires EITHER an existing
        // authenticated platform session for the same user (this endpoint)
        // OR a single-use enrollment token (setup-with-token). The FIRST
        // administrator — who can have neither a session (RequireMfa
        // refuses sign-in before enrollment) nor another admin to issue a
        // token — receives that token from the seed ceremony instead: the
        // operator supplies Identity__Seed__MfaEnrollmentToken for the
        // one-time bootstrap and the seeder stores only its hash
        // (IdentitySeeder). No RequireMfa-off window is needed or offered.
        if (!(await _authValidator.ValidateAsync(request, ct)).IsValid)
            return IdentityErrors.InvalidCredentials;
        var (user, authError) = await AuthenticateAndRevokeAsync(request, ct);
        if (user is null) return authError!;
        // REV-C-06: password + membership proven, so the must-change
        // signal is safe to distinguish — and enrollment must not begin
        // (staging a secret) until the bootstrap password is rotated.
        if (user.MustChangePassword)
            return IdentityErrors.MustChangePassword;
        // AUTH-PL-01 (critical): the session leg must be a PLATFORM-audience
        // principal. The pipeline authenticates the default (tenant) scheme
        // first and only replaces the principal when PlatformBearer succeeds,
        // and this route group is anonymous — so a tenant-audience token for
        // the same user (which may even carry platform_admin via the claims
        // contributor) otherwise survives into this check and satisfies it.
        // IsAuthenticated + UserId + membership is NOT enough: require
        // aud == platform audience AND platform_admin == true AND sub match.
        if (!HasPlatformSessionFor(user.Id)
            || !await _members.IsPlatformMemberAsync(user.Id, ct))
            return IdentityErrors.InvalidCredentials;
        return await BeginEnrollmentCoreAsync(user, ct);
    }

    /// <summary>
    /// Issues a single-use enrollment token for a platform member, on the house
    /// stored-token standard (D-102): a random raw token is generated, only its
    /// SHA-256 hash is stored (OpaqueToken), with an options-driven expiry, and
    /// the raw value is returned exactly once. Gated exactly like
    /// <see cref="ResetMfaAsync"/>: a different, authorized platform
    /// administrator issues for a platform member. Issuing overwrites any
    /// outstanding token — one live token per user.
    /// </summary>
    public async Task<IdentityResult<string>> IssueEnrollmentTokenAsync(Guid targetUserId, CancellationToken ct = default)
    {
        if (!_currentUser.IsAuthenticated || _currentUser.UserId is not { } actorId || actorId == targetUserId ||
            !await _adminAuthorizer.IsAllowedAsync(CoreKit.Identity.Contracts.IdentityAdminOperation.UpdateUsers, ct))
            return IdentityErrors.Forbidden("A different platform administrator with user-update permission must issue the enrollment token.");
        if (!await _members.IsPlatformMemberAsync(targetUserId, ct))
            return IdentityErrors.NotFound("Platform member");
        var user = await _users.FindForUpdateAsync(targetUserId, ct);
        if (user is null) return IdentityErrors.NotFound("User");

        var rawToken = OpaqueToken.Generate(32);
        user.EnrollmentToken = OpaqueToken.Hash(rawToken);
        user.EnrollmentTokenExpiresAt = _time.GetUtcNow().UtcDateTime.AddHours(_totpOptions.EnrollmentTokenHours);
        await _db.SaveChangesAsync(ct);
        _logger.LogWarning("Platform MFA enrollment token issued: actor={ActorUserId} target={TargetUserId}", actorId, targetUserId);
        await _audit.RecordAsync(CoreKit.Identity.Constants.IdentityAuditEventTypes.EnrollmentInitiated, targetUserId, null, ct);
        return CoreKit.Identity.Common.IdentityResult.Success(rawToken);
    }

    public async Task<IdentityResult<PlatformAuthResponse>> BeginMfaEnrollmentWithTokenAsync(PlatformAuthRequest request, string enrollmentToken, CancellationToken ct = default)
    {
        // E-09: whole-request shape (credentials + bounded token).
        if (!(await new PlatformMfaSetupWithTokenRequestValidator()
                .ValidateAsync(new PlatformMfaSetupWithTokenRequest(request, enrollmentToken), ct)).IsValid)
            return IdentityErrors.InvalidCredentials;
        if (!(await _authValidator.ValidateAsync(request, ct)).IsValid)
            return IdentityErrors.InvalidCredentials;
        // The lookup is normalized (mixed-case addresses must work) and EVERY failure
        // below answers the same generic error, so neither account existence, token
        // validity, password correctness nor platform membership is revealed.
        // Shared canonicalization (A-1 P3): one normalizer decides what
        // "the same email" means on every surface. Blank stays blank —
        // the lookup below then finds nothing and refuses generically.
        var normalizedEmail = string.IsNullOrWhiteSpace(request.Email)
            ? string.Empty
            : IdentityNormalizer.NormalizeEmail(request.Email);
        var candidate = await _db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);
        if (candidate?.EnrollmentToken is not { } storedHash)
            return IdentityErrors.InvalidCredentials;

        // An expired token — or a stored token with no expiry, which the standard
        // never issues — is cleared and recorded, then answered generically.
        var now = _time.GetUtcNow().UtcDateTime;
        if (candidate.EnrollmentTokenExpiresAt is not { } expiresAt || expiresAt <= now)
        {
            await _db.Users.Where(x => x.Id == candidate.Id && x.EnrollmentToken == storedHash)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.EnrollmentToken, (string?)null)
                    .SetProperty(x => x.EnrollmentTokenExpiresAt, (DateTime?)null), ct);
            await _audit.RecordAsync(CoreKit.Identity.Constants.IdentityAuditEventTypes.EnrollmentTokenExpired, candidate.Id, null, ct);
            return IdentityErrors.InvalidCredentials;
        }

        if (!TokenMatches(storedHash, OpaqueToken.Hash(enrollmentToken ?? string.Empty)))
            return IdentityErrors.InvalidCredentials;

        // AUTH-PL-08: verify password + membership BEFORE consuming. The
        // token alone is never sufficient: the member completes the SAME
        // authentication as the password path (password + captcha + platform
        // membership + active account) before enrollment begins — and a
        // wrong password (or withdrawn membership) must not burn the
        // single-use token the admin issued.
        var (user, authError) = await AuthenticateAndRevokeAsync(request, ct);
        if (user is null) return authError!;
        if (user.Id != candidate.Id)
            return IdentityErrors.InvalidCredentials;

        // REV-C-03: a session that IS presented must be a platform-audience
        // session for this same user (mirrors confirm) — refused BEFORE
        // the token is consumed, so a stray tenant/other-user session in
        // the browser cannot burn the single-use token.
        if (PresentedPrincipalIsAuthenticated() && !HasPlatformSessionFor(user.Id))
            return IdentityErrors.InvalidCredentials;
        // REV-C-06: rotate the bootstrap password first; the token is
        // preserved for the retry after rotation (REV-C-01 ceremony).
        if (user.MustChangePassword)
            return IdentityErrors.MustChangePassword;
        // REV-C-05: already-enrolled is decided BEFORE consumption, so an
        // outstanding token is not burned by a doomed enrollment attempt.
        if (user.PlatformTotpEnabled)
            return IdentityErrors.Conflict("Platform MFA is already enabled. Contact another platform owner to reset it.");

        // Consume atomically, single-use: the conditional update only lands while the
        // row still carries the exact hash that was just validated AND is still
        // unexpired (REV-C-05: the expiry check above is a read; this predicate
        // is the atomic one), so a racing second use (or a re-issuance, or the
        // expiry instant passing mid-request) loses and answers generically —
        // the same expected-state discipline as TryConsumeStoredCodeAsync.
        var consumeNow = _time.GetUtcNow().UtcDateTime;
        var consumed = await _db.Users
            .Where(x => x.Id == candidate.Id && x.EnrollmentToken == storedHash
                && x.EnrollmentTokenExpiresAt > consumeNow)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.EnrollmentToken, (string?)null)
                .SetProperty(x => x.EnrollmentTokenExpiresAt, (DateTime?)null), ct);
        if (consumed != 1)
            return IdentityErrors.InvalidCredentials;

        return await BeginEnrollmentCoreAsync(user, ct);
    }

    /// <summary>
    /// The enrollment-begin body shared by the password path and the token path:
    /// a fresh protected secret is staged (MFA stays disabled until confirmation)
    /// and any outstanding enrollment token is cleared.
    /// </summary>
    private async Task<IdentityResult<PlatformAuthResponse>> BeginEnrollmentCoreAsync(Entities.User user, CancellationToken ct)
    {
        if (user.PlatformTotpEnabled) return IdentityErrors.Conflict("Platform MFA is already enabled. Contact another platform owner to reset it.");
        var secret = _totp.CreateSecret();
        user.PlatformTotpSecret = _totp.ProtectSecret(secret);
        user.PlatformTotpEnabled = false;
        user.PlatformTotpLastUsedStep = null;
        // Audit A-04: beginning enrollment must NOT reset TOTP failure /
        // lockout state (that laundered guessing budgets).
        user.EnrollmentToken = null; // consume any existing token
        user.EnrollmentTokenExpiresAt = null;
        await _db.SaveChangesAsync(ct);
        await _audit.RecordAsync(CoreKit.Identity.Constants.IdentityAuditEventTypes.PlatformMfaEnrollmentStarted, user.Id, null, ct);
        var label = Uri.EscapeDataString($"Dastarkhwan:{user.Email}");
        var issuer = Uri.EscapeDataString("Dastarkhwan");
        return CoreKit.Identity.Common.IdentityResult.Success(new PlatformAuthResponse(null, null,
            $"otpauth://totp/{label}?secret={secret}&issuer={issuer}&digits=6&period=30") { ManualEntryKey = secret });
    }

    /// <summary>Constant-time token comparison (the token is a bearer secret).</summary>
    private static bool TokenMatches(string? stored, string? supplied)
    {
        if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(supplied))
            return false;
        var a = System.Text.Encoding.UTF8.GetBytes(stored);
        var b = System.Text.Encoding.UTF8.GetBytes(supplied);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public async Task<CoreKit.Identity.Common.IdentityResult> RevokeEnrollmentTokenAsync(string enrollmentToken, CancellationToken ct = default)
    {
        // Revocation is an administrative action: a bare token must not be enough.
        if (!_currentUser.IsAuthenticated || _currentUser.UserId is not { } actorId ||
            !await _adminAuthorizer.IsAllowedAsync(CoreKit.Identity.Contracts.IdentityAdminOperation.UpdateUsers, ct))
            return IdentityErrors.Forbidden("A platform administrator with user-update permission must perform the revocation.");

        // Stored tokens are hashes (D-102), so revocation looks up by the hash of
        // the supplied raw token — the same by-hash discipline as email
        // verification — instead of comparing against stored values directly.
        var suppliedHash = OpaqueToken.Hash(enrollmentToken ?? string.Empty);
        var found = await _db.Users
            .Where(x => x.EnrollmentToken == suppliedHash)
            .Select(x => new { x.Id, x.Email })
            .FirstOrDefaultAsync(ct);
        if (found is null)
            return IdentityErrors.NotFound("Enrollment token");
        await _db.Users.Where(x => x.Id == found.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.EnrollmentToken, (string?)null)
                .SetProperty(x => x.EnrollmentTokenExpiresAt, (DateTime?)null), ct);
        _logger.LogWarning("Platform MFA enrollment token revoked: actor={ActorUserId} target={TargetUserId}", actorId, found.Id);
        await _audit.RecordAsync(CoreKit.Identity.Constants.IdentityAuditEventTypes.EnrollmentTokenRevoked, found.Id, found.Email, ct);
        return CoreKit.Identity.Common.IdentityResult.Success();
    }

    public async Task<IdentityResult<PlatformAuthResponse>> ConfirmMfaEnrollmentAsync(PlatformAuthRequest request, CancellationToken ct = default)
    {
        if (!(await _authValidator.ValidateAsync(request, ct)).IsValid)
            return IdentityErrors.InvalidCredentials;
        var (user, authError) = await AuthenticateAndRevokeAsync(request, ct);
        if (user is null) return authError!;
        // AUTH-PL-01 defense-in-depth: confirmation may legitimately arrive
        // with NO session (setup-with-token flow), but a session that IS
        // presented must be a platform-audience session for this same user —
        // a tenant-audience token must not ride along here either.
        if (PresentedPrincipalIsAuthenticated() && !HasPlatformSessionFor(user.Id))
            return IdentityErrors.InvalidCredentials;
        // REV-C-06: refuse before the TOTP step is consumed.
        if (user.MustChangePassword)
            return IdentityErrors.MustChangePassword;
        if (user.PlatformTotpSecret is null || user.PlatformTotpEnabled ||
            !await TryConsumeStoredCodeAsync(user, request.Code, enableMfa: true, ct))
            return IdentityErrors.InvalidCredentials;
        // REV-C-02: the enable update bumped SecurityVersion; drop the
        // cached (secver, active, must-change) triple so pre-enrollment
        // access tokens fail validation immediately, not at cache expiry.
        _cache?.Remove(SecurityVersionCacheKeys.For(user.Id));
        await _audit.RecordAsync(CoreKit.Identity.Constants.IdentityAuditEventTypes.PlatformMfaEnrollmentConfirmed, user.Id, null, ct);
        // AUTH-PL-10: enrollment is a credential-posture change — every
        // pre-enrollment platform-purpose family dies before the
        // post-enrollment session is issued, so a remembered cookie minted
        // under password-only trust cannot outlive MFA enrollment.
        await _refreshTokens.RevokeAllForUserByPurposeAsync(
            user.Id, Entities.RefreshTokenPurposes.Platform,
            RefreshTokenRevokedReasons.MfaEnrolled, _time.GetUtcNow().UtcDateTime, ct);
        // AUTH-BE-02: honour rememberMe exactly like platform login —
        // absent = access token only, true = persistent family,
        // false = session-only family.
        return await IssuePlatformTokenAsync(user, request.RememberMe, ct);
    }

    public async Task<IdentityResult<PlatformAuthResponse>> LoginAsync(PlatformAuthRequest request, CancellationToken ct = default)
    {
        if (!(await _authValidator.ValidateAsync(request, ct)).IsValid)
            return IdentityErrors.InvalidCredentials;
        var (user, authError) = await AuthenticateAndRevokeAsync(request, ct);
        if (user is null)
            return authError!;
        // REV-C-06: a must-change account (fresh seeded admin) gets the
        // distinct signal and NO session/cookie, ahead of the MFA signal:
        // rotate on the tenant surface first, then enroll (REV-C-01).
        if (user.MustChangePassword)
        {
            _logger.LogWarning(
                "Platform sign-in refused for user {UserId}: password change is required first (auth.must_change_password).",
                user.Id);
            return IdentityErrors.MustChangePassword;
        }
        if (!user.PlatformTotpEnabled)
        {
            // D-145 (owner decision): MFA is optional for platform admins.
            // Not enrolled + not required = email + password sign-in succeeds.
            // Not enrolled + required (production posture) = refuse. B8:
            // the caller has already proven password + platform membership,
            // so the refusal carries the machine-readable
            // auth.mfa_enrollment_required signal (client routes to
            // authenticator setup) without revealing anything to an
            // unauthenticated caller. An ENROLLED admin always needs the
            // code below.
            if (_totpOptions.RequireMfa)
            {
                _logger.LogWarning(
                    "Platform sign-in refused for user {UserId}: MFA is not enrolled yet and Identity:PlatformTotp:RequireMfa is on — the account must complete authenticator setup first.",
                    user.Id);
                return IdentityErrors.MfaEnrollmentRequired;
            }
            _logger.LogInformation(
                "Platform sign-in for user {UserId}: MFA not enrolled and not required (D-145) — password-only sign-in.",
                user.Id);
            return await IssuePlatformTokenAsync(user, request.RememberMe, ct);
        }
        if (string.IsNullOrWhiteSpace(user.PlatformTotpSecret))
        {
            // Enrolled flag set but no secret stored: corrupt state, never
            // fall back to password-only for an enrolled account.
            _logger.LogError(
                "Platform sign-in refused for user {UserId}: MFA is marked enabled but no secret is stored.",
                user.Id);
            return IdentityErrors.InvalidCredentials;
        }
        if (!await TryConsumeStoredCodeAsync(user, request.Code, enableMfa: false, ct))
            return IdentityErrors.InvalidCredentials;
        return await IssuePlatformTokenAsync(user, request.RememberMe, ct);
    }

    /// <summary>
    /// T5 remember-me refresh: rotates a platform-purpose family and
    /// mints a fresh platform access token. The endpoint supplies the
    /// token from the dk_platform_refresh cookie only (CSRF header
    /// enforced there). Every refusal is the generic invalid-refresh
    /// error except the MFA-enrollment signal, which — exactly as at
    /// login (B8) — is only reachable after the caller proved a valid
    /// platform family, active account and platform membership.
    /// </summary>
    public async Task<IdentityResult<PlatformAuthResponse>> RefreshAsync(string? refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return IdentityErrors.InvalidRefreshToken;

        var token = await _refreshTokens.FindByHashWithUserAsync(
            _tokens.HashRefreshToken(refreshToken.Trim()), ct);
        if (token is null)
            return IdentityErrors.InvalidRefreshToken;

        // Cross-purpose guard: a tenant family never refreshes on the
        // platform surface, and is not revoked for being presented here.
        if (!string.Equals(token.Purpose, Entities.RefreshTokenPurposes.Platform, StringComparison.Ordinal))
            return IdentityErrors.InvalidRefreshToken;

        var now = _time.GetUtcNow().UtcDateTime;

        // Same adjudication split as tenant refresh (AuthService): an
        // expired never-revoked token short-circuits; a revoked token
        // goes through rotation, which alone decides benign concurrent
        // rotation vs replay (family revocation) atomically.
        if (token.ExpiresAt <= now && token.RevokedAt is null)
            return IdentityErrors.InvalidRefreshToken;

        if (!token.User.IsActive)
        {
            await _refreshTokens.RevokeAllForUserAsync(
                token.UserId, RefreshTokenRevokedReasons.UserDeactivated, now, ct);
            return IdentityErrors.InvalidRefreshToken;
        }

        // Membership and MFA posture are re-proven on every refresh: a
        // member removed from the platform, or an account whose MFA
        // posture no longer satisfies D-145, must not keep renewing a
        // platform session from a remembered cookie.
        if (!await _members.IsPlatformMemberAsync(token.UserId, ct))
        {
            _logger.LogWarning(
                "Platform refresh refused for user {UserId}: not a platform member.", token.UserId);
            return IdentityErrors.InvalidRefreshToken;
        }

        // REV-C-06: same distinct refusal as login; no cookie is issued.
        // (Password rotation revokes every family, so this family is
        // already dead once the user complies.)
        if (token.User.MustChangePassword)
        {
            _logger.LogWarning(
                "Platform refresh refused for user {UserId}: password change is required first (auth.must_change_password).",
                token.UserId);
            return IdentityErrors.MustChangePassword;
        }

        if (!token.User.PlatformTotpEnabled && _totpOptions.RequireMfa)
        {
            _logger.LogWarning(
                "Platform refresh refused for user {UserId}: MFA is not enrolled yet and Identity:PlatformTotp:RequireMfa is on.",
                token.UserId);
            return IdentityErrors.MfaEnrollmentRequired;
        }

        if (token.User.PlatformTotpEnabled && string.IsNullOrWhiteSpace(token.User.PlatformTotpSecret))
        {
            // Enrolled flag set but no secret stored: corrupt state,
            // never renew on password-equivalent trust alone (mirrors login).
            _logger.LogError(
                "Platform refresh refused for user {UserId}: MFA is marked enabled but no secret is stored.",
                token.UserId);
            return IdentityErrors.InvalidRefreshToken;
        }

        var familyStartedAt = token.FamilyStartedAt ?? token.CreatedAt;
        var (newToken, rawToken, expiresAt) = BuildPlatformRefreshToken(
            token.UserId, token.FamilyId, familyStartedAt, token.Persistent, now);
        if (newToken is null)
            return IdentityErrors.InvalidRefreshToken;

        var rotation = await _refreshTokens.TryRotateAsync(
            token.UserId,
            token.Id,
            token.FamilyId,
            token.User.SecurityVersion,
            now,
            RefreshTokenRevokedReasons.Rotated,
            TimeSpan.FromSeconds(Math.Max(_jwt.RefreshReuseGraceSeconds, 0)),
            newToken,
            ct);

        if (rotation != RotationResult.Rotated)
        {
            if (rotation == RotationResult.ReplayDetected)
                await _audit.RecordAsync(
                    IdentityAuditEventTypes.RefreshTokenReuseDetected, token.UserId, null, ct);
            // AUTH-BE-01: concurrent rotation inside grace = retryable 409.
            return rotation == RotationResult.ConcurrentRotation
                ? IdentityErrors.RefreshConcurrent
                : IdentityErrors.InvalidRefreshToken;
        }

        var access = CreatePlatformAccessToken(token.User);
        return CoreKit.Identity.Common.IdentityResult.Success(new PlatformAuthResponse(
            access.Token, access.ExpiresAt)
        {
            RefreshToken = rawToken,
            RefreshTokenExpiresAt = expiresAt,
            RefreshPersistent = token.Persistent,
        });
    }

    /// <summary>
    /// T5 platform logout leg: revokes the platform-purpose family the
    /// presented cookie belongs to, in either remember-me mode.
    /// Unknown, absent or tenant-purpose tokens are a no-op success.
    /// </summary>
    public async Task<CoreKit.Identity.Common.IdentityResult> RevokePlatformRefreshFamilyAsync(
        string? refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return CoreKit.Identity.Common.IdentityResult.Success();

        var token = await _refreshTokens.FindByHashWithUserAsync(
            _tokens.HashRefreshToken(refreshToken.Trim()), ct);
        if (token is not null
            && string.Equals(token.Purpose, Entities.RefreshTokenPurposes.Platform, StringComparison.Ordinal))
        {
            await _refreshTokens.RevokeAllInFamilyAsync(
                token.FamilyId, RefreshTokenRevokedReasons.Logout, _time.GetUtcNow().UtcDateTime, ct);
        }

        return CoreKit.Identity.Common.IdentityResult.Success();
    }

    public async Task<CoreKit.Identity.Common.IdentityResult> ResetMfaAsync(Guid targetUserId, CancellationToken ct = default)
    {
        if (!_currentUser.IsAuthenticated || _currentUser.UserId is not { } actorId || actorId == targetUserId ||
            !await _adminAuthorizer.IsAllowedAsync(CoreKit.Identity.Contracts.IdentityAdminOperation.UpdateUsers, ct))
            return IdentityErrors.Forbidden("A different platform administrator with user-update permission must perform the reset.");
        if (!await _members.IsPlatformMemberAsync(targetUserId, ct))
            return IdentityErrors.NotFound("Platform member");
        var user = await _users.FindByIdAsync(targetUserId, ct);
        if (user is null) return IdentityErrors.NotFound("User");

        var now = _time.GetUtcNow().UtcDateTime;
        var expectedSecurityVersion = user.SecurityVersion;
        // Atomically reset MFA, bump SecurityVersion under an expected-version guard,
        // and revoke every refresh-token family in one transaction (IDN-02).
        var updated = await IdentityDbExecution.RunInTransactionAsync(_db, async (tx, innerCt) =>
        {
            var affected = await _db.Users
                .Where(x => x.Id == targetUserId && x.SecurityVersion == expectedSecurityVersion)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.PlatformTotpSecret, (string?)null)
                    .SetProperty(x => x.PlatformTotpEnabled, false)
                    .SetProperty(x => x.PlatformTotpLastUsedStep, (long?)null)
                    .SetProperty(x => x.PlatformTotpFailedCount, 0)
                    .SetProperty(x => x.PlatformTotpLockoutEnd, (DateTime?)null)
                    .SetProperty(x => x.SecurityVersion, x => x.SecurityVersion + 1)
                    .SetProperty(x => x.UpdatedAt, (DateTime?)now), innerCt);

            if (affected != 1)
            {
                await tx.RollbackAsync(innerCt);
                return false;
            }

            await RefreshTokenRevocation.RevokeAllForUserAsync(
                _db, targetUserId, RefreshTokenRevokedReasons.MfaReset, now, innerCt);
            await tx.CommitAsync(innerCt);
            return true;
        }, ct);

        if (!updated)
            return IdentityErrors.Conflict("The account was changed by another request. Please try again.");

        _cache?.Remove(SecurityVersionCacheKeys.For(targetUserId));
        _logger.LogWarning("Platform MFA reset: actor={ActorUserId} target={TargetUserId}", actorId, targetUserId);
        await _audit.RecordAsync(CoreKit.Identity.Constants.IdentityAuditEventTypes.PlatformMfaReset, targetUserId, null, ct);
        return CoreKit.Identity.Common.IdentityResult.Success();
    }

    /// <summary>
    /// Revokes the platform access token of the currently authenticated platform
    /// administrator by blocklisting its JTI for the remainder of its lifetime.
    /// A revoked token cannot be used again even before it expires.
    /// </summary>
    public async Task<CoreKit.Identity.Common.IdentityResult> RevokePlatformTokenAsync(CancellationToken ct = default)
    {
        if (!_currentUser.IsAuthenticated || _currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;
        // REV-C-03: JTI revocation is a platform-session act. A tenant-
        // audience (or other-user) principal presented here must not
        // blocklist a JTI — only a platform-audience session for the
        // same user may revoke its own token.
        if (!HasPlatformSessionFor(userId))
            return IdentityErrors.NotAuthenticated;

        var context = _httpContextAccessor.HttpContext;
        if (context is null) return IdentityErrors.NotFound("Request context");

        var jti = context.User?.FindFirst(JwtRegisteredClaimNames.Jti)?.Value;
        if (string.IsNullOrWhiteSpace(jti)) return IdentityErrors.Validation("No token JTI found.");

        var expClaim = context.User?.FindFirst(JwtRegisteredClaimNames.Exp)?.Value;
        DateTime expiresAt;
        if (expClaim is not null && long.TryParse(expClaim, out var expSeconds))
            expiresAt = DateTimeOffset.FromUnixTimeSeconds(expSeconds).UtcDateTime;
        else
            expiresAt = _time.GetUtcNow().UtcDateTime.AddMinutes(_jwt.PlatformAccessTokenMinutes);

        await _tokenRevocation.RevokeAsync(_db, jti, expiresAt, _time.GetUtcNow().UtcDateTime, ct);
        _logger.LogInformation("Platform token revoked: user={UserId} jti={Jti}", userId, jti);
        await _audit.RecordAsync(CoreKit.Identity.Constants.IdentityAuditEventTypes.PlatformTokenRevoked, userId, null, ct);
        return CoreKit.Identity.Common.IdentityResult.Success();
    }

    /// <summary>
    /// AUTH-PL-01: true only when the presented principal is an authenticated
    /// PLATFORM-audience session for <paramref name="userId"/>: sub matches,
    /// an aud claim equals the configured platform audience, and
    /// platform_admin is true. A tenant-audience token fails on aud even
    /// when the claims contributor stamped platform_admin on it.
    /// </summary>
    private bool HasPlatformSessionFor(Guid userId)
    {
        var principal = _httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
            return false;
        var sub = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                  ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(sub, out var principalUserId) || principalUserId != userId)
            return false;
        var hasPlatformAudience = principal.FindAll(JwtRegisteredClaimNames.Aud)
            .Any(c => string.Equals(c.Value, _jwt.PlatformAudience, StringComparison.Ordinal));
        var isPlatformAdmin = principal.FindAll(PlatformAdminClaim)
            .Any(c => string.Equals(c.Value, "true", StringComparison.OrdinalIgnoreCase));
        return hasPlatformAudience && isPlatformAdmin;
    }

    private bool PresentedPrincipalIsAuthenticated()
        => _httpContextAccessor.HttpContext?.User?.Identity?.IsAuthenticated == true;

    /// <summary>
    /// Password-authenticates and proves platform membership. On failure
    /// the error is the generic InvalidCredentials EXCEPT for the captcha
    /// gate (B4): auth.captcha_required / auth.captcha_failed are decided
    /// before any account lookup (keyed by identifier hash), reveal
    /// nothing about whether the account exists, and the client must see
    /// them to render the widget and resend with captchaToken — swallowing
    /// them into the generic error made platform captcha unanswerable.
    /// </summary>
    private async Task<(Entities.User? User, Common.IdentityError? Error)> AuthenticateAndRevokeAsync(PlatformAuthRequest request, CancellationToken ct)
    {
        var login = await _auth.LoginAsync(new LoginRequest
        {
            Email = request.Email ?? string.Empty,
            Password = request.Password ?? string.Empty,
            CaptchaToken = request.CaptchaToken
        }, ct);
        if (login.IsFailure)
        {
            if (login.Error!.Code is "auth.captcha_required" or "auth.captcha_failed")
                return (null, login.Error);
            _logger.LogWarning("Platform sign-in refused: password authentication failed (wrong password, lockout, or inactive account).");
            return (null, IdentityErrors.InvalidCredentials);
        }
        await _refreshTokens.RevokeByHashAsync(_tokens.HashRefreshToken(login.Value.RefreshToken), "platform_login", _time.GetUtcNow().UtcDateTime, ct);
        var user = await _users.FindForUpdateAsync(login.Value.User.Id, ct);
        if (user is null || !await _members.IsPlatformMemberAsync(user.Id, ct))
        {
            _logger.LogWarning(
                "Platform sign-in refused for user {UserId}: not a platform member.", login.Value.User.Id);
            return (null, IdentityErrors.InvalidCredentials);
        }
        return (user, null);
    }

    private IdentityResult<PlatformAuthResponse> IssuePlatformToken(Entities.User user)
    {
        var token = CreatePlatformAccessToken(user);
        return CoreKit.Identity.Common.IdentityResult.Success(new PlatformAuthResponse(token.Token, token.ExpiresAt));
    }

    private AccessTokenResult CreatePlatformAccessToken(Entities.User user)
        => _tokens.CreateAccessToken(user, [new Claim(PlatformAdminClaim, "true")], _jwt.PlatformAudience, _jwt.PlatformAccessTokenMinutes);

    /// <summary>
    /// Platform login issuance with T5 remember-me. Absent rememberMe
    /// (null) is the historic behaviour exactly: access token only, no
    /// refresh family. An explicit true/false additionally issues a
    /// platform-purpose refresh family (persistent / session-only
    /// cookie) through the same guarded insertion tenant login uses —
    /// the inner tenant-purpose token from AuthenticateAndRevokeAsync
    /// stays revoked either way. If the guarded insertion refuses (the
    /// account changed under the login), the login fails rather than
    /// silently issuing an unremembered session the user asked to keep.
    /// </summary>
    private async Task<IdentityResult<PlatformAuthResponse>> IssuePlatformTokenAsync(
        Entities.User user, bool? rememberMe, CancellationToken ct)
    {
        if (rememberMe is not { } persistent)
            return IssuePlatformToken(user);

        var now = _time.GetUtcNow().UtcDateTime;
        var (refreshToken, rawToken, expiresAt) = BuildPlatformRefreshToken(
            user.Id, Guid.NewGuid(), now, persistent, now);
        if (refreshToken is null)
            return IdentityErrors.InvalidCredentials;

        var issuance = await _refreshTokens.TryIssueGuardedAsync(
            user.Id, user.SecurityVersion, requireUnlocked: true, now, refreshToken, ct);
        if (issuance != GuardedIssuanceResult.Issued)
        {
            _logger.LogWarning(
                "Platform sign-in refused for user {UserId}: remembered-session issuance was refused (account changed during login).",
                user.Id);
            return IdentityErrors.InvalidCredentials;
        }

        var access = CreatePlatformAccessToken(user);
        return CoreKit.Identity.Common.IdentityResult.Success(new PlatformAuthResponse(
            access.Token, access.ExpiresAt)
        {
            RefreshToken = rawToken,
            RefreshTokenExpiresAt = expiresAt,
            RefreshPersistent = persistent,
        });
    }

    /// <summary>
    /// Builds one platform-purpose refresh-token row: sliding expiry
    /// from the token service, capped by the family's absolute session
    /// cap exactly as SessionIssuer caps tenant families. Returns a
    /// null token when the cap has already passed.
    /// </summary>
    private (Entities.RefreshToken? Token, string RawToken, DateTime ExpiresAt) BuildPlatformRefreshToken(
        Guid userId, Guid familyId, DateTime familyStartedAt, bool persistent, DateTime now)
    {
        var generated = _tokens.CreateRefreshToken();
        var expiresAt = generated.ExpiresAt;
        if (_jwt.RefreshTokenAbsoluteDays > 0)
        {
            var cap = familyStartedAt.AddDays(_jwt.RefreshTokenAbsoluteDays);
            if (expiresAt > cap)
                expiresAt = cap;
        }

        if (expiresAt <= now)
            return (null, string.Empty, expiresAt);

        return (new Entities.RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenHash = generated.TokenHash,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            FamilyId = familyId,
            FamilyStartedAt = familyStartedAt,
            Purpose = Entities.RefreshTokenPurposes.Platform,
            Persistent = persistent,
        }, generated.RawToken, expiresAt);
    }

    private async Task<bool> TryConsumeStoredCodeAsync(Entities.User user, string? supplied, bool enableMfa, CancellationToken ct)
    {
        var encryptedSecret = user.PlatformTotpSecret;
        if (string.IsNullOrWhiteSpace(encryptedSecret)) return false;
        if (string.IsNullOrWhiteSpace(supplied)) return false;

        var now = _time.GetUtcNow().UtcDateTime;

        // Per-account TOTP lockout, checked before the code is evaluated. The answer is the
        // same generic failure as a wrong code, so it reveals nothing about which factor failed.
        // The counter behind this lockout is separate from the password counter on purpose:
        // every attempt here starts with a successful password login, which resets
        // AccessFailedCount — it must not reset the TOTP budget too.
        if (user.PlatformTotpLockoutEnd is { } totpLockoutEnd && totpLockoutEnd > now)
        {
            _logger.LogWarning(
                "Platform MFA attempt refused for user {UserId}: TOTP is locked until {LockoutEnd}.", user.Id, totpLockoutEnd);
            return false;
        }

        long step;
        string? upgradedSecret = null;
        try
        {
            if (!_totp.TryFindMatchingStep(_totp.UnprotectSecret(encryptedSecret), supplied, out step))
            {
                await RegisterTotpFailureAsync(user, now, ct);
                return false;
            }

            // Opportunistic legacy -> dedicated-key upgrade, persisted only on success below.
            upgradedSecret = _totp.UpgradeProtection(encryptedSecret);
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
        catch (InvalidOperationException)
        {
            _logger.LogError("Stored platform MFA data could not be read for user {UserId}: the dedicated TOTP key is not configured.", user.Id);
            return false;
        }

        // REV-C-02: enabling MFA is a credential-posture change, so the
        // enable update is ALSO guarded on the expected SecurityVersion
        // and bumps it atomically in the same statement. Any in-flight
        // login/refresh still carrying the old version then fails its
        // guarded issuance/rotation closed, and pre-enrollment access
        // tokens (old secver claim) stop validating. Ordinary TOTP
        // consumption (enableMfa: false) must NOT bump — it happens on
        // every platform login.
        var expectedSecurityVersion = user.SecurityVersion;
        var userAtExpectedMfaState = _db.Users.Where(x => x.Id == user.Id &&
            x.PlatformTotpSecret == encryptedSecret && x.PlatformTotpEnabled == user.PlatformTotpEnabled &&
            (!enableMfa || x.SecurityVersion == expectedSecurityVersion) &&
            (x.PlatformTotpLastUsedStep == null || x.PlatformTotpLastUsedStep < step));
        var updated = enableMfa
            ? await userAtExpectedMfaState.ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.PlatformTotpLastUsedStep, (long?)step)
                .SetProperty(x => x.PlatformTotpEnabled, true)
                .SetProperty(x => x.PlatformTotpFailedCount, 0)
                .SetProperty(x => x.PlatformTotpLockoutEnd, (DateTime?)null)
                .SetProperty(x => x.SecurityVersion, x => x.SecurityVersion + 1)
                .SetProperty(x => x.PlatformTotpSecret, upgradedSecret ?? encryptedSecret), ct)
            : await userAtExpectedMfaState.ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.PlatformTotpLastUsedStep, (long?)step)
                .SetProperty(x => x.PlatformTotpFailedCount, 0)
                .SetProperty(x => x.PlatformTotpLockoutEnd, (DateTime?)null)
                .SetProperty(x => x.PlatformTotpSecret, upgradedSecret ?? encryptedSecret), ct);

        if (updated != 1)
        {
            await RegisterTotpFailureAsync(user, now, ct);
            return false;
        }

        user.PlatformTotpLastUsedStep = step;
        user.PlatformTotpFailedCount = 0;
        user.PlatformTotpLockoutEnd = null;
        if (upgradedSecret is not null)
        {
            user.PlatformTotpSecret = upgradedSecret;
            _logger.LogInformation("Platform MFA secret for user {UserId} upgraded to the dedicated TOTP key.", user.Id);
        }
        if (enableMfa)
        {
            user.PlatformTotpEnabled = true;
            // Keep the in-memory copy at the bumped version so the
            // post-enrollment session is issued under the NEW secver.
            user.SecurityVersion = expectedSecurityVersion + 1;
        }
        return true;
    }

    /// <summary>
    /// Records one failed TOTP verification against the dedicated counter, atomically in the
    /// database (never via the success path's SaveChanges, and never touching the password
    /// failure counter). Reaching the threshold starts the lockout and resets the counter,
    /// mirroring password lockout semantics.
    /// </summary>
    private async Task RegisterTotpFailureAsync(Entities.User user, DateTime now, CancellationToken ct)
    {
        await _db.Users
            .Where(x => x.Id == user.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.PlatformTotpFailedCount, x => x.PlatformTotpFailedCount + 1), ct);

        var locked = await _db.Users
            .Where(x => x.Id == user.Id && x.PlatformTotpFailedCount >= _totpOptions.FailedAttemptThreshold)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.PlatformTotpLockoutEnd, (DateTime?)now.AddMinutes(_totpOptions.LockoutMinutes))
                .SetProperty(x => x.PlatformTotpFailedCount, 0), ct);

        if (locked == 1)
        {
            _logger.LogWarning(
                "Platform MFA locked for user {UserId} after {Threshold} failed TOTP codes.", user.Id, _totpOptions.FailedAttemptThreshold);
            await _audit.RecordAsync(CoreKit.Identity.Constants.IdentityAuditEventTypes.PlatformMfaLockoutTriggered, user.Id, null, ct);
        }
        else
            _logger.LogWarning("Platform MFA code rejected for user {UserId}.", user.Id);
    }

}
