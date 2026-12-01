using CoreKit.Identity.Interfaces;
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

    public SmtpEmailSender(ILogger<SmtpEmailSender> logger, IOptions<EmailOptions> options)
    {
        _logger = logger;
        _options = options.Value.Smtp;
        _baseUrl = options.Value.BaseUrl.TrimEnd('/');
    }

    public Task SendEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default)
        => SendAsync(message.UserId, message.Email, "Verify your email address",
            EmailTemplateBuilder.BuildVerificationBody(_baseUrl, message), ct);

    public Task SendPasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default)
        => SendAsync(message.UserId, message.Email, "Reset your password",
            EmailTemplateBuilder.BuildResetBody(_baseUrl, message), ct);

    private async Task SendAsync(Guid userId, string toEmail, string subject, string body, CancellationToken ct)
    {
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
            Credentials = new NetworkCredential(_options.Username, _options.Password),
            EnableSsl = _options.EnableSsl
        };

        try
        {
            await client.SendMailAsync(message, ct);
            _logger.LogInformation("Email sent to user {UserId} via SMTP: {Subject}", userId, subject);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email to user {UserId} via SMTP: {Subject}", userId, subject);
            throw;
        }
    }
}