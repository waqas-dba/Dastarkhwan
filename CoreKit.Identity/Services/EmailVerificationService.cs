using CoreKit.Identity.Common;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Security;
using CoreKit.Identity.Settings;
using CoreKit.Identity.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using FluentValidation;

namespace CoreKit.Identity.Services;

public sealed class EmailVerificationService : IEmailVerificationService
{
    private static readonly Common.IdentityError InvalidToken = new(
        IdentityErrorKind.Validation,
        "email.invalid_verification_token",
        "The verification link is invalid or has expired.");

    private readonly IUserRepository _userRepository;
    private readonly IEmailVerificationTokenRepository _tokenRepository;
    private readonly ICurrentUserService _currentUser;
    private readonly IIdentityEmailSender _sender;
    private readonly IIdentityBackgroundWork _work;
    private readonly IdentityEmailVerificationOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<EmailVerificationService> _logger;
    private readonly IValidator<VerifyEmailRequest> _verifyValidator;
    private readonly IValidator<ResendVerificationRequest> _resendValidator;

    public EmailVerificationService(
        IUserRepository userRepository,
        IEmailVerificationTokenRepository tokenRepository,
        ICurrentUserService currentUser,
        IIdentityEmailSender sender,
        IIdentityBackgroundWork work,
        IOptions<IdentityEmailVerificationOptions> options,
        TimeProvider time,
        ILogger<EmailVerificationService> logger,
        IValidator<VerifyEmailRequest>? verifyValidator = null,
        IValidator<ResendVerificationRequest>? resendValidator = null)
    {
        _userRepository = userRepository;
        _tokenRepository = tokenRepository;
        _currentUser = currentUser;
        _sender = sender;
        _work = work;
        _options = options.Value;
        _time = time;
        _logger = logger;
        _verifyValidator = verifyValidator ?? new VerifyEmailRequestValidator();
        _resendValidator = resendValidator ?? new ResendVerificationRequestValidator();
    }

    public async Task<Common.IdentityResult> SendToCurrentUserAsync(CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.NotAuthenticated;

        return await SendCoreAsync(userId, enforceCooldown: true, ct);
    }

    public Task<Common.IdentityResult> SendAsync(Guid userId, CancellationToken ct = default)
        => SendCoreAsync(userId, enforceCooldown: false, ct);

    public async Task<Common.IdentityResult> ResendByEmailAsync(ResendVerificationRequest request, CancellationToken ct = default)
    {
        // Shape validation: a malformed address answers exactly like an unknown
        // one (silent success), so the response never reveals registered emails.
        var resendValidation = await _resendValidator.ValidateAsync(request, ct);
        if (!resendValidation.IsValid)
            return Common.IdentityResult.Success();

        var email = request.Email.Trim();
        var normalized = IdentityNormalizer.NormalizeEmail(email);
        var userId = await _userRepository.FindUnconfirmedActiveIdByEmailAsync(normalized, ct);
        if (userId is { } id)
        {
            // Everything after the lookup (token write, cooldown check, SMTP) runs in the background so the
            // response time is the same for known and unknown addresses.
            _work.TryEnqueue(async (sp, token) =>
            {
                if (sp.GetRequiredService<IEmailVerificationService>() is EmailVerificationService svc)
                    await svc.SendForResendAsync(id, token);
            });
        }

        return Common.IdentityResult.Success();
    }

    internal async Task SendForResendAsync(Guid userId, CancellationToken ct)
    {
        try
        {
            await SendCoreAsync(userId, enforceCooldown: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Sending the verification email for user {UserId} failed.", userId);
        }
    }

    public async Task<Common.IdentityResult> VerifyAsync(VerifyEmailRequest request, CancellationToken ct = default)
    {
        var verifyValidation = await _verifyValidator.ValidateAsync(request, ct);
        if (!verifyValidation.IsValid)
            return InvalidToken;

        var rawToken = request.Token.Trim();

        var token = await _tokenRepository.FindByHashWithUserAsync(OpaqueToken.Hash(rawToken), ct);
        var now = Now();
        if (token is null ||
            token.UsedAt is not null ||
            token.ExpiresAt <= now ||
            !token.User.IsActive ||
            token.NormalizedEmail != token.User.NormalizedEmail)
            return InvalidToken;

        if (!await _tokenRepository.ConfirmEmailAsync(token.Id, token.UserId, token.NormalizedEmail, now, ct))
            return InvalidToken;

        _logger.LogInformation("Email confirmed for user {UserId}.", token.UserId);
        return Common.IdentityResult.Success();
    }

    private async Task<Common.IdentityResult> SendCoreAsync(Guid userId, bool enforceCooldown, CancellationToken ct)
    {
        var user = await _userRepository.FindByIdAsync(userId, ct);
        if (user is null || !user.IsActive)
            return IdentityErrors.NotFound("User");

        if (user.EmailConfirmed)
            return IdentityErrors.Conflict("The email address is already confirmed.");

        var now = Now();
        if (enforceCooldown &&
            await _tokenRepository.HasCreatedSinceAsync(userId, now.AddSeconds(-_options.ResendCooldownSeconds), ct))
            return IdentityErrors.Validation("A verification email was sent a moment ago. Please wait before asking again.");

        var rawToken = OpaqueToken.Generate(32);
        var expiresAt = now.AddHours(_options.TokenHours);
        var tokenEntity = new EmailVerificationToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenHash = OpaqueToken.Hash(rawToken),
            NormalizedEmail = user.NormalizedEmail,
            CreatedAt = now,
            ExpiresAt = expiresAt
        };
        await _tokenRepository.ReplaceOpenTokensAsync(tokenEntity, now, ct);

        try
        {
            await _sender.SendEmailVerificationAsync(
                new EmailVerificationMessage(user.Id, user.Email, user.DisplayName, rawToken, expiresAt), ct);
        }
        catch
        {
            // Do not let an unsent token lock the user behind the resend cooldown window.
            try { await _tokenRepository.DeleteIfUnusedAsync(tokenEntity.Id, CancellationToken.None); }
            catch { /* Best-effort cleanup; original send exception must propagate. */ }
            throw;
        }

        return Common.IdentityResult.Success();
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
