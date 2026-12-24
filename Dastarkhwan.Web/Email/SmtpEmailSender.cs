using System.Diagnostics;
using CoreKit.Identity.Interfaces;
using Dastarkhwan.EmailTemplates;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net.Mail;
using System.Net;
using System.Text;

namespace Dastarkhwan.Web.Email;

/// <summary>
/// Production-ready SMTP email sender.
/// </summary>
public sealed class SmtpEmailSender : IIdentityEmailSender
{
    private readonly ILogger<SmtpEmailSender> _logger;
    private readonly SmtpOptions _options;
    private readonly string _baseUrl;
    private readonly IEmailTemplateRenderer _templates;

    public SmtpEmailSender(ILogger<SmtpEmailSender> logger, IOptions<EmailOptions> options, IEmailTemplateRenderer templates)
    {
        _logger = logger;
        _options = options.Value.Smtp;
        _baseUrl = options.Value.BaseUrl.TrimEnd('/');
        _templates = templates;
    }

    public async Task SendEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default)
        => await SendAsync(message.UserId, message.Email, "Verify your email address",
            await _templates.RenderVerificationAsync(EmailTemplateModelFactory.ForVerification(_baseUrl, message), ct), ct);

    public async Task SendPasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default)
        => await SendAsync(message.UserId, message.Email, "Reset your password",
            await _templates.RenderPasswordResetAsync(EmailTemplateModelFactory.ForPasswordReset(_baseUrl, message), ct), ct);

    public Task SendRegistrationAttemptNoticeAsync(Guid userId, string email, string? displayName,
        CancellationToken ct = default)
        => SendAsync(userId, email, "Registration attempt with your details", "<p>Someone tried to register a Dastarkhwan account with your email or mobile number. " +
            "If this was you, sign in with your existing account instead. If it was not you, " +
            "no new account was created and no action is needed.</p>", ct);

    private async Task SendAsync(Guid userId, string toEmail, string subject, string body, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        using var message = new MailMessage
        {
            From = new MailAddress(_options.FromEmail, _options.FromName),
            Subject = subject,
            Body = body,
            IsBodyHtml = true
        };
        message.To.Add(toEmail);

        using var client = new SmtpClient(_options.Host, _options.Port)
        {
            EnableSsl = _options.EnableSsl
        };

        // Local development sinks (Mailpit) accept unauthenticated mail.
        // An empty NetworkCredential would make SmtpClient attempt an AUTH
        // exchange, so only set credentials when one is configured (the
        // production SMTP path always supplies both).
        if (!string.IsNullOrEmpty(_options.Username) || !string.IsNullOrEmpty(_options.Password))
        {
            client.Credentials = new NetworkCredential(_options.Username, _options.Password);
        }

        try
        {
            await client.SendMailAsync(message, ct);
            stopwatch.Stop();
            _logger.LogInformation("Email sent to user {UserId} via SMTP: {Subject} | DurationMs={DurationMs}", userId, subject, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            // Kind only: SMTP failure text can embed the recipient
            // address (the queue dispatcher logs failure kind only).
            _logger.LogError(
                "Failed to send email to user {UserId} via SMTP: {Subject} ({ErrorKind}) | DurationMs={DurationMs}",
                userId, subject, ex.GetType().Name, stopwatch.ElapsedMilliseconds);
            throw;
        }
    }
}
