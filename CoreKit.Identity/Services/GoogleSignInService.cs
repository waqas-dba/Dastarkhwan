using CoreKit.FeatureFlags.Contracts;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Models;
using CoreKit.Identity.Repositories;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Services;

/// <summary>
/// "Continue with Google" for business (tenant) accounts only
/// (owner-approved 2026-12-21, design §5/§6). Authorization-code +
/// PKCE redirect on the central domain; the account key is the
/// Google sub, never email; an email match NEVER auto-links;
/// linking needs an authenticated session plus password re-entry;
/// new identities complete mobile collection before any account
/// exists; Google-only accounts have a nullable password hash.
/// Sessions come only from the existing SessionIssuer (tenant
/// purpose, dk_refresh cookie, remember-me from state).
///
/// All Google-table access runs in the RLS system scope: these
/// tables carry a system/platform-only policy (migration-recorded
/// D-033 decision) and the flow runs before any tenant context
/// exists. Logs/audit carry outcome + user id only — never codes,
/// tokens, subjects or full emails.
/// </summary>
public sealed class GoogleSignInService : IGoogleSignInService
{
    /// <summary>Flag evaluation scope for a pre-tenant sign-in: the
    /// fixed platform scope id (literal parity with Access's
    /// AccessScope.PlatformId; Identity may not reference Access
    /// for one constant — the PlatformScopeItemKey precedent).
    /// Kill switch / Disabled / environment legs bind; Released
    /// with default-on enables for everyone; Preview assigned
    /// businesses cannot include a not-yet-authenticated user, so
    /// effective rollout is Nobody -> Everyone.</summary>
    internal static readonly Guid FlagScopeId =
        Guid.Parse("00000000-0000-0000-0000-000000000001");

    private static readonly TimeSpan AuthStateLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CompletionLifetime = TimeSpan.FromMinutes(30);

    /// <summary>Mobile-completion attempts per pending record
    /// (security review P1-3): the generic conflict answer is a
    /// registered-mobile oracle bit, so each Google round trip
    /// buys at most this many probes before the record is
    /// consumed and the person starts again.</summary>
    internal const int MaxCompletionAttempts = 3;

    private readonly IdentityDbContext _db;
    private readonly IUserRepository _users;
    private readonly IGoogleOidcClient _google;
    private readonly ISessionIssuer _sessions;
    private readonly IPasswordHasher _hasher;
    private readonly ICurrentUserService _currentUser;
    private readonly GoogleSignInOptions _options;
    private readonly IdentityEmailVerificationOptions _emailOptions;
    private readonly IdentityLockoutOptions _lockoutOptions;
    private readonly TimeProvider _time;
    private readonly ILogger<GoogleSignInService> _logger;
    private readonly IIdentityAuditRecorder _audit;
    private readonly IFeatureFlagEvaluator? _flags;
    private readonly IIdentitySystemScope? _systemScope;
    private readonly IEmailVerificationService? _verifier;
    private readonly ILoginRiskGate? _risk;
    private readonly IMemoryCache? _cache;
    private readonly byte[] _pkceKey;

