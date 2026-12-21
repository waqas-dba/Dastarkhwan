using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Dastarkhwan.Web.ErrorHandling;

/// <summary>
/// FA-MON-01: optional main-app sender hook for the separate Dastarkhwan
/// Monitoring service (contract: dastarkhwan-monitoring/docs/INTEGRATION.md,
/// "Exact main-app sender hook spec"). Disabled unless BOTH the ingest URL
/// and key are configured (env: Monitoring__IngestUrl / Monitoring__IngestKey;
/// optional Monitoring__Environment, default Production, and
/// Monitoring__Service, default api). The key is a secret: env/secret store
/// only, never committed, never logged.
/// </summary>
public sealed class MonitoringOptions
{
    public const string SectionName = "Monitoring";

    public string? IngestUrl { get; set; }
    public string? IngestKey { get; set; }
    public string Environment { get; set; } = "Production";
    public string Service { get; set; } = "api";

    /// <summary>Sender is OFF by default: unset/blank URL or key, or a
    /// non-absolute/non-http(s) URL, means nothing is ever sent.</summary>
    public bool IsEnabled =>
        !string.IsNullOrWhiteSpace(IngestUrl)
        && !string.IsNullOrWhiteSpace(IngestKey)
        && Uri.TryCreate(IngestUrl.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>Must-fix 8: HTTPS is required outside Development. The
    /// payload and its HMAC signature must never cross the network in
    /// cleartext in Production/Staging (a plain-http ingest URL there is
    /// a misconfiguration, and the sender stays OFF rather than leaking).
    /// Plain http is tolerated only in Development, for a local
    /// monitoring instance. No loopback exception outside Development.</summary>
    public bool IsEnabledForEnvironment(bool isDevelopment)
    {
        if (!IsEnabled)
            return false;
        var uri = new Uri(IngestUrl!.Trim(), UriKind.Absolute);
        return uri.Scheme == Uri.UriSchemeHttps || isDevelopment;
    }
}

/// <summary>Fire-and-forget reporting seam used by
/// <see cref="PlatformExceptionMiddleware"/>. Implementations must never
/// throw, block, or otherwise affect the request/response.</summary>
public interface IMonitoringExceptionReporter
{
    /// <summary>Queue one unhandled-exception report. Only HTTP 500 is
    /// reportable (never 4xx/validation/auth failures); anything else is
    /// ignored. <paramref name="correlationId"/> is the request traceId,
    /// captured by the caller while the Activity is still current.</summary>
    void TryReport(Exception exception, string? path, int httpStatus, string? correlationId);
}

public sealed class MonitoringExceptionReporter : IMonitoringExceptionReporter
{
    // Spec bounds: short 2s timeout, no retry loop. Concurrency is also
    // capped and excess reports are dropped, so an exception storm can
    // never turn into a retry/connection storm against monitoring
    // (the server groups repeats; a dropped duplicate loses only a count).
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(2);
    private const int MaxConcurrentSends = 4;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MonitoringOptions _options;
    private readonly ILogger<MonitoringExceptionReporter> _logger;
    private readonly bool _isDevelopment;
    private readonly SemaphoreSlim _sendGate = new(MaxConcurrentSends, MaxConcurrentSends);

    public MonitoringExceptionReporter(
        IHttpClientFactory httpClientFactory,
        IOptions<MonitoringOptions> options,
        ILogger<MonitoringExceptionReporter> logger,
        IHostEnvironment? hostEnvironment = null)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
        // Fail closed: no host environment (hand-built instance) counts as
        // non-Development, so plain http is refused (must-fix 8).
        _isDevelopment = hostEnvironment?.IsDevelopment() ?? false;
        if (_options.IsEnabled && !_options.IsEnabledForEnvironment(_isDevelopment))
            _logger.LogWarning(
                "Monitoring ingest URL is not HTTPS outside Development; " +
                "exception reporting is disabled until it is fixed.");
    }

    public void TryReport(Exception exception, string? path, int httpStatus, string? correlationId)
    {
        try
        {
            if (httpStatus != 500 || !_options.IsEnabledForEnvironment(_isDevelopment))
                return;
            if (!_sendGate.Wait(0))
            {
                _logger.LogDebug("Monitoring error report dropped: send gate saturated.");
                return;
            }

            // Build the sanitized payload synchronously (cheap, and the
            // exception/Activity state is still the request's), then send
            // off-thread so the response is never delayed.
            var body = BuildBody(exception, path, httpStatus, correlationId);
            _ = Task.Run(async () =>
            {
                try { await SendAsync(body); }
                catch { /* SendAsync already swallows; belt and braces. */ }
                finally { _sendGate.Release(); }
            });
        }
        catch
        {
            // Reporting must never break the request/response.
        }
    }

    private async Task SendAsync(string body)
    {
        try
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var signature = Sign(_options.IngestKey!, timestamp, nonce, body);

            using var request = new HttpRequestMessage(HttpMethod.Post, IngestEndpoint(_options.IngestUrl!))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-Timestamp", timestamp);
            request.Headers.Add("X-Nonce", nonce);
            request.Headers.Add("X-Signature", signature);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var timeout = new CancellationTokenSource(SendTimeout);
            var client = _httpClientFactory.CreateClient();
            using var response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                // Status only: never log the body, key, or payload.
                _logger.LogDebug("Monitoring ingest rejected error report with HTTP {Status}.",
                    (int)response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            // One attempt, no retry. Type only — messages can carry the URL.
            _logger.LogDebug("Monitoring error report failed ({ExceptionType}); dropped.",
                ex.GetType().Name);
        }
    }

    private string BuildBody(Exception exception, string? path, int httpStatus, string? correlationId)
    {
        var isDatabase = IsDatabaseException(exception);
        var payload = new
        {
            environment = Truncate(Sanitize(_options.Environment), 100),
            service = Truncate(Sanitize(_options.Service), 100),
            // Critical only for database-category failures, per spec.
            severity = isDatabase ? "Critical" : "High",
            category = isDatabase ? "database" : "api",
            exceptionType = Truncate(exception.GetType().Name, 200),
            // Must-fix 8: the free-text exception message is DROPPED, not
            // merely redacted/truncated. Messages routinely embed customer
            // names, addresses, order notes and other PII that no pattern
            // list can reliably strip; grouping uses type+endpoint, so a
            // fixed placeholder loses no operational signal. The field
            // stays present (ingest contract) and non-empty.
            message = "Exception message withheld; see exceptionType and endpoint.",
            endpoint = Truncate(SanitizePath(path), 500),
            httpStatus,
            correlationId = Truncate(Sanitize(correlationId ?? string.Empty), 100),
            appVersion = Truncate(AppVersion(), 50),
        };
        return JsonSerializer.Serialize(payload);
    }

