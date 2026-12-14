using CoreKit.Identity.Common;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using FluentValidation;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Services;

public sealed class RegistrationService : IRegistrationService
{
    private readonly IUserRepository _users;
    private readonly IPasswordHasher _hasher;
    private readonly IIdentityBackgroundWork _work;
    private readonly IdentityRegistrationOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<RegistrationService> _logger;
    private readonly IValidator<RegisterRequest> _validator;
    private readonly IMemoryCache? _cache;

    /// <summary>Review R3 (M-6): at most one holder-notification per
    /// account per cooldown window, so distributed duplicate-registration
    /// attempts cannot mail-bomb the holder. In-memory like the captcha
    /// counters (multi-instance accuracy is bounded by the per-IP auth
    /// rate limit on each instance).</summary>
    internal static readonly TimeSpan HolderNoticeCooldown = TimeSpan.FromHours(24);

    public RegistrationService(
        IUserRepository users,
        IPasswordHasher hasher,
        IIdentityBackgroundWork work,
        IOptions<IdentityRegistrationOptions> options,
        TimeProvider time,
        ILogger<RegistrationService> logger,
        IValidator<RegisterRequest> validator,
        IMemoryCache? cache = null)
    {
        _users = users;
        _hasher = hasher;
        _work = work;
        _options = options.Value;
        _time = time;
        _logger = logger;
        _validator = validator;
        _cache = cache;
    }

    public async Task<Common.IdentityResult> RegisterAsync(RegisterRequest request, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return IdentityErrors.NotFound("Registration");

        var validation = await _validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return IdentityErrors.Validation(validation.Errors[0].ErrorMessage);

        var email = request.Email.Trim();
        var normalizedMobile = MobileValidator.Normalize(request.Mobile)!;

        var displayName = request.DisplayName.Trim();

        // Timing-equalized account-existence check.
        // The expensive password hash (PBKDF2, ~210k iterations) is computed for BOTH the
        // "already registered" and "new account" paths before the duplicate lookup, so the two
        // outcomes cost the same and response time cannot be used to enumerate accounts.
        // Do NOT move the duplicate check above the hash: that would let existing emails short-circuit
        // before the hash and respond measurably faster, creating an enumeration oracle.
        var passwordHash = _hasher.Hash(request.Password);

        var normalizedEmail = IdentityNormalizer.NormalizeEmail(email);
        if (await _users.EmailExistsAsync(normalizedEmail, ct: ct))
        {
            // Never reveal that an e-mail address is registered (A-03/A-13:
            // silent success + holder notified out of band). If the existing
            // active account is still unconfirmed, resend a verification link
            // (subject to EmailVerification resend cooldown) instead of telling
            // the holder to sign in with an unconfirmed account.
            _logger.LogInformation("Registration ignored: email already in use.");
            var existing = await _users.FindByNormalizedEmailAsync(normalizedEmail, ct);
            if (existing is { IsActive: true, EmailConfirmed: false })
            {
                var existingId = existing.Id;
                _work.TryEnqueue(async (sp, token) =>
                {
                    var verifier = sp.GetRequiredService<IEmailVerificationService>();
                    if (verifier is EmailVerificationService svc)
                        await svc.SendForResendAsync(existingId, token);
                    else
                        await verifier.SendAsync(existingId, token);
                });
            }
            else
            {
                NotifyHolder(existing);
            }
            return Common.IdentityResult.Success();
        }

        if (await _users.MobileExistsAsync(normalizedMobile, ct: ct))
        {
            // Audit A-03: a different account holds this mobile. The default
            // answer is the SAME silent success as a duplicate email — any
            // distinct status/body is itself the enumeration oracle for
            // registered mobiles (login identifiers). Only the explicit
            // RevealMobileConflict opt-in answers a distinct 409.
            _logger.LogInformation("Registration ignored: mobile already in use by a different account.");
            NotifyHolder(await _users.FindByNormalizedMobileAsync(normalizedMobile, ct));
            return _options.RevealMobileConflict
                ? IdentityErrors.Conflict(
                    "This mobile number is already registered. Sign in, or reset your password if you have forgotten it.")
                : Common.IdentityResult.Success();
        }

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            NormalizedEmail = normalizedEmail,
            Mobile = normalizedMobile,
            NormalizedMobile = normalizedMobile,
            PasswordHash = passwordHash,
            DisplayName = displayName,
            IsActive = true,
            EmailConfirmed = false,
            CreatedAt = _time.GetUtcNow().UtcDateTime
        };

        if (!await _users.CreateAsync(user, ct))
        {
            // Lost a race with a concurrent registration for the same email/mobile.
            _logger.LogInformation("Registration ignored: concurrent duplicate.");
            return Common.IdentityResult.Success();
        }

        var userId = user.Id;
        var queued = _work.TryEnqueue(async (sp, token) =>
        {
            var sent = await sp.GetRequiredService<IEmailVerificationService>().SendAsync(userId, token);
            if (sent.IsFailure)
                _logger.LogWarning(
                    "Verification email for new user {UserId} was not sent: {Code}.", userId, sent.Error!.Code);
        });

        if (!queued)
            _logger.LogWarning(
                "Verification email for new user {UserId} could not be queued; the user can use resend-verification.",
                userId);

        _logger.LogInformation("User {UserId} registered; waiting for email verification.", userId);
        return Common.IdentityResult.Success();
    }

    /// <summary>Audit A-13: holder notification, off the request path so
    /// timing cannot distinguish duplicate from fresh registration.</summary>
    private void NotifyHolder(User? holder)
    {
        if (holder is null) return;
        // M-6 per-holder cooldown: first notice in the window sends,
        // repeats are silently dropped (response shape unchanged).
        if (_cache is not null)
        {
            var key = $"registration_holder_notice:{holder.Id:N}";
            if (_cache.TryGetValue(key, out _)) return;
            _cache.Set(key, true, HolderNoticeCooldown);
        }
        _work.TryEnqueue(async (sp, token) =>
            await sp.GetRequiredService<IIdentityEmailSender>()
                .SendRegistrationAttemptNoticeAsync(holder.Id, holder.Email, holder.DisplayName, token));
    }
}
