using CoreKit.Identity.Common;
using CoreKit.Identity.Email;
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
    private readonly IEmailVerificationService _verifier;
    private readonly IIdentityEmailQueue _queue;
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
        IEmailVerificationService verifier,
        IIdentityEmailQueue queue,
        IOptions<IdentityRegistrationOptions> options,
        TimeProvider time,
        ILogger<RegistrationService> logger,
        IValidator<RegisterRequest> validator,
        IMemoryCache? cache = null)
    {
        _users = users;
        _hasher = hasher;
        _verifier = verifier;
        _queue = queue;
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
            return IdentityErrors.Validation(validation);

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
                // CTO-06: resend through the cooldown-guarded path, which now
                // persists to the durable queue inline; failures are logged
                // inside and the answer stays silent success.
                await _verifier.ResendByEmailAsync(
                    new ResendVerificationRequest { Email = existing.Email }, ct);
            }
            else
            {
                await NotifyHolderAsync(existing, ct);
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
            await NotifyHolderAsync(await _users.FindByNormalizedMobileAsync(normalizedMobile, ct), ct);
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
            // Must-fix 5: decoy queue work so this branch's shape matches
            // the fresh-registration branch's verification queueing.
            _logger.LogInformation("Registration ignored: concurrent duplicate.");
            await _queue.PerformDecoyWorkAsync(ct);
            return Common.IdentityResult.Success();
        }

        // CTO-06: queue the verification mail durably before answering, so
        // it survives shutdown/provider outage. A queue failure never fails
        // the registration (the user can use resend-verification).
        try
        {
            var sent = await _verifier.SendAsync(user.Id, ct);
            if (sent.IsFailure)
                _logger.LogWarning(
                    "Verification email for new user {UserId} was not queued: {Code}.",
                    user.Id, sent.Error!.Code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex,
                "Verification email for new user {UserId} could not be queued ({ErrorKind}); " +
                "the user can use resend-verification.", user.Id, ex.GetType().Name);
        }

        _logger.LogInformation("User {UserId} registered; waiting for email verification.", user.Id);
        return Common.IdentityResult.Success();
    }

    /// <summary>Audit A-13: holder notification, persisted to the durable
    /// queue (CTO-06) so it cannot be lost on shutdown. A queue failure is
    /// logged and swallowed: the duplicate-registration answer must stay
    /// silent success either way.</summary>
    private async Task NotifyHolderAsync(User? holder, CancellationToken ct)
    {
        // Must-fix 5: branches that queue no notice (holder vanished in a
        // race, or notice suppressed by cooldown) run decoy queue work so
        // duplicate-registration timing matches the notice-queued branch
        // and cannot reveal that the email/mobile is registered.
        if (holder is null)
        {
            await _queue.PerformDecoyWorkAsync(ct);
            return;
        }
        // M-6 per-holder cooldown: first notice in the window sends,
        // repeats are silently dropped (response shape unchanged).
        if (_cache is not null)
        {
            var key = $"registration_holder_notice:{holder.Id:N}";
            if (_cache.TryGetValue(key, out _))
            {
                await _queue.PerformDecoyWorkAsync(ct);
                return;
            }
            _cache.Set(key, true, HolderNoticeCooldown);
        }
        try
        {
            await _queue.EnqueueRegistrationAttemptNoticeAsync(
                holder.Id, holder.Email, holder.DisplayName, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex,
                "Registration-attempt notice for user {UserId} could not be queued ({ErrorKind}).",
                holder.Id, ex.GetType().Name);
        }
    }
}
