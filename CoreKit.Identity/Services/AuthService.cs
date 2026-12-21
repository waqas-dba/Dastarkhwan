using CoreKit.Identity.Common;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Security;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using FluentValidation;

namespace CoreKit.Identity.Services;

public sealed class AuthService : IAuthService
{
    // Longer input is never a real login, and hashing huge strings would be an easy way to slow the server down.
    private const int MaxEmailLength = 320;

    private static readonly Lazy<string> DummyPasswordHash = new(
        () => new PasswordHasher().Hash("dummy-" + Guid.NewGuid().ToString("N")),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly IUserRepository _userRepository;
    private readonly IRefreshTokenRepository _refreshTokenRepository;
    private readonly IPasswordHasher _hasher;
    private readonly ITokenService _tokens;
    private readonly ISessionIssuer _sessions;
    private readonly ICurrentUserService _currentUser;
    private readonly IdentityEmailVerificationOptions _emailOptions;
    private readonly IdentityLockoutOptions _lockoutOptions;
    private readonly TimeProvider _time;
    private readonly ILoginRiskGate _risk;
    private readonly ILogger<AuthService> _logger;
    private readonly IIdentityAuditRecorder _audit;
    private readonly IMemoryCache? _cache;
    private readonly IValidator<LoginRequest> _loginValidator;
    private readonly IValidator<RefreshTokenRequest> _refreshTokenValidator;
    private readonly IValidator<ChangePasswordRequest> _changePasswordValidator;
    private readonly IValidator<UpdateProfileRequest> _updateProfileValidator;

    public AuthService(
        IUserRepository userRepository,
        IRefreshTokenRepository refreshTokenRepository,
        IPasswordHasher hasher,
        ITokenService tokens,
        ISessionIssuer sessions,
        ICurrentUserService currentUser,
        IOptions<IdentityEmailVerificationOptions> emailOptions,
        IOptions<IdentityLockoutOptions> lockoutOptions,
        TimeProvider time,
        ILoginRiskGate risk,
        ILogger<AuthService> logger,
        IMemoryCache? cache = null,
        IIdentityAuditRecorder? audit = null,
        IValidator<LoginRequest>? loginValidator = null,
        IValidator<RefreshTokenRequest>? refreshTokenValidator = null,
        IValidator<ChangePasswordRequest>? changePasswordValidator = null,
        IValidator<UpdateProfileRequest>? updateProfileValidator = null)
    {
        _userRepository = userRepository;
        _refreshTokenRepository = refreshTokenRepository;
        _hasher = hasher;
        _tokens = tokens;
        _sessions = sessions;
        _currentUser = currentUser;
        _emailOptions = emailOptions.Value;
        _lockoutOptions = lockoutOptions.Value;
        _time = time;
        _risk = risk;
        _logger = logger;
        _cache = cache;
        // Optional so hand-built instances (tools, tests) keep working; production
        // composition registers the real recorder. The recorder never throws, so
        // no call site needs its own guard (D-064).
        _audit = audit ?? NoOpIdentityAuditRecorder.Instance;
        // Optional so hand-built instances (tools, tests) keep working; production
        // composition supplies the registered validators (AddIdentity).
        _loginValidator = loginValidator ?? new LoginRequestValidator();
        _refreshTokenValidator = refreshTokenValidator ?? new RefreshTokenRequestValidator();
        _changePasswordValidator = changePasswordValidator ?? new ChangePasswordRequestValidator();
        _updateProfileValidator = updateProfileValidator ?? new UpdateProfileRequestValidator();
    }

    public async Task<IdentityResult<LoginResponse>> LoginAsync(LoginRequest request, CancellationToken ct = default)
    {
        var rawIdentifier = request.Email?.Trim() ?? string.Empty;
        if (rawIdentifier.Length == 0 || rawIdentifier.Length > MaxEmailLength)
            return IdentityErrors.InvalidCredentials;

        var key = IdentifierKey(rawIdentifier);

        // Captcha only when the attempt looks unusual (or always, if configured).
        var gate = await _risk.CheckAsync(key, request.CaptchaToken, ct);
        if (gate.IsFailure)
            return gate.Error!;

        var result = await LoginCoreAsync(request, ct);
        if (result.IsSuccess)
            _risk.RecordSuccess(key);
        else if (result.Error!.Code == IdentityErrors.InvalidCredentials.Code)
            _risk.RecordFailure(key);
        return result;
    }

    /// <summary>
    /// The risk-gate bucket for a login identifier (D-044): the normalized email
    /// for an email identifier, the E.164 form for a phone identifier, and the
    /// trimmed raw text for anything else — an unparseable identifier still gets
    /// its own throttle bucket, and its lookup simply finds no account.
    /// </summary>
    private static string IdentifierKey(string identifier)
        => identifier.Contains('@')
            ? IdentityNormalizer.NormalizeEmail(identifier)
            : MobileValidator.Normalize(identifier) ?? identifier;

    private async Task<IdentityResult<LoginResponse>> LoginCoreAsync(LoginRequest request, CancellationToken ct)
    {
        var identifier = request.Email?.Trim() ?? string.Empty;
        var password = request.Password ?? string.Empty;

        // The forensic identifier for every login event below: the normalized form
        // of what was presented (never the password).
        var attemptedIdentifier = IdentifierKey(identifier);

        // Shape validation (identifier form/length, password presented and within
        // the hashing bound) — failures answer exactly like a wrong password, so
        // validation never reveals which identifiers are registered.
        var validation = await _loginValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return IdentityErrors.InvalidCredentials;

        // Login identifier (D-044): an email address, or a Pakistani mobile in
        // any accepted spelling, normalized to the E.164 stored form. An
        // identifier that is neither resolves to no account and takes the same
        // dummy-hash path as an unknown email below, so the response never
        // reveals which identifiers are registered.
        User? user;
        if (identifier.Contains('@'))
        {
            user = await _userRepository.FindByNormalizedEmailAsync(
                IdentityNormalizer.NormalizeEmail(identifier), ct);
        }
        else
        {
            var normalizedMobile = MobileValidator.Normalize(identifier);
            user = normalizedMobile is null
                ? null
                : await _userRepository.FindByNormalizedMobileAsync(normalizedMobile, ct);
        }

        if (user is null)
        {
            _ = _hasher.Verify(DummyPasswordHash.Value, password);
            _logger.LogInformation("Login failed.");
            // No user to link: the attempted identifier is the forensic payload.
            await _audit.RecordAsync(IdentityAuditEventTypes.LoginFailed, null, attemptedIdentifier, ct);
            return IdentityErrors.InvalidCredentials;
        }

        var now = Now();

        // A locked account answers exactly like a wrong password, after the same hashing work.
        // A distinct "locked" answer would tell anyone who can send a few bad logins that an email has an
        // account. The lockout is recorded in the server log only. A wrong password is still
        // registered, though: the atomic transition preserves the active lockout (it is never
        // extended by these attempts), so every failed attempt is counted exactly once and a
        // concurrent attempt that happens to observe the lockout is not lost. A correct
        // password is not counted — it is not a failed attempt.
        if (user.LockoutEnd is { } lockoutEnd && lockoutEnd > now)
        {
            // Google-only account (null hash): dummy-hash work keeps
            // timing identical; the check always fails.
            var lockedCheck = _hasher.Verify(user.PasswordHash ?? DummyPasswordHash.Value, password);
            if (lockedCheck == PasswordCheckResult.Failed)
                await _userRepository.RegisterFailedLoginAttemptAsync(
                    user.Id, now, lockoutEnd: now.AddMinutes(_lockoutOptions.DurationMinutes), threshold: _lockoutOptions.Threshold, ct);
            _logger.LogInformation("Login blocked for user {UserId}: account is locked until {LockoutEnd}.", user.Id, lockoutEnd);
            await _audit.RecordAsync(IdentityAuditEventTypes.LoginLocked, user.Id, attemptedIdentifier, ct);
            return IdentityErrors.InvalidCredentials;
        }

        var check = user.PasswordHash is null
            ? (_hasher.Verify(DummyPasswordHash.Value, password), PasswordCheckResult.Failed).Item2
            : _hasher.Verify(user.PasswordHash, password);

        if (check != PasswordCheckResult.Failed && user.IsActive)
        {
            // The confirmed-email gate runs BEFORE the success transition (N-18):
            // TryCompleteSuccessfulLoginAsync resets the failure counter and
            // clears any lockout, so completing first and rejecting afterwards
            // would erase the brute-force accounting for an account that never
            // actually signed in — and audit a failure against a recorded
            // success transition. Only reached with the right password, so this
            // message cannot be used to discover accounts.
            if (_emailOptions.RequireConfirmedEmail && !user.EmailConfirmed)
            {
                _logger.LogInformation("Login blocked for user {UserId}: email not confirmed.", user.Id);
                await _audit.RecordAsync(IdentityAuditEventTypes.LoginFailed, user.Id, attemptedIdentifier, ct);
                return IdentityEmailErrors.EmailNotConfirmed;
            }

            var completion = await _userRepository.TryCompleteSuccessfulLoginAsync(
                user.Id, user.SecurityVersion, now, ct);

            if (completion == LoginCompletion.Completed)
            {
                // Conditional rehash: requires the expected hash and version, so it can never
                // overwrite a password that changed concurrently, and it never bumps the version.
                if (check == PasswordCheckResult.SuccessRehashNeeded && user.PasswordHash is not null)
                    await _userRepository.TryRehashPasswordAsync(
                        user.Id, user.PasswordHash, user.SecurityVersion, _hasher.Hash(password), now, ct);

                // Second authoritative guard: the guarded insertion re-checks the user row under
                // a lock held through the token insert. A credential change or lockout that lands
                // after the login transition stops here — no session and no token row are produced.
                // T5 remember-me: absent/null keeps the historic persistent
                // cookie; only an explicit false makes the family
                // session-only.
                var issuance = await _sessions.IssueForLoginAsync(
                    user, user.SecurityVersion,
                    persistent: request.RememberMe ?? true,
                    purpose: RefreshTokenPurposes.Tenant, ct: ct);

                if (issuance.IsFailure)
                {
                    _logger.LogInformation(
                        "Session issuance refused for user {UserId}: the account changed during login.", user.Id);
                    await _audit.RecordAsync(IdentityAuditEventTypes.LoginFailed, user.Id, attemptedIdentifier, ct);
                    return IdentityErrors.InvalidCredentials;
                }

                await _audit.RecordAsync(IdentityAuditEventTypes.LoginSucceeded, user.Id, attemptedIdentifier, ct);
                return issuance;
            }

            if (completion is LoginCompletion.VersionConflict or LoginCompletion.UserMissing)
            {
                // Stale credential: the password or account state moved on after the read. This is
                // not a wrong password, so it must not be counted as a failed attempt.
                _logger.LogInformation("Login rejected for user {UserId}: credentials changed during login.", user.Id);
                await _audit.RecordAsync(IdentityAuditEventTypes.LoginFailed, user.Id, attemptedIdentifier, ct);
                return IdentityErrors.InvalidCredentials;
            }

            // Inactive or locked: the account became inactive or locked after the credential read.
            // The failed attempts that caused the lockout already incremented the counter.
            // Do NOT increment again here.
            _logger.LogInformation("Login failed for user {UserId}: account inactive or locked.", user.Id);
            if (completion == LoginCompletion.Locked)
            {
                await _audit.RecordAsync(IdentityAuditEventTypes.LoginLocked, user.Id, attemptedIdentifier, ct);
                return IdentityErrors.InvalidCredentials;
            }

            // For inactive accounts, record the failed attempt (per lockout policy).
            await RegisterFailedAttemptWithAuditAsync(user, attemptedIdentifier, now, ct);
            return IdentityErrors.InvalidCredentials;
        }

        // Wrong password, or an inactive account: recorded by the atomic failed-login transition.
        // Every failed request calls this (or the locked-account branch above, when it observed
        // the lockout first), so no increment is lost: PostgreSQL row locks serialize the
        // UPDATEs and each one reads the current counter value.
        await RegisterFailedAttemptWithAuditAsync(user, attemptedIdentifier, now, ct);

        _logger.LogInformation("Login failed for user {UserId}.", user.Id);

        return IdentityErrors.InvalidCredentials;
    }

    /// <summary>
    /// Registers one failed attempt through the atomic transition, persists the
    /// LoginFailed event, and — when that transition established the lockout —
    /// the LockoutTriggered event. The account was not locked when this attempt
    /// was evaluated, so a lockout that exists on the re-read was established by
    /// this attempt or a concurrent one landing in the same window; either way
    /// the transition itself is the forensic fact. The re-read only labels it —
    /// the counter/lockout decision was already made atomically by the update.
    /// </summary>
    private async Task RegisterFailedAttemptWithAuditAsync(
        User user, string attemptedIdentifier, DateTime now, CancellationToken ct)
    {
        await _userRepository.RegisterFailedLoginAttemptAsync(
            user.Id, now, lockoutEnd: now.AddMinutes(_lockoutOptions.DurationMinutes), threshold: _lockoutOptions.Threshold, ct);

        await _audit.RecordAsync(IdentityAuditEventTypes.LoginFailed, user.Id, attemptedIdentifier, ct);

        // Labelling only: a failure here must not turn the (already failed) login
        // into an exception, so the re-read is guarded like the recorder itself.
        try
        {
            var current = await _userRepository.FindByIdAsync(user.Id, ct);
            if (current?.LockoutEnd is { } lockoutEnd && lockoutEnd > now)
                await _audit.RecordAsync(IdentityAuditEventTypes.LockoutTriggered, user.Id, attemptedIdentifier, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Lockout labelling after a failed login failed for user {UserId}.", user.Id);
        }
    }

    public async Task<IdentityResult<LoginResponse>> RefreshAsync(RefreshTokenRequest request, CancellationToken ct = default)
    {
        var rawToken = request.RefreshToken;

        var refreshValidation = await _refreshTokenValidator.ValidateAsync(request, ct);
        if (!refreshValidation.IsValid)
            return IdentityErrors.InvalidRefreshToken;

        var tokenHash = _tokens.HashRefreshToken(rawToken.Trim());

        var token = await _refreshTokenRepository.FindByHashWithUserAsync(tokenHash, ct);

        if (token is null)
            return IdentityErrors.InvalidRefreshToken;

        // T5 cross-purpose guard: a platform-purpose family never
        // refreshes on the tenant surface (and is not revoked for being
        // presented here — refusal only, so neither surface can kill the
        // other's session by presenting its token).
        if (!string.Equals(token.Purpose, RefreshTokenPurposes.Tenant, StringComparison.Ordinal))
            return IdentityErrors.InvalidRefreshToken;

        var now = Now();

        // A revoked token is NOT adjudicated here. Rotation (TryRotateAsync) is the single place
        // that decides what a revoked token means, because only it sees the revoked reason and
        // timestamp atomically: a token revoked as Rotated within RefreshReuseGraceSeconds is a
        // benign concurrent rotation (family stays alive); anything else is replay and revokes
        // the family there. A blanket check here would make that grace unreachable.

        // Audit A-06: an expired REVOKED token still goes through rotation
        // adjudication — replaying a rotated token after its own expiry is
        // exactly the theft signal family revocation exists for. Only an
        // expired never-revoked token short-circuits here. Rotation never
        // issues on this path (replay/concurrent-rotation both refuse).
        if (token.ExpiresAt <= now && token.RevokedAt is null)
            return IdentityErrors.InvalidRefreshToken;

        if (!token.User.IsActive)
        {
            await _refreshTokenRepository.RevokeAllForUserAsync(
                token.UserId, RefreshTokenRevokedReasons.UserDeactivated, now, ct);
            return IdentityErrors.InvalidRefreshToken;
        }

        if (_emailOptions.RequireConfirmedEmail && !token.User.EmailConfirmed)
        {
            await _refreshTokenRepository.RevokeAllForUserAsync(
                token.UserId, RefreshTokenRevokedReasons.EmailNotConfirmed, now, ct);
            return IdentityEmailErrors.EmailNotConfirmed;
        }

        // Atomic rotation: revoke the old token and issue the new one in a single transaction
        // with user-row guard. This eliminates the window between revoke and issue where a
        // concurrent request could replay the token. The rotation fails if:
        // - User became inactive or security version changed (credential change, deactivation)
        // - Old token was already revoked (replay detected)
        // - Database constraint violation on new token insert
        // Preserve the original session start time so RefreshTokenAbsoluteDays cannot be bypassed by refreshing.
        var issuance = await _sessions.RotateAsync(
            token.User,
            token.User.SecurityVersion,
            token.Id,
            token.FamilyId,
            familyStartedAt: token.FamilyStartedAt ?? token.CreatedAt,
            // T5: rotation preserves the family's remember-me mode.
            persistent: token.Persistent,
            purpose: RefreshTokenPurposes.Tenant,
            ct: ct);

        if (issuance.IsFailure)
        {
            // AUTH-BE-01: a benign concurrent rotation inside the grace
            // window is a retryable 409, never the session-ending 401.
            // Replay and guard failures stay InvalidRefreshToken.
            return issuance.Error!.Code == IdentityErrors.RefreshConcurrent.Code
                ? IdentityErrors.RefreshConcurrent
                : IdentityErrors.InvalidRefreshToken;
        }

        return issuance;
    }

    public async Task<Common.IdentityResult> LogoutAsync(RefreshTokenRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            return Common.IdentityResult.Success();

        var tokenHash = _tokens.HashRefreshToken(request.RefreshToken.Trim());

        // Find the token so we can revoke its entire family. Signing out twice, or with an
        // unknown token, is not an error.
        var token = await _refreshTokenRepository.FindByHashWithUserAsync(tokenHash, ct);
        // T5: tenant logout revokes tenant families only — a
        // platform-purpose token presented here is a no-op, never a way
        // to end the platform session from the tenant surface.
        if (token is not null
            && string.Equals(token.Purpose, RefreshTokenPurposes.Tenant, StringComparison.Ordinal))
        {
            await _refreshTokenRepository.RevokeAllInFamilyAsync(
                token.FamilyId, RefreshTokenRevokedReasons.Logout, Now(), ct);
        }

        return Common.IdentityResult.Success();
    }

    public async Task<IdentityResult<UserDto>> GetCurrentUserAsync(CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;

        var user = await _userRepository.FindByIdAsync(userId, ct);

        if (user is null || !user.IsActive)
            return IdentityErrors.NotAuthenticated;

        return Common.IdentityResult.Success(IdentityMapper.ToDto(user));
    }

    public async Task<IdentityResult<UserDto>> UpdateProfileAsync(UpdateProfileRequest request, CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;

        var validation = await _updateProfileValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return IdentityErrors.Validation(validation);

        var user = await _userRepository.FindForUpdateAsync(userId, ct);
        if (user is null || !user.IsActive)
            return IdentityErrors.NotAuthenticated;

        DisplayNameValidator.Validate(request.DisplayName, out var cleaned);
        user.DisplayName = cleaned;
        user.UpdatedAt = Now();
        if (!await _userRepository.UpdateAsync(user, ct))
            return IdentityErrors.Conflict("The account was changed by another request. Please try again.");

        // B9: self-service profile edits are audited like every other
        // account change (the platform My-profile dialog included).
        await _audit.RecordAsync(IdentityAuditEventTypes.ProfileUpdated, userId, null, ct);

        return Common.IdentityResult.Success(IdentityMapper.ToDto(user));
    }

    public async Task<Common.IdentityResult> ChangePasswordAsync(ChangePasswordRequest request, CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;

        var user = await _userRepository.FindByIdAsync(userId, ct);

        if (user is null || !user.IsActive)
            return IdentityErrors.NotAuthenticated;

        // Google-only account (no password yet): change-password
        // refuses outright (security review P1-2). A session alone
        // is NOT proof enough to mint the first password — a
        // stolen session could then unlink Google and lock the
        // owner out. The only first-password path is the
        // verified-email reset flow ('Forgot password'), which is
        // what the settings UI already presents.
        if (user.PasswordHash is null)
        {
            await _audit.RecordAsync(
                IdentityAuditEventTypes.CredentialChangeRejected, userId, null, ct);
            return IdentityErrors.FirstPasswordViaEmailReset;
        }

        // Shape validation after the authentication gate above: current-password
        // failures map to WrongCurrentPassword (the answer the length check here
        // used to produce), new-password failures to the validation error.
        var changeValidation = await _changePasswordValidator.ValidateAsync(request, ct);
        if (!changeValidation.IsValid)
        {
            return changeValidation.Errors.Any(e => e.PropertyName == nameof(ChangePasswordRequest.CurrentPassword))
                ? IdentityErrors.WrongCurrentPassword
                : IdentityErrors.Validation(changeValidation);
        }

        var currentPassword = request.CurrentPassword ?? string.Empty;

        if (_hasher.Verify(user.PasswordHash, currentPassword) == PasswordCheckResult.Failed)
        {
            // Audit A-08: wrong current-password guesses count toward the
            // same account lockout as failed logins — a stolen access token
            // must not get unlimited distributed guesses at the password.
            var failNow = Now();
            await _userRepository.RegisterFailedLoginAttemptAsync(
                userId, failNow, failNow.AddMinutes(_lockoutOptions.DurationMinutes),
                _lockoutOptions.Threshold, ct);
            await _audit.RecordAsync(IdentityAuditEventTypes.CredentialChangeRejected, userId, null, ct);
            return IdentityErrors.WrongCurrentPassword;
        }

        // The validator already applied PasswordPolicy's required/length rules and
        // the different-from-current rule. The one policy comparison it cannot make
        // — the new password must not equal the account's email — needs the loaded
        // user, so only that comparison stays here (PasswordPolicy.Validate's
        // email-equality message, verbatim).
        if (string.Equals(request.NewPassword?.Trim(), user.Email?.Trim(), StringComparison.OrdinalIgnoreCase))
            return IdentityErrors.Validation("The password must not be the same as the email address.");

        var now = Now();

        // One atomic, version-guarded credential transition: the password update, the security
        // version increment and the revocation of every session commit together. If the account
        // changed after the read (a concurrent change, reset or deactivation), the conditional
        // update matches zero rows and this call fails without applying anything.
        var changed = await _userRepository.TryChangePasswordAsync(
            userId,
            user.PasswordHash,
            user.SecurityVersion,
            _hasher.Hash(request.NewPassword),
            now,
            bumpSecurityVersion: true,
            revokeSessions: true,
            ct);

        if (changed != CredentialUpdateResult.Updated)
        {
            _logger.LogInformation(
                "Password change for user {UserId} rejected: the account changed concurrently.", userId);
            await _audit.RecordAsync(IdentityAuditEventTypes.CredentialChangeRejected, userId, null, ct);
            return IdentityErrors.Conflict("The account was changed by another request. Please try again.");
        }

        _cache?.Remove(SecurityVersionCacheKeys.For(userId));
        return Common.IdentityResult.Success();
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}