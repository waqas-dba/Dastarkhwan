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
/// Mailgun email sender for SaaS deployments.
/// </summary>
public sealed class MailgunEmailSender : IIdentityEmailSender
{
    private readonly ILogger<MailgunEmailSender> _logger;
    private readonly MailgunOptions _options;
    private readonly string _baseUrl;
    private readonly HttpClient _httpClient;
    private readonly IEmailTemplateRenderer _templates;

    public MailgunEmailSender(ILogger<MailgunEmailSender> logger, IOptions<EmailOptions> options, HttpClient httpClient, IEmailTemplateRenderer templates)
    {
        _logger = logger;
        _options = options.Value.Mailgun;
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
        var formData = new Dictionary<string, string>
        {
            ["from"] = $"{_options.FromName} <{_options.FromEmail}>",
            ["to"] = toEmail,
            ["subject"] = subject,
            ["html"] = body
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.mailgun.net/v3/{Uri.EscapeDataString(_options.Domain)}/messages")
        {
            Headers =
            {
                Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"api:{_options.ApiKey}")))
            },
            Content = new FormUrlEncodedContent(formData)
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
                    $"Mailgun API error: {(int)response.StatusCode} {response.StatusCode}");
            }
            _logger.LogInformation("Email sent to user {UserId} via Mailgun: {Subject} | DurationMs={DurationMs}", userId, subject, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(
                "Failed to send email to user {UserId} via Mailgun: {Subject} ({ErrorKind}) | DurationMs={DurationMs}",
                userId, subject, ex.GetType().Name, stopwatch.ElapsedMilliseconds);
            throw;
        }
    }
}
