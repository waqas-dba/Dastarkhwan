using CoreKit.Identity.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Email;

/// <summary>
/// DEVELOPMENT ONLY. Prints the full action links instead of mailing them.
/// Never log tokens in production: EmailSenderRegistration only ever
/// constructs this sender when the host environment IsDevelopment()
/// (ValidateOnStart refuses Email:Provider=Console outside Development,
/// and the factory throws as defence in depth), so the prominent block
/// below — token-bearing link included — cannot reach a production log.
/// The block mirrors the real email (same subject strings as the
/// SMTP/SendGrid/Mailgun senders, same link via EmailTemplateModelFactory)
/// so what the developer reads in the API console is what a user would
/// have received in their mailbox.
/// </summary>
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
        // so the dev log block and the real email can never drift apart.
        var link = EmailTemplateModelFactory.ForVerification(_baseUrl, message).VerificationUrl;

        LogDevEmail(
            purpose: "Email verification",
            to: message.Email,
            subject: "Verify your email address",
            link: link,
            expiresAt: message.ExpiresAt);

        return Task.CompletedTask;
    }

    public Task SendPasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default)
    {
        _inbox.StoreReset(message.Email, message.Token);

        var link = EmailTemplateModelFactory.ForPasswordReset(_baseUrl, message).ResetUrl;

        LogDevEmail(
            purpose: "Password reset",
            to: message.Email,
            subject: "Reset your password",
            link: link,
            expiresAt: message.ExpiresAt);

        return Task.CompletedTask;
    }

    public Task SendRegistrationAttemptNoticeAsync(Guid userId, string email, string? displayName,
        CancellationToken ct = default)
    {
        // No link by design: registration was refused because an account
        // with this email/mobile already exists, so no verification token
        // was created. Say so plainly — otherwise the developer waits for
        // a verify link that will never appear in this log.
        LogDevEmail(
            purpose: "Registration attempt notice",
            to: email,
            subject: "Registration attempt with your details",
            link: "(none — no verification link was created because an account "
                  + "with this email/mobile already exists; sign in with the "
                  + "existing account instead, or use Forgot password)",
            expiresAt: null);

        return Task.CompletedTask;
    }

    private void LogDevEmail(string purpose, string to, string subject, string link, DateTime? expiresAt)
    {
        _logger.LogWarning(
            """
            ==================== DEV ONLY EMAIL (not sent) ====================
              Purpose : {Purpose}
              To      : {To}
              Subject : {Subject}
              Link    : {Link}
              Expires : {Expires}
            ===================================================================
            """,
            purpose, to, subject, link,
            expiresAt?.ToString("u") ?? "(n/a)");
    }
}
