using CoreKit.Identity.Interfaces;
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

    public MailgunEmailSender(ILogger<MailgunEmailSender> logger, IOptions<EmailOptions> options, HttpClient httpClient)
    {
        _logger = logger;
        _options = options.Value.Mailgun;
        _baseUrl = options.Value.BaseUrl.TrimEnd('/');
        _httpClient = httpClient;
    }

    public Task SendEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default)
        => SendAsync(message.UserId, message.Email, "Verify your email address",
            EmailTemplateBuilder.BuildVerificationBody(_baseUrl, message), ct);

    public Task SendPasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default)
        => SendAsync(message.UserId, message.Email, "Reset your password",
            EmailTemplateBuilder.BuildResetBody(_baseUrl, message), ct);

    private async Task SendAsync(Guid userId, string toEmail, string subject, string body, CancellationToken ct)
    {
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
                var error = await response.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException($"Mailgun API error: {response.StatusCode} - {error}");
            }
            _logger.LogInformation("Email sent to user {UserId} via Mailgun: {Subject}", userId, subject);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email to user {UserId} via Mailgun: {Subject}", userId, subject);
            throw;
        }
    }
}