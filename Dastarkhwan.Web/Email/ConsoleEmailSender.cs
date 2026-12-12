using CoreKit.Identity.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Email;

/// <summary>DEVELOPMENT ONLY. Prints the full action links instead of mailing them. Never log tokens in production.</summary>
public sealed class ConsoleEmailSender : IIdentityEmailSender
{
    private readonly ILogger<ConsoleEmailSender> _logger;
    private readonly DevEmailInbox _inbox;
    private readonly string _baseUrl;

    public ConsoleEmailSender(ILogger<ConsoleEmailSender> logger, DevEmailInbox inbox, IOptions<EmailOptions> options)
    {
        _logger = logger;
        _inbox = inbox;
        _baseUrl = options.Value.BaseUrl.TrimEnd('/');
    }

    public Task SendEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default)
    {
        _inbox.Store(message.Email, message.Token);

        // Build the link through the same factory the production senders use,
        // so the dev log line and the real email can never drift apart.
        var link = EmailTemplateModelFactory.ForVerification(_baseUrl, message).VerificationUrl;

        _logger.LogWarning(
            "DEV ONLY: verify {Email} by opening {Link} (expires {ExpiresAt:u})",
            message.Email, link, message.ExpiresAt);

        return Task.CompletedTask;
    }

    public Task SendPasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default)
    {
        _inbox.StoreReset(message.Email, message.Token);

        var link = EmailTemplateModelFactory.ForPasswordReset(_baseUrl, message).ResetUrl;

        _logger.LogWarning(
            "DEV ONLY: reset the password for {Email} by opening {Link} (expires {ExpiresAt:u})",
            message.Email, link, message.ExpiresAt);

        return Task.CompletedTask;
    }

    public Task SendRegistrationAttemptNoticeAsync(Guid userId, string email, string? displayName,
        CancellationToken ct = default)
    {
        _logger.LogWarning("DEV ONLY: registration attempt notice for {Email}", email);
        return Task.CompletedTask;
    }
}