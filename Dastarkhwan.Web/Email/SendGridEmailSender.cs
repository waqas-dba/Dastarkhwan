using System.Diagnostics;
using CoreKit.Identity.Interfaces;
using Dastarkhwan.EmailTemplates;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace Dastarkhwan.Web.Email;

/// <summary>
/// SendGrid email sender for SaaS deployments.
/// </summary>
public sealed class SendGridEmailSender : IIdentityEmailSender
{
    private readonly ILogger<SendGridEmailSender> _logger;
    private readonly SendGridOptions _options;
    private readonly string _baseUrl;
    private readonly HttpClient _httpClient;
    private readonly IEmailTemplateRenderer _templates;

    public SendGridEmailSender(ILogger<SendGridEmailSender> logger, IOptions<EmailOptions> options, HttpClient httpClient, IEmailTemplateRenderer templates)
    {
        _logger = logger;
        _options = options.Value.SendGrid;
        _baseUrl = options.Value.BaseUrl.TrimEnd('/');
        _httpClient = httpClient;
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
        var payload = new
        {
            personalizations = new[]
            {
                new
                {
                    to = new[] { new { email = toEmail } },
                    subject = subject
                }
            },
            from = new { email = _options.FromEmail, name = _options.FromName },
            content = new[]
            {
                new { type = "text/html", value = body }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.sendgrid.com/v3/mail/send")
        {
            Headers =
            {
                Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.ApiKey)
            },
            Content = JsonContent.Create(payload)
        };

        try
        {
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                // Status only: provider error bodies can embed the
                // recipient address and must not reach logs/exceptions
                // (the queue dispatcher logs failure kind only).
                throw new HttpRequestException(
                    $"SendGrid API error: {(int)response.StatusCode} {response.StatusCode}");
            }
            _logger.LogInformation("Email sent to user {UserId} via SendGrid: {Subject} | DurationMs={DurationMs}", userId, subject, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(
                "Failed to send email to user {UserId} via SendGrid: {Subject} ({ErrorKind}) | DurationMs={DurationMs}",
                userId, subject, ex.GetType().Name, stopwatch.ElapsedMilliseconds);
            throw;
        }
    }
}