    private static bool IsDatabaseException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbUpdateException or NpgsqlException)
                return true;
        }
        return false;
    }

    private static string IngestEndpoint(string ingestUrl)
    {
        var trimmed = ingestUrl.Trim().TrimEnd('/');
        return trimmed.EndsWith("/api/ingest/error", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/api/ingest/error";
    }

    /// <summary>Hex HMAC-SHA256(key, "{timestamp}.{nonce}.{body}") — the exact
    /// signing the monitoring ingest verifies (same as report-error.sh).</summary>
    private static string Sign(string key, string timestamp, string nonce, string body)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestamp}.{nonce}.{body}"));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string AppVersion()
    {
        var assembly = typeof(MonitoringExceptionReporter).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? string.Empty;
    }

    // --- Sanitization -----------------------------------------------------
    // Never send passwords, tokens, cookies, Authorization headers,
    // connection strings, bodies, query strings, or customer PII. Only the
    // exception type name (message withheld entirely), and the endpoint
    // PATH leave this process; the monitoring server sanitizes again.

    private static readonly Regex EmailPattern = new(
        @"[\w.+-]+@[\w-]+\.[\w.-]+", RegexOptions.Compiled);
    private static readonly Regex BearerPattern = new(
        @"(?i)\bBearer\s+\S+", RegexOptions.Compiled);
    private static readonly Regex JwtPattern = new(
        @"\beyJ[\w-]+\.[\w-]+\.[\w-]+\b", RegexOptions.Compiled);
    private static readonly Regex SecretAssignmentPattern = new(
        @"(?i)\b(password|passwd|pwd|token|secret|api[-_]?key|authorization|cookie|connection\s?string)\b\s*[:=]\s*[^;,\s""']+",
        RegexOptions.Compiled);
    private static readonly Regex UrlQueryPattern = new(
        @"(https?://[^\s?""']+)\?[^\s""']*", RegexOptions.Compiled);
    private static readonly Regex LongNumberPattern = new(
        @"\b\d{7,}\b", RegexOptions.Compiled);
    // Must-fix 8: phone-shaped digit runs WITH separators, which the
    // plain long-number pattern misses: +92 300 1234567, +92-300-123-4567,
    // 0300 1234567, 0300-123-4567, (0300) 1234567, spaced single digits.
    // Candidate = optional '+' then 10-12 digits with separators between;
    // the evaluator only redacts candidates whose digits form a PK mobile
    // (92/0 + 3xx + 7 digits) or an international + number, so dates,
    // amounts and grouped ids are not blanket-redacted. Applied to every
    // sanitized field (environment/service/endpoint/correlationId) even
    // though the exception message itself is now dropped.
    private static readonly Regex PhoneCandidatePattern = new(
        @"(?<![\d+])\+?\d(?:[\s().-]*\d){9,11}(?!\d)", RegexOptions.Compiled);
    private static readonly Regex ControlCharsPattern = new(
        @"[\x00-\x1F\x7F]", RegexOptions.Compiled);

    private static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        var text = ControlCharsPattern.Replace(value, " ");
        text = UrlQueryPattern.Replace(text, "$1");
        text = BearerPattern.Replace(text, "Bearer [redacted]");
        text = JwtPattern.Replace(text, "[token]");
        text = SecretAssignmentPattern.Replace(text, "$1=[redacted]");
        text = EmailPattern.Replace(text, "[email]");
        text = PhoneCandidatePattern.Replace(text, RedactPhoneCandidate);
        text = LongNumberPattern.Replace(text, "[number]");
        return text.Trim();
    }

    private static string RedactPhoneCandidate(Match match)
    {
        var digits = new string(match.Value.Where(char.IsDigit).ToArray());
        // PK mobile, with or without country code: 923xxxxxxxxx (12) or
        // 03xxxxxxxxx (11). A longer run starting that way (phone followed
        // by another grouped number) still redacts: over-redaction of a
        // trailing group beats leaking the number.
        var isPkMobile =
            (digits.Length >= 12 && digits.StartsWith("923", StringComparison.Ordinal))
            || (digits.Length >= 11 && digits.StartsWith("03", StringComparison.Ordinal));
        // Other international numbers in + form (10-12 digits here).
        var isInternational = match.Value.StartsWith('+') && digits.Length >= 10;
        return isPkMobile || isInternational ? "[phone]" : match.Value;
    }

    /// <summary>Path only (query/fragment stripped defensively), with
    /// token-shaped segments redacted so e.g. /qr/{token} or a GUID in the
    /// route never leaves the process and endpoints group cleanly.</summary>
    private static string SanitizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        var clean = path.Split('?', '#')[0];
        var segments = clean.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment.Length == 0)
                continue;
            if (Guid.TryParse(segment, out _)
                || segment.Contains('@')
                || LongNumberPattern.IsMatch(segment)
                || (segment.Length >= 24 && segment.All(c => char.IsLetterOrDigit(c) || c is '-' or '_')))
            {
                segments[i] = "{redacted}";
            }
        }
        return Sanitize(string.Join('/', segments));
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}

public static class MonitoringExceptionReporterExtensions
{
    /// <summary>Registers the (config-gated, off-by-default) monitoring
    /// exception reporter. Always registered so the exception middleware
    /// has one code path; with Monitoring__IngestUrl/__IngestKey unset it
    /// is a no-op.</summary>
    public static IServiceCollection AddMonitoringExceptionReporter(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MonitoringOptions>()
            .BindConfiguration(MonitoringOptions.SectionName)
            .Validate(o => string.IsNullOrWhiteSpace(o.IngestUrl)
                    == string.IsNullOrWhiteSpace(o.IngestKey),
                "Monitoring:IngestUrl and Monitoring:IngestKey must both be set or both blank.")
            .Validate(o => string.IsNullOrWhiteSpace(o.IngestUrl)
                    || (Uri.TryCreate(o.IngestUrl.Trim(), UriKind.Absolute, out var uri)
                        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                        && string.IsNullOrEmpty(uri.UserInfo)),
                "Monitoring:IngestUrl must be an absolute http(s) URL without embedded credentials.")
            .ValidateOnStart();
        services.AddSingleton<IMonitoringExceptionReporter, MonitoringExceptionReporter>();
        return services;
    }
}
