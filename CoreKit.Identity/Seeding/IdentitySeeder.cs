using CoreKit.Identity.Constants;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Security;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Seeding;

/// <summary>
/// Safe to run on every startup. It creates what is missing and never removes anything: the first
/// administrator. Platform roles and membership are owned by Access; the seeder only ensures the
/// first Identity user exists with administrator privileges.
/// </summary>
public sealed class IdentitySeeder
{
    private readonly IdentityDbContext _db;
    private readonly IPasswordHasher _hasher;
    private readonly TimeProvider _time;
    private readonly IdentitySeedOptions _options;
    private readonly PlatformTotpOptions _totpOptions;
    private readonly IIdentityAuditRecorder? _audit;
    private readonly ILogger<IdentitySeeder> _logger;

    /// <summary>Minimum length for the operator-generated bootstrap
    /// enrollment token: <c>openssl rand -base64 32</c> yields 44
    /// characters; anything shorter is not the high-entropy one-time
    /// authorization this ceremony requires.</summary>
    internal const int MinBootstrapTokenLength = 32;

    public IdentitySeeder(
        IdentityDbContext db,
        IPasswordHasher hasher,
        TimeProvider time,
        IOptions<IdentitySeedOptions> options,
        ILogger<IdentitySeeder> logger,
        IOptions<PlatformTotpOptions>? totpOptions = null,
        IIdentityAuditRecorder? audit = null)
    {
        _db = db;
        _hasher = hasher;
        _time = time;
        _options = options.Value;
        _logger = logger;
        _totpOptions = totpOptions?.Value ?? new PlatformTotpOptions();
        _audit = audit;
    }

    /// <summary>Creates the first administrator identity from the seed
    /// configuration and returns its id, or null when no identity was
    /// created by THIS call — including when a user with the seed email
    /// already exists (audit A-02: a pre-existing account is never proof
    /// of operator ownership, so the caller must not bootstrap it).</summary>
    public async Task<Guid?> SeedAsync(CancellationToken ct = default)
    {
        var email = _options.AdminEmail?.Trim();
        var mobile = _options.AdminMobile?.Trim();
        var password = _options.AdminPassword;

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
        {
            _logger.LogWarning(
                "Identity has no administrator yet. Set Identity:Seed:AdminEmail and Identity:Seed:AdminPassword to create one.");
            return null;
        }

        if (!EmailValidator.IsValid(email))
            throw new InvalidOperationException("Identity:Seed:AdminEmail is not a valid email address.");

        if (string.IsNullOrWhiteSpace(mobile))
            throw new InvalidOperationException("Identity:Seed:AdminMobile is required to create the first administrator.");

        var normalizedMobile = MobileValidator.Normalize(mobile);

        if (normalizedMobile is null)
            throw new InvalidOperationException("Identity:Seed:AdminMobile is not a valid mobile number.");

        var passwordError = PasswordPolicy.Validate(password, email);

        if (passwordError is not null)
            throw new InvalidOperationException($"Identity:Seed:AdminPassword is not acceptable. {passwordError}");

        // First-admin MFA bootstrap (Phase 2 Lane C): with RequireMfa on
        // (the Production posture, D-145) a freshly seeded admin could
        // neither sign in (not enrolled) nor enroll (enrollment needs an
        // existing platform session or a DIFFERENT admin's token — neither
        // can exist yet). The one-time authorization that breaks the
        // deadlock is operator-generated and supplied only via the
        // environment for this ceremony; refuse to create a
        // half-provisioned, permanently locked-out administrator without
        // it. There is deliberately NO RequireMfa-off window and NO
        // password-only enrollment path (audit A-04 stands).
        var bootstrapToken = _options.MfaEnrollmentToken?.Trim();
        if (_totpOptions.RequireMfa && string.IsNullOrEmpty(bootstrapToken))
            throw new InvalidOperationException(
                "Identity:Seed:MfaEnrollmentToken is required when Identity:PlatformTotp:RequireMfa is on: " +
                "generate a one-time token (openssl rand -base64 32), set Identity__Seed__MfaEnrollmentToken " +
                "for the seed ceremony only, then complete MFA enrollment via " +
                "POST /platform/auth/mfa/setup-with-token (password + token) and remove all seed variables.");
        if (!string.IsNullOrEmpty(bootstrapToken) && bootstrapToken.Length < MinBootstrapTokenLength)
            throw new InvalidOperationException(
                $"Identity:Seed:MfaEnrollmentToken is too short (minimum {MinBootstrapTokenLength} characters). " +
                "Generate a high-entropy one-time token, e.g. openssl rand -base64 32.");

        var normalizedEmail = IdentityNormalizer.NormalizeEmail(email);

        if (await _db.Users.AnyAsync(u => u.NormalizedEmail == normalizedEmail, ct))
        {
            _logger.LogWarning(
                "A user with the seed administrator email already exists; it was NOT created by the seeder and will not be bootstrapped.");
            return null;
        }

        var now = _time.GetUtcNow().UtcDateTime;

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            NormalizedEmail = normalizedEmail,
            Mobile = normalizedMobile,
            NormalizedMobile = normalizedMobile,
            PasswordHash = _hasher.Hash(password),
            DisplayName = _options.AdminDisplayName,
            IsActive = true,
            EmailConfirmed = true,
            // AUTH-PL-04: bootstrap password must be rotated on first use.
            MustChangePassword = _options.MustChangePassword,
            CreatedAt = now
        };

        // Store ONLY the hash of the one-time bootstrap enrollment token
        // (D-102 stored-token standard, exactly like an admin-issued
        // token) with the standard expiry. Consumption is the existing
        // setup-with-token path: atomic single-use claim, then password +
        // platform-membership authentication, then mandatory TOTP
        // confirmation before any platform sign-in can succeed under
        // RequireMfa. The raw token is never persisted or logged.
        var bootstrapTokenIssued = !string.IsNullOrEmpty(bootstrapToken);
        if (bootstrapTokenIssued)
        {
            user.EnrollmentToken = OpaqueToken.Hash(bootstrapToken!);
            var tokenHours = _totpOptions.EnrollmentTokenHours > 0
                ? _totpOptions.EnrollmentTokenHours : 24;
            user.EnrollmentTokenExpiresAt = now.AddHours(tokenHours);
        }

        _db.Users.Add(user);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("The first Identity administrator {UserId} was created.", user.Id);
        if (bootstrapTokenIssued)
        {
            _logger.LogWarning(
                "A one-time MFA enrollment token was provisioned for the first administrator {UserId} " +
                "(expires {ExpiresAt:u}). Ceremony: (1) sign in on the tenant surface and change the " +
                "seed password (AUTH-PL-04 must-change refuses every platform path until rotated; the " +
                "token is preserved), (2) complete enrollment via POST /platform/auth/mfa/setup-with-token " +
                "with the new password + token, (3) confirm the authenticator code, then remove ALL " +
                "Identity__Seed__* variables and restart.",
                user.Id, user.EnrollmentTokenExpiresAt);
            if (_audit is not null)
                await _audit.RecordAsync(
                    IdentityAuditEventTypes.EnrollmentInitiated, user.Id, "bootstrap-seed", ct);
        }
        else
        {
            _logger.LogWarning(
                "No MFA enrollment token was provisioned for the first administrator {UserId} " +
                "(Identity:PlatformTotp:RequireMfa is off). Change the seed password on the tenant " +
                "surface, sign in to the platform and enroll an authenticator before RequireMfa is switched on.",
                user.Id);
        }
        return user.Id;
    }
}