    public GoogleSignInService(
        IdentityDbContext db,
        IUserRepository users,
        IGoogleOidcClient google,
        ISessionIssuer sessions,
        IPasswordHasher hasher,
        ICurrentUserService currentUser,
        IOptions<GoogleSignInOptions> options,
        IOptions<IdentityEmailVerificationOptions> emailOptions,
        IOptions<IdentityLockoutOptions> lockoutOptions,
        IOptions<JwtOptions> jwtOptions,
        TimeProvider time,
        ILogger<GoogleSignInService> logger,
        IIdentityAuditRecorder? audit = null,
        IFeatureFlagEvaluator? flags = null,
        IIdentitySystemScope? systemScope = null,
        IEmailVerificationService? verifier = null,
        ILoginRiskGate? risk = null,
        IMemoryCache? cache = null)
    {
        _db = db;
        _users = users;
        _google = google;
        _sessions = sessions;
        _hasher = hasher;
        _currentUser = currentUser;
        _options = options.Value;
        _emailOptions = emailOptions.Value;
        _lockoutOptions = lockoutOptions.Value;
        _time = time;
        _logger = logger;
        _audit = audit ?? NoOpIdentityAuditRecorder.Instance;
        _flags = flags;
        _systemScope = systemScope;
        _verifier = verifier;
        _risk = risk;
        _cache = cache;
        // PKCE verifiers are derived, never stored: HMAC over the
        // presented state with a purpose-labelled key derived from
        // the JWT signing key (PasswordResetTokenProtector pattern).
        _pkceKey = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(jwtOptions.Value.SigningKey),
            Encoding.UTF8.GetBytes("dk-identity-google-pkce-v1"));
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (!_options.IsConfigured || _flags is null)
            return false;
        try
        {
            return await _flags.IsEnabledAsync(
                KnownFeatureFlags.IdentityGoogleSignIn, FlagScopeId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                "Google sign-in flag could not be evaluated ({ErrorKind}); refusing.",
                ex.GetType().Name);
            return false;
        }
    }

    public async Task<GoogleStartResult?> StartAsync(
        string? intent, bool rememberMe, string? returnTo, CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
            return null;
        var normalizedIntent = intent?.Trim().ToLowerInvariant();
        if (normalizedIntent is not ("login" or "register"))
            return null;

        using var system = _systemScope?.EnterSystem();
        var now = Now();
        var state = OpaqueToken.Generate(32);
        var nonce = DerivedNonce(state);
        // Browser binding (security review P1-1, the ASP.NET Core
        // OIDC correlation-cookie pattern): a fresh opaque token
        // rides an HttpOnly SameSite=Lax cookie set by the start
        // endpoint; only its hash is stored, bound into this
        // pending record. The callback refuses any state that
        // arrives without the same browser's cookie, so a captured
        // callback URL cannot sign a victim in as the attacker.
        var correlation = OpaqueToken.Generate(32);
        _db.PendingExternalRegistrations.Add(new PendingExternalRegistration
        {
            Id = Guid.NewGuid(),
            Kind = PendingExternalKinds.Auth,
            Provider = ExternalLoginProviders.Google,
            Intent = normalizedIntent,
            StateHash = OpaqueToken.Hash(state),
            NonceHash = OpaqueToken.Hash(nonce),
            BrowserBindingHash = OpaqueToken.Hash(correlation),
            RememberMe = rememberMe,
            ReturnTo = GoogleSignInRules.SafeReturnTo(returnTo),
            CreatedAtUtc = now,
            ExpiresAtUtc = now.Add(AuthStateLifetime),
        });
        await _db.SaveChangesAsync(ct);
        return new GoogleStartResult(
            _google.BuildAuthorizationUrl(
                state, nonce, GoogleSignInRules.CodeChallenge(PkceVerifier(state))),
            correlation);
    }

    /// <summary>Nonce derived from state (same HMAC family as the
    /// PKCE verifier): the authorization URL can be rebuilt at the
    /// link-resume step without storing the raw nonce.</summary>
    private string DerivedNonce(string state)
        => WebEncoders.Base64UrlEncode(
            HMACSHA256.HashData(_pkceKey, Encoding.UTF8.GetBytes("nonce:" + state)));

    private string PkceVerifier(string state)
        => WebEncoders.Base64UrlEncode(
            HMACSHA256.HashData(_pkceKey, Encoding.UTF8.GetBytes("pkce:" + state)));

    public async Task<GoogleCallbackResult> CallbackAsync(
        string? code, string? state, string? error,
        string? correlationToken, string? refreshToken,
        CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
            return new GoogleCallbackResult(GoogleCallbackOutcome.NotAvailable);

        using var system = _systemScope?.EnterSystem();
        var now = Now();

        // Browser binding first (P1-1): peek the pending record
        // and verify the correlation cookie BEFORE consuming, so
        // a callback replayed into another browser (login/link
        // CSRF) refuses without burning the legitimate flow.
        var peeked = await FindByStateAsync(state, now, ct);
        if (peeked is null || !BindingMatches(peeked, correlationToken))
        {
            await _audit.RecordAsync(IdentityAuditEventTypes.GoogleLoginFailed, null, null, ct);
            return new GoogleCallbackResult(
                GoogleCallbackOutcome.Failed, peeked?.Intent, peeked?.ReturnTo);
        }

        // Link callback: the same signed-in session that proved
        // the password must still be present (refresh cookie ->
        // active tenant family for the bound user). A link state
        // alone, even with the correlation cookie, never links.
        if (peeked.Kind == PendingExternalKinds.Link
            && !await SessionMatchesUserAsync(refreshToken, peeked.LinkUserId, now, ct))
        {
            await _audit.RecordAsync(
                IdentityAuditEventTypes.GoogleLoginFailed, peeked.LinkUserId, null, ct);
            return new GoogleCallbackResult(
                GoogleCallbackOutcome.Failed, peeked.Intent, peeked.ReturnTo);
        }

        // Consume the state record atomically BEFORE the exchange:
        // single-use even when the exchange then fails, so a
        // replayed callback URL can never redeem twice.
        var pending = await ConsumeByStateAsync(state, now, ct);
        if (pending is null)
        {
            await _audit.RecordAsync(IdentityAuditEventTypes.GoogleLoginFailed, null, null, ct);
            return new GoogleCallbackResult(GoogleCallbackOutcome.Failed);
        }

        if (!string.IsNullOrWhiteSpace(error) || string.IsNullOrWhiteSpace(code))
        {
            var cancelled = string.Equals(error, "access_denied", StringComparison.Ordinal);
            await _audit.RecordAsync(IdentityAuditEventTypes.GoogleLoginFailed, null, null, ct);
            return new GoogleCallbackResult(
                cancelled ? GoogleCallbackOutcome.Cancelled : GoogleCallbackOutcome.Failed,
                pending.Intent, pending.ReturnTo);
        }

        var identity = await _google.ExchangeCodeAsync(
            code.Trim(), PkceVerifier(state!), pending.NonceHash!, ct);
        if (identity is null)
        {
            await _audit.RecordAsync(IdentityAuditEventTypes.GoogleLoginFailed, null, null, ct);
            return new GoogleCallbackResult(
                GoogleCallbackOutcome.Failed, pending.Intent, pending.ReturnTo);
        }

        return pending.Kind == PendingExternalKinds.Link
            ? await CompleteLinkAsync(pending, identity, now, ct)
            : await CompleteAuthAsync(pending, identity, now, ct);
    }

    private async Task<PendingExternalRegistration?> FindByStateAsync(
        string? state, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(state) || state.Length > 512)
            return null;
        var stateHash = OpaqueToken.Hash(state.Trim());
        return await _db.PendingExternalRegistrations
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.StateHash == stateHash
                && p.ConsumedAtUtc == null
                && p.ExpiresAtUtc > now
                && (p.Kind == PendingExternalKinds.Auth || p.Kind == PendingExternalKinds.Link), ct);
    }

    /// <summary>Constant-time correlation-cookie check against
    /// the hash bound into the pending record at start/link.
    /// Records without a binding (none are minted any more) and
    /// missing/oversized cookies refuse — fail closed.</summary>
    private static bool BindingMatches(
        PendingExternalRegistration pending, string? correlationToken)
    {
        if (pending.BrowserBindingHash is null
            || string.IsNullOrWhiteSpace(correlationToken)
            || correlationToken.Length > 512)
            return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(OpaqueToken.Hash(correlationToken.Trim())),
            Encoding.UTF8.GetBytes(pending.BrowserBindingHash));
    }

    /// <summary>Same-session check for the link legs: the
    /// dk_refresh cookie must name a live (unrevoked, unexpired)
    /// tenant-purpose family belonging to the bound user. The
    /// top-level Google redirect carries no bearer token, so the
    /// refresh cookie is the session proof — exactly the cookie
    /// the password-proved POST /link browser already held.</summary>
    private async Task<bool> SessionMatchesUserAsync(
        string? refreshToken, Guid? userId, DateTime now, CancellationToken ct)
    {
        if (userId is not { } expected
            || string.IsNullOrWhiteSpace(refreshToken) || refreshToken.Length > 512)
            return false;
        var tokenHash = OpaqueToken.Hash(refreshToken.Trim());
        return await _db.RefreshTokens.AsNoTracking().AnyAsync(
            r => r.TokenHash == tokenHash
                 && r.UserId == expected
                 && r.Purpose == RefreshTokenPurposes.Tenant
                 && r.RevokedAt == null
                 && r.ExpiresAt > now, ct);
    }

    private async Task<PendingExternalRegistration?> ConsumeByStateAsync(
        string? state, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(state) || state.Length > 512)
            return null;
        var stateHash = OpaqueToken.Hash(state.Trim());
        var affected = await _db.PendingExternalRegistrations
            .Where(p => p.StateHash == stateHash
                && p.ConsumedAtUtc == null
                && p.ExpiresAtUtc > now
                && (p.Kind == PendingExternalKinds.Auth || p.Kind == PendingExternalKinds.Link))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ConsumedAtUtc, (DateTime?)now), ct);
        if (affected == 0)
            return null;
        return await _db.PendingExternalRegistrations
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.StateHash == stateHash, ct);
    }

    private async Task<GoogleCallbackResult> CompleteAuthAsync(
        PendingExternalRegistration pending, GoogleIdentity identity, DateTime now,
        CancellationToken ct)
    {
        // Returning linked user: keyed by sub, never email.
        var link = await _db.ExternalLogins
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.Provider == ExternalLoginProviders.Google
                     && x.ProviderSubject == identity.Subject, ct);
        if (link is not null)
            return await SignInLinkedAsync(pending, identity, link, now, ct);

        // Unknown sub + email matches an existing account: NEVER
        // auto-link (pre-hijacking). Plain guidance to sign in with
        // the password and connect Google from settings.
        var normalizedEmail = IdentityNormalizer.NormalizeEmail(identity.Email);
        var existing = await _users.FindByNormalizedEmailAsync(normalizedEmail, ct);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Google sign-in refused for user {UserId}: email matches an unlinked account.",
                existing.Id);
            await _audit.RecordAsync(
                IdentityAuditEventTypes.GoogleLinkConflict, existing.Id, null, ct);
            return new GoogleCallbackResult(
                GoogleCallbackOutcome.ExistingAccount, pending.Intent, pending.ReturnTo);
        }

        // Brand-new identity: pending completion (mobile step)
        // before any account exists.
        var completionToken = OpaqueToken.Generate(32);
        _db.PendingExternalRegistrations.Add(new PendingExternalRegistration
        {
            Id = Guid.NewGuid(),
            Kind = PendingExternalKinds.Complete,
            Provider = ExternalLoginProviders.Google,
            Intent = pending.Intent,
            TokenHash = OpaqueToken.Hash(completionToken),
            ProviderSubject = identity.Subject,
            Email = identity.Email,
            NormalizedEmail = normalizedEmail,
            DisplayName = identity.Name,
            EmailVerified = identity.EmailVerified,
            HostedDomain = identity.HostedDomain,
            RememberMe = pending.RememberMe,
            ReturnTo = pending.ReturnTo,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.Add(CompletionLifetime),
        });
        await _db.SaveChangesAsync(ct);
        return new GoogleCallbackResult(
            GoogleCallbackOutcome.NeedsMobile, pending.Intent, pending.ReturnTo,
            CompletionToken: completionToken);
    }

    private async Task<GoogleCallbackResult> SignInLinkedAsync(
        PendingExternalRegistration pending, GoogleIdentity identity,
        ExternalLogin link, DateTime now, CancellationToken ct)
    {
        var user = await _users.FindByIdAsync(link.UserId, ct);
        if (user is null || !user.IsActive)
        {
            await _audit.RecordAsync(
                IdentityAuditEventTypes.GoogleLoginFailed, link.UserId, null, ct);
            return new GoogleCallbackResult(
                GoogleCallbackOutcome.Failed, pending.Intent, pending.ReturnTo);
        }

        // Same lockout gate as password login, same generic answer.
        if (user.LockoutEnd is { } lockoutEnd && lockoutEnd > now)
        {
            await _audit.RecordAsync(
                IdentityAuditEventTypes.LoginLocked, user.Id, null, ct);
            return new GoogleCallbackResult(
                GoogleCallbackOutcome.Failed, pending.Intent, pending.ReturnTo);
        }

        // Option A: an authoritative Google email matching the
        // account email confirms it; a different Google email
        // never confirms or replaces the account email.
        if (!user.EmailConfirmed
            && GoogleSignInRules.IsEmailAuthoritative(identity)
            && string.Equals(user.NormalizedEmail,
                IdentityNormalizer.NormalizeEmail(identity.Email), StringComparison.Ordinal))
        {
            await _db.Users.Where(u => u.Id == user.Id && !u.EmailConfirmed)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, true), ct);
            user.EmailConfirmed = true;
        }

        if (_emailOptions.RequireConfirmedEmail && !user.EmailConfirmed)
        {
            await _audit.RecordAsync(
                IdentityAuditEventTypes.GoogleLoginFailed, user.Id, null, ct);
            return new GoogleCallbackResult(
                GoogleCallbackOutcome.Failed, pending.Intent, pending.ReturnTo);
        }

        var completion = await _users.TryCompleteSuccessfulLoginAsync(
            user.Id, user.SecurityVersion, now, ct);
        if (completion != LoginCompletion.Completed)
        {
            await _audit.RecordAsync(
                IdentityAuditEventTypes.GoogleLoginFailed, user.Id, null, ct);
            return new GoogleCallbackResult(
                GoogleCallbackOutcome.Failed, pending.Intent, pending.ReturnTo);
        }

        var issuance = await _sessions.IssueForLoginAsync(
            user, user.SecurityVersion,
            persistent: pending.RememberMe,
            purpose: RefreshTokenPurposes.Tenant, ct: ct);
        if (issuance.IsFailure)
        {
            await _audit.RecordAsync(
                IdentityAuditEventTypes.GoogleLoginFailed, user.Id, null, ct);
            return new GoogleCallbackResult(
                GoogleCallbackOutcome.Failed, pending.Intent, pending.ReturnTo);
        }

        // Snapshot refresh (display only; never re-keys the link).
        await _db.ExternalLogins.Where(x => x.Id == link.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.LastLoginAtUtc, (DateTime?)now)
                .SetProperty(x => x.EmailAtLink, identity.Email)
                .SetProperty(x => x.DisplayNameAtLink, identity.Name), ct);

        _risk?.RecordSuccess(user.NormalizedEmail);
        await _audit.RecordAsync(
            IdentityAuditEventTypes.GoogleLoginSucceeded, user.Id, null, ct);
        return new GoogleCallbackResult(
            GoogleCallbackOutcome.SignedIn, pending.Intent, pending.ReturnTo,
            Session: issuance.Value);
    }

    public async Task<IdentityResult<GooglePendingDto>> GetPendingAsync(
        string? completionToken, CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
            return IdentityErrors.GoogleNotAvailable;
        using var system = _systemScope?.EnterSystem();
        var pending = await FindCompletionAsync(completionToken, ct);
        if (pending is null)
            return IdentityErrors.GooglePendingExpired;
        return Common.IdentityResult.Success(new GooglePendingDto(
            pending.Email!,
            pending.DisplayName,
            GoogleSignInRules.IsEmailAuthoritative(ToIdentity(pending))));
    }

    private async Task<PendingExternalRegistration?> FindCompletionAsync(
        string? completionToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(completionToken) || completionToken.Length > 512)
            return null;
        var tokenHash = OpaqueToken.Hash(completionToken.Trim());
        var now = Now();
        return await _db.PendingExternalRegistrations
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.TokenHash == tokenHash
                && p.Kind == PendingExternalKinds.Complete
                && p.ConsumedAtUtc == null
                && p.ExpiresAtUtc > now, ct);
    }

    private static GoogleIdentity ToIdentity(PendingExternalRegistration pending)
        => new(pending.ProviderSubject!, pending.Email!, pending.EmailVerified,
            pending.HostedDomain, pending.DisplayName);

    public async Task<IdentityResult<GoogleCompleteOutcome>> CompleteAsync(
        string? completionToken, GoogleCompleteRequest request, CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
            return IdentityErrors.GoogleNotAvailable;

        using var system = _systemScope?.EnterSystem();
        var pending = await FindCompletionAsync(completionToken, ct);
        if (pending is null)
            return IdentityErrors.GooglePendingExpired;

        var normalizedMobile = MobileValidator.Normalize(request?.Mobile);
        if (normalizedMobile is null)
            return IdentityErrors.Validation(
                "Enter a valid Pakistani mobile number, for example 0300 1234567.");

        var displayName = !string.IsNullOrWhiteSpace(request?.DisplayName)
            ? request.DisplayName.Trim()
            : pending.DisplayName;
        if (string.IsNullOrWhiteSpace(displayName))
            return IdentityErrors.Validation("Enter your name.");
        if (displayName.Length > 200)
            displayName = displayName[..200];

        // Attempt cap (P1-3): every well-formed completion try
        // spends one of MaxCompletionAttempts, counted atomically
        // server-side. Shape-invalid tries above spend nothing
        // (they leak nothing); a conflict at the cap consumes the
        // record below, so probing registered mobiles costs a
        // fresh Google round trip every 3 guesses. Residual: one
        // success/conflict bit per round trip is inherent to
        // user-chosen-mobile signup.
        var attempt = await SpendCompletionAttemptAsync(pending, ct);
        if (attempt is null)
            return IdentityErrors.GooglePendingExpired;

        var identity = ToIdentity(pending);
        var emailConfirmed = GoogleSignInRules.IsEmailAuthoritative(identity);
        var now = Now();
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = pending.Email!,
            NormalizedEmail = pending.NormalizedEmail!,
            Mobile = normalizedMobile,
            NormalizedMobile = normalizedMobile,
            // Google-only account: no password forced at signup.
            PasswordHash = null,
            DisplayName = displayName,
            IsActive = true,
            EmailConfirmed = emailConfirmed,
            CreatedAt = now,
        };

        // One transaction: consume the pending record, create the
        // user and the external-login row. Unique indexes on email,
        // mobile and (provider, sub) are the race authority; any
        // collision answers the one generic conflict.
        var created = await IdentityDbExecution.RunInTransactionAsync(_db, async (tx, innerCt) =>
        {
            var consumed = await _db.PendingExternalRegistrations
                .Where(p => p.Id == pending.Id && p.ConsumedAtUtc == null)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(p => p.ConsumedAtUtc, (DateTime?)now), innerCt);
            if (consumed == 0)
                return false;

            // Sub registered meanwhile (double submit / race): if it
            // now links to an account with this email, that is the
            // same person finishing twice — handled by the caller
            // signing that user in. Any other collision conflicts.
            var racedLink = await _db.ExternalLogins.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Provider == ExternalLoginProviders.Google
                    && x.ProviderSubject == pending.ProviderSubject, innerCt);
            if (racedLink is not null)
                return false;

            if (await _users.EmailExistsAsync(pending.NormalizedEmail!, ct: innerCt)
                || await _users.MobileExistsAsync(normalizedMobile, ct: innerCt))
            {
                await tx.RollbackAsync(innerCt);
                return false;
            }

            _db.Users.Add(user);
            _db.ExternalLogins.Add(new ExternalLogin
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Provider = ExternalLoginProviders.Google,
                ProviderSubject = pending.ProviderSubject!,
                EmailAtLink = pending.Email,
                DisplayNameAtLink = displayName,
                LinkedAtUtc = now,
                LastLoginAtUtc = now,
            });
            try
            {
                await _db.SaveChangesAsync(innerCt);
            }
            catch (DbUpdateException)
            {
                await tx.RollbackAsync(innerCt);
                _db.ChangeTracker.Clear();
                return false;
            }
            await tx.CommitAsync(innerCt);
            return true;
        }, ct);

        if (!created)
        {
            _db.ChangeTracker.Clear();
            // Double-submit of the same completion: the sub now
            // links to the account this pending record created.
            var raced = await _db.ExternalLogins.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Provider == ExternalLoginProviders.Google
                    && x.ProviderSubject == pending.ProviderSubject, ct);
            if (raced is not null)
            {
                var racedUser = await _users.FindByIdAsync(raced.UserId, ct);
                if (racedUser is not null
                    && string.Equals(racedUser.NormalizedEmail, pending.NormalizedEmail,
                        StringComparison.Ordinal))
                    return await IssueCompletionSessionAsync(pending, racedUser, now, ct);
            }
            if (attempt >= MaxCompletionAttempts)
            {
                // Cap reached on a conflict: consume the record so
                // no further probes ride this Google round trip.
                await _db.PendingExternalRegistrations
                    .Where(x => x.Id == pending.Id && x.ConsumedAtUtc == null)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(x => x.ConsumedAtUtc, (DateTime?)now), ct);
            }
            await _audit.RecordAsync(
                IdentityAuditEventTypes.GoogleLinkConflict, null, null, ct);
            return IdentityErrors.GoogleCompletionConflict;
        }

        await _audit.RecordAsync(
            IdentityAuditEventTypes.GoogleRegistrationCompleted, user.Id, null, ct);
        await _audit.RecordAsync(
            IdentityAuditEventTypes.GoogleAccountLinked, user.Id, null, ct);

        if (!emailConfirmed && _verifier is not null)
        {
            // Option A non-authoritative email: Dastarkhwan's own
            // confirmation decides. Queue failure never fails the
            // signup (resend-verification exists), registration parity.
            try
            {
                var sent = await _verifier.SendAsync(user.Id, ct);
                if (sent.IsFailure)
                    _logger.LogWarning(
                        "Verification email for Google user {UserId} was not queued: {Code}.",
                        user.Id, sent.Error!.Code);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex,
                    "Verification email for Google user {UserId} could not be queued ({ErrorKind}).",
                    user.Id, ex.GetType().Name);
            }
        }

        return await IssueCompletionSessionAsync(pending, user, now, ct);
    }

    /// <summary>Atomically spends one completion attempt
    /// (compare-and-swap on the counter, so parallel probes
    /// cannot share a slot). Returns the 1-based attempt number,
    /// or null when the cap is already spent / the record was
    /// consumed meanwhile — the caller answers the plain
    /// start-again error and the record is expired.</summary>
    private async Task<int?> SpendCompletionAttemptAsync(
        PendingExternalRegistration pending, CancellationToken ct)
    {
        for (var spin = 0; spin < 8; spin++)
        {
            var current = await _db.PendingExternalRegistrations.AsNoTracking()
                .Where(x => x.Id == pending.Id && x.ConsumedAtUtc == null)
                .Select(x => (int?)x.CompletionAttempts)
                .FirstOrDefaultAsync(ct);
            if (current is null)
                return null;
            if (current >= MaxCompletionAttempts)
            {
                await _db.PendingExternalRegistrations
                    .Where(x => x.Id == pending.Id && x.ConsumedAtUtc == null)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(x => x.ConsumedAtUtc, (DateTime?)Now()), ct);
                return null;
            }
            var updated = await _db.PendingExternalRegistrations
                .Where(x => x.Id == pending.Id
                            && x.ConsumedAtUtc == null
                            && x.CompletionAttempts == current.Value)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.CompletionAttempts, current.Value + 1), ct);
            if (updated == 1)
                return current.Value + 1;
        }
        return null; // contended beyond reason: fail closed
    }

    private async Task<IdentityResult<GoogleCompleteOutcome>> IssueCompletionSessionAsync(
        PendingExternalRegistration pending, User user, DateTime now, CancellationToken ct)
    {
        // RequireConfirmedEmail + not-yet-confirmed: no session
        // (refresh would revoke it anyway). The client shows the
        // check-your-email state; onboarding stays gated.
        if (_emailOptions.RequireConfirmedEmail && !user.EmailConfirmed)
        {
            return Common.IdentityResult.Success(new GoogleCompleteOutcome(
                new GoogleCompleteResponse
                {
                    Outcome = "check-email",
                    EmailConfirmationRequired = true,
                    RememberMe = pending.RememberMe,
                    ReturnTo = pending.ReturnTo,
                },
                Session: null));
        }

        var issuance = await _sessions.IssueForLoginAsync(
            user, user.SecurityVersion,
            persistent: pending.RememberMe,
            purpose: RefreshTokenPurposes.Tenant, ct: ct);
        if (issuance.IsFailure)
            return IdentityErrors.InvalidCredentials;

        await _audit.RecordAsync(
            IdentityAuditEventTypes.GoogleLoginSucceeded, user.Id, null, ct);
        return Common.IdentityResult.Success(new GoogleCompleteOutcome(
            new GoogleCompleteResponse
            {
                Outcome = "signed-in",
                EmailConfirmationRequired = false,
                RememberMe = pending.RememberMe,
                AccessToken = issuance.Value.AccessToken,
                AccessTokenExpiresAt = issuance.Value.AccessTokenExpiresAt,
                User = issuance.Value.User,
                ReturnTo = pending.ReturnTo,
            },
            issuance.Value));
    }

    public async Task<IdentityResult<GoogleLinkStartOutcome>> StartLinkAsync(
        GoogleLinkRequest request, CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct))
            return IdentityErrors.GoogleNotAvailable;
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;

        using var system = _systemScope?.EnterSystem();
        var user = await _users.FindByIdAsync(userId, ct);
        if (user is null || !user.IsActive)
            return IdentityErrors.NotAuthenticated;
        if (user.PasswordHash is null)
            return IdentityErrors.PasswordNotSet;

        // Proof of ownership: authenticated session PLUS the
        // existing password. Wrong guesses count toward the same
        // lockout as failed logins (change-password precedent).
        if (_hasher.Verify(user.PasswordHash, request?.Password ?? string.Empty)
            == PasswordCheckResult.Failed)
        {
            var failNow = Now();
            await _users.RegisterFailedLoginAttemptAsync(
                userId, failNow, failNow.AddMinutes(_lockoutOptions.DurationMinutes),
                _lockoutOptions.Threshold, ct);
            await _audit.RecordAsync(
                IdentityAuditEventTypes.CredentialChangeRejected, userId, null, ct);
            return IdentityErrors.WrongCurrentPassword;
        }

        var alreadyLinked = await _db.ExternalLogins.AnyAsync(
            x => x.UserId == userId && x.Provider == ExternalLoginProviders.Google, ct);
        if (alreadyLinked)
            return IdentityErrors.GoogleAlreadyLinked;

        var now = Now();
        // Browser binding (P1-1): the correlation token rides
        // only the HttpOnly cookie the endpoint sets on this
        // response — never the response body, never a URL. The
        // OAuth state is DERIVED from it (purpose-labelled HMAC),
        // so the resume leg can rebuild the authorization URL
        // from the cookie alone and no bearer link state exists
        // in browser history or access logs.
        var correlation = OpaqueToken.Generate(32);
        var state = DerivedLinkState(correlation);
        var nonce = DerivedNonce(state);
        // One live link flow per user: a fresh password proof
        // supersedes any earlier unconsumed link record.
        await _db.PendingExternalRegistrations
            .Where(x => x.Kind == PendingExternalKinds.Link
                        && x.LinkUserId == userId
                        && x.ConsumedAtUtc == null)
            .ExecuteUpdateAsync(
                s => s.SetProperty(x => x.ConsumedAtUtc, (DateTime?)now), ct);
        _db.PendingExternalRegistrations.Add(new PendingExternalRegistration
        {
            Id = Guid.NewGuid(),
            Kind = PendingExternalKinds.Link,
            Provider = ExternalLoginProviders.Google,
            Intent = "link",
            StateHash = OpaqueToken.Hash(state),
            NonceHash = OpaqueToken.Hash(nonce),
            BrowserBindingHash = OpaqueToken.Hash(correlation),
            LinkUserId = userId,
            RememberMe = true,
            ReturnTo = GoogleSignInRules.SafeReturnTo(request?.ReturnTo),
            CreatedAtUtc = now,
            ExpiresAtUtc = now.Add(AuthStateLifetime),
        });
        await _db.SaveChangesAsync(ct);
        return Common.IdentityResult.Success(new GoogleLinkStartOutcome(
            new GoogleLinkStartResponse("/identity/auth/google/start?intent=link"),
            correlation));
    }

    /// <summary>Link OAuth state derived from the correlation
    /// cookie token (same HMAC family as nonce/PKCE). Knowing
    /// the state alone redeems nothing: the callback also
    /// requires the cookie and the same signed-in session.</summary>
    private string DerivedLinkState(string correlation)
        => WebEncoders.Base64UrlEncode(
            HMACSHA256.HashData(_pkceKey,
                Encoding.UTF8.GetBytes("link-state:" + correlation)));

    /// <summary>Link-resume leg of GET /google/start?intent=link.
    /// NOT bearer-only (P1-1): the password-proved pending record
    /// is found through the HttpOnly correlation cookie, and the
    /// same signed-in tenant session (refresh cookie) must still
    /// belong to the bound user. No state rides the URL. The
    /// state stays single-use at the callback, which re-verifies
    /// cookie + session.</summary>
    public async Task<string?> ResumeLinkAsync(
        string? correlationToken, string? refreshToken, CancellationToken ct = default)
    {
        if (!await IsAvailableAsync(ct)
            || string.IsNullOrWhiteSpace(correlationToken)
            || correlationToken.Length > 512)
            return null;
        using var system = _systemScope?.EnterSystem();
        var correlation = correlationToken.Trim();
        var now = Now();
        var pending = await _db.PendingExternalRegistrations.AsNoTracking()
            .FirstOrDefaultAsync(
                p => p.BrowserBindingHash == OpaqueToken.Hash(correlation)
                     && p.Kind == PendingExternalKinds.Link
                     && p.ConsumedAtUtc == null
                     && p.ExpiresAtUtc > now, ct);
        if (pending is null
            || !await SessionMatchesUserAsync(refreshToken, pending.LinkUserId, now, ct))
            return null;
        var state = DerivedLinkState(correlation);
        return _google.BuildAuthorizationUrl(state, DerivedNonce(state),
            GoogleSignInRules.CodeChallenge(PkceVerifier(state)));
    }

    private async Task<GoogleCallbackResult> CompleteLinkAsync(
        PendingExternalRegistration pending, GoogleIdentity identity, DateTime now,
        CancellationToken ct)
    {
        GoogleCallbackResult Conflict(Guid? userId) =>
            new(GoogleCallbackOutcome.LinkConflict, pending.Intent, pending.ReturnTo);

        if (pending.LinkUserId is not { } userId)
            return Conflict(null);
        var user = await _users.FindByIdAsync(userId, ct);
        if (user is null || !user.IsActive)
            return Conflict(userId);

        // The sub must be unlinked, the user must hold no Google
        // link yet, and the Google email must not belong to a
        // DIFFERENT account (converging emails never merge).
        var subjectTaken = await _db.ExternalLogins.AnyAsync(
            x => x.Provider == ExternalLoginProviders.Google
                 && x.ProviderSubject == identity.Subject, ct);
        var userLinked = await _db.ExternalLogins.AnyAsync(
            x => x.UserId == userId && x.Provider == ExternalLoginProviders.Google, ct);
        var emailOwner = await _users.FindByNormalizedEmailAsync(
            IdentityNormalizer.NormalizeEmail(identity.Email), ct);
        if (subjectTaken || userLinked || (emailOwner is not null && emailOwner.Id != userId))
        {
            await _audit.RecordAsync(
                IdentityAuditEventTypes.GoogleLinkConflict, userId, null, ct);
            return Conflict(userId);
        }

        var wasUnverified = !user.EmailConfirmed;
        var authoritativeSameEmail = GoogleSignInRules.IsEmailAuthoritative(identity)
            && string.Equals(user.NormalizedEmail,
                IdentityNormalizer.NormalizeEmail(identity.Email), StringComparison.Ordinal);

        var linked = await IdentityDbExecution.RunInTransactionAsync(_db, async (tx, innerCt) =>
        {
            _db.ExternalLogins.Add(new ExternalLogin
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Provider = ExternalLoginProviders.Google,
                ProviderSubject = identity.Subject,
                EmailAtLink = identity.Email,
                DisplayNameAtLink = identity.Name,
                LinkedAtUtc = now,
            });
            try
            {
                await _db.SaveChangesAsync(innerCt);
            }
            catch (DbUpdateException)
            {
                await tx.RollbackAsync(innerCt);
                _db.ChangeTracker.Clear();
                return false;
            }

            // Linking is a credential change: bump secver and revoke
            // every refresh family, so sessions minted before the
            // link (possibly by a pre-hijacker) die. The user signs
            // in again. Unverified existing email = pre-hijacking
            // risk: additionally force a password review/change at
            // next sign-in (MustChangePassword restricts the token
            // to change-password/me until done), because whoever
            // registered that email may not own it. An authoritative
            // Google email matching the account confirms the email.
            await _db.Users.Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion + 1)
                    .SetProperty(u => u.MustChangePassword,
                        u => wasUnverified || u.MustChangePassword)
                    .SetProperty(u => u.EmailConfirmed,
                        u => authoritativeSameEmail || u.EmailConfirmed)
                    .SetProperty(u => u.UpdatedAt, (DateTime?)now), innerCt);
            await RefreshTokenRevocation.RevokeAllForUserAsync(
                _db, userId, RefreshTokenRevokedReasons.GoogleLinkChanged, now, innerCt);
            await tx.CommitAsync(innerCt);
            return true;
        }, ct);

        if (!linked)
        {
            await _audit.RecordAsync(
                IdentityAuditEventTypes.GoogleLinkConflict, userId, null, ct);
            return Conflict(userId);
        }

        // Secver bumped in the transaction: evict the cached
        // validation snapshot too (change-password parity), so a
        // pre-link access token cannot ride the cache window.
        _cache?.Remove(SecurityVersionCacheKeys.For(userId));
        _logger.LogInformation("Google account linked for user {UserId}.", userId);
        await _audit.RecordAsync(
            IdentityAuditEventTypes.GoogleAccountLinked, userId, null, ct);
        return new GoogleCallbackResult(
            GoogleCallbackOutcome.Linked, pending.Intent, pending.ReturnTo);
    }

    public async Task<Common.IdentityResult> UnlinkAsync(
        GoogleUnlinkRequest request, CancellationToken ct = default)
    {
        // Deliberately NOT flag/config gated: removing a credential
        // must stay possible while Google sign-in is switched off.
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;

        using var system = _systemScope?.EnterSystem();
        var user = await _users.FindByIdAsync(userId, ct);
        if (user is null || !user.IsActive)
            return IdentityErrors.NotAuthenticated;

        var link = await _db.ExternalLogins.FirstOrDefaultAsync(
            x => x.UserId == userId && x.Provider == ExternalLoginProviders.Google, ct);
        if (link is null)
            return IdentityErrors.GoogleNotLinked;

        // Last-credential refusal: no password set means Google is
        // the only way in; unlinking would lock the owner out.
        if (user.PasswordHash is null)
            return IdentityErrors.GoogleLastCredential;

        if (_hasher.Verify(user.PasswordHash, request?.Password ?? string.Empty)
            == PasswordCheckResult.Failed)
        {
            var failNow = Now();
            await _users.RegisterFailedLoginAttemptAsync(
                userId, failNow, failNow.AddMinutes(_lockoutOptions.DurationMinutes),
                _lockoutOptions.Threshold, ct);
            await _audit.RecordAsync(
                IdentityAuditEventTypes.CredentialChangeRejected, userId, null, ct);
            return IdentityErrors.WrongCurrentPassword;
        }

        var now = Now();
        await IdentityDbExecution.RunInTransactionAsync(_db, async (tx, innerCt) =>
        {
            await _db.ExternalLogins.Where(x => x.Id == link.Id)
                .ExecuteDeleteAsync(innerCt);
            // Credential change: secver bump + revoke every family.
            // No Google token exists to revoke (none is held).
            await _db.Users.Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion + 1)
                    .SetProperty(u => u.UpdatedAt, (DateTime?)now), innerCt);
            await RefreshTokenRevocation.RevokeAllForUserAsync(
                _db, userId, RefreshTokenRevokedReasons.GoogleLinkChanged, now, innerCt);
            await tx.CommitAsync(innerCt);
            return true;
        }, ct);

        _cache?.Remove(SecurityVersionCacheKeys.For(userId));
        await _audit.RecordAsync(
            IdentityAuditEventTypes.GoogleAccountUnlinked, userId, null, ct);
        return Common.IdentityResult.Success();
    }

    public async Task<IdentityResult<GoogleStatusDto>> GetStatusAsync(
        CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;
        using var system = _systemScope?.EnterSystem();
        var user = await _users.FindByIdAsync(userId, ct);
        if (user is null || !user.IsActive)
            return IdentityErrors.NotAuthenticated;
        var link = await _db.ExternalLogins.AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.UserId == userId && x.Provider == ExternalLoginProviders.Google, ct);
        return Common.IdentityResult.Success(new GoogleStatusDto(
            await IsAvailableAsync(ct),
            link is not null,
            link?.EmailAtLink,
            link?.LinkedAtUtc,
            user.PasswordHash is not null));
    }
}
