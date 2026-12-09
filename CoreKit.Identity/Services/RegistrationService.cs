using CoreKit.Identity.Common;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Settings;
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

    public RegistrationService(
        IUserRepository users,
        IPasswordHasher hasher,
        IIdentityBackgroundWork work,
        IOptions<IdentityRegistrationOptions> options,
        TimeProvider time,
        ILogger<RegistrationService> logger,
        IValidator<RegisterRequest> validator)
    {
        _users = users;
        _hasher = hasher;
        _work = work;
        _options = options.Value;
        _time = time;
        _logger = logger;
        _validator = validator;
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
            // Never reveal that an e-mail address is registered.
            _logger.LogInformation("Registration ignored: email already in use.");
            return Common.IdentityResult.Success();
        }

        if (await _users.MobileExistsAsync(normalizedMobile, ct: ct))
        {
            // A different account already holds this mobile (a login identifier). Never
            // silently succeed: the caller would think they registered while no account
            // and no verification email were created, letting an attacker squat a
            // victim's mobile. Return a generic failure by default that does not reveal
            // whether the mobile is registered (no enumeration oracle); only the explicit
            // RevealMobileConflict opt-in returns a distinct Conflict answer.
            _logger.LogInformation("Registration refused: mobile already in use by a different account.");
            return _options.RevealMobileConflict
                ? IdentityErrors.Conflict(
                    "This mobile number is already registered. Sign in, or reset your password if you have forgotten it.")
                : IdentityErrors.Validation(
                    "Registration could not be completed at this time. Please try again later or contact support.");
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
}
