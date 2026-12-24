using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CoreKit.Notifications.Push;

/// <summary>
/// FCM HTTP v1 sender (direct, no Admin SDK dependency tree): one
/// target per request, OAuth2 bearer minted from the service
/// account (scope firebase.messaging), short-lived token cached and
/// refreshed once on 401. Error classification follows the official
/// FCM error taxonomy: UNREGISTERED deletes the identifier, 429
/// backs off honouring Retry-After, config-class errors never retry
/// unchanged. Logs carry error kinds only — never identifiers.
/// </summary>
public sealed class FcmPushSender : IPushSender
{
    private const string Scope = "https://www.googleapis.com/auth/firebase.messaging";

    private readonly HttpClient _http;
    private readonly PushOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<FcmPushSender>? _logger;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    public FcmPushSender(HttpClient http, PushOptions options, TimeProvider? time = null,
        ILogger<FcmPushSender>? logger = null)
    {
        _http = http;
        _options = options;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Token-mint failure, classified: transient (network,
    /// timeout, token-endpoint 429/5xx, malformed success body) is
    /// retryable inside the delivery TTL; config-permanent
    /// (unreadable/unparseable credential, bad key, mint refused
    /// 4xx) dead-letters instead of retrying unchanged. The error
    /// kind is all that is ever logged/stored — never the credential,
    /// the identifier, or a provider body.</summary>
    private sealed class TokenMintException(bool transient, string errorKind)
        : Exception(errorKind)
    {
        public bool Transient { get; } = transient;
        public string ErrorKind { get; } = errorKind;
    }

    public async Task<PushSendResult> SendAsync(PushSendRequest request, CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return new PushSendResult(PushSendOutcome.NotConfigured, ErrorKind: "not_configured");

        var payload = BuildPayload(request);
        var result = await SendOnceAsync(payload, ct);
        if (result is { Outcome: PushSendOutcome.Rejected, ErrorKind: "UNAUTHENTICATED" })
        {
            // Stale cached token: mint fresh and retry exactly once.
            InvalidateToken();
            result = await SendOnceAsync(payload, ct);
        }
        return result;
    }

    private async Task<PushSendResult> SendOnceAsync(string payload, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        string token;
        try
        {
            token = await GetAccessTokenAsync(ct);
        }
        catch (TokenMintException ex)
        {
            stopwatch.Stop();
            // Transient mint failure (OAuth endpoint/network blip)
            // must NOT dead-letter a delivery that would send a
            // minute later; config-permanent failure must not retry
            // unchanged. Warning carries the kind only.
            _logger?.LogWarning(
                "FCM token mint failed ({ErrorKind}, {Classification}); delivery {Action} | DurationMs={DurationMs}.",
                ex.ErrorKind,
                ex.Transient ? "transient" : "config-permanent",
                ex.Transient ? "will retry" : "dead-letters",
                stopwatch.ElapsedMilliseconds);
            return ex.Transient
                ? new PushSendResult(PushSendOutcome.RetryLater, ErrorKind: ex.ErrorKind)
                : new PushSendResult(PushSendOutcome.Rejected, ErrorKind: ex.ErrorKind);
        }

        using var message = new HttpRequestMessage(HttpMethod.Post,
            $"https://fcm.googleapis.com/v1/projects/{_options.ProjectId}/messages:send");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        message.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(message, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            stopwatch.Stop();
            _logger?.LogWarning("FCM send failed (network_error, transient); delivery will retry. | DurationMs={DurationMs}",
                stopwatch.ElapsedMilliseconds);
            return new PushSendResult(PushSendOutcome.RetryLater, ErrorKind: "network_error");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                string? name = null;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("name", out var n))
                        name = n.GetString();
                }
                catch (JsonException) { /* accepted is accepted */ }
                stopwatch.Stop();
                _logger?.LogInformation("FCM message accepted | DurationMs={DurationMs} | MessageId={MessageId}",
                    stopwatch.ElapsedMilliseconds, name);
                return new PushSendResult(PushSendOutcome.Accepted, ProviderMessageId: name);
            }
            var classified = Classify(response.StatusCode, body, response.Headers.RetryAfter);
            stopwatch.Stop();
            _logger?.LogWarning("FCM delivery rejected ({Outcome}, {ErrorKind}); retry={Retry} | DurationMs={DurationMs}",
                classified.Outcome, classified.ErrorKind, classified.RetryAfter is { } r ? r.TotalSeconds : 0,
                stopwatch.ElapsedMilliseconds);
            return classified;
        }
    }

    /// <summary>Official FCM error taxonomy → delivery action.
    /// The error kind is read from error.details[].errorCode (the
    /// FcmError detail) falling back to error.status.</summary>
    internal static PushSendResult Classify(HttpStatusCode status, string body, RetryConditionHeaderValue? retryAfter)
    {
        var kind = ExtractErrorKind(body) ?? status.ToString().ToUpperInvariant();
        var retry = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        if (retry is { } r && r < TimeSpan.Zero) retry = TimeSpan.Zero;

        return kind switch
        {
            // Identifier dead: delete it, stop sending.
            "UNREGISTERED" => new PushSendResult(PushSendOutcome.InvalidDevice, ErrorKind: kind),
            // Quota: back off, minimum initial delay enforced by the
            // dispatcher (>= 1 minute), honour Retry-After.
            "QUOTA_EXCEEDED" or "RESOURCE_EXHAUSTED" =>
                new PushSendResult(PushSendOutcome.RetryLater, ErrorKind: kind, RetryAfter: retry),
            // Transient provider faults: retry with backoff.
            "UNAVAILABLE" or "INTERNAL" =>
                new PushSendResult(PushSendOutcome.RetryLater, ErrorKind: kind, RetryAfter: retry),
            // Token-format invalid argument: the identifier is bad.
            // Other invalid arguments are payload faults; the detail
            // message distinguishes them, checked by the caller via
            // IsTokenFormatError below before this mapping is final.
            "INVALID_ARGUMENT" when IsTokenFormatError(body) =>
                new PushSendResult(PushSendOutcome.InvalidDevice, ErrorKind: kind),
            _ when (int)status == 429 =>
                new PushSendResult(PushSendOutcome.RetryLater, ErrorKind: kind, RetryAfter: retry),
            _ when (int)status >= 500 =>
                new PushSendResult(PushSendOutcome.RetryLater, ErrorKind: kind, RetryAfter: retry),
            // SENDER_ID_MISMATCH, THIRD_PARTY_AUTH_ERROR,
            // THIRD_PARTY_PERMISSION_DENIED, UNAUTHENTICATED, other
            // INVALID_ARGUMENT: config/payload faults, never retry
            // unchanged.
            _ => new PushSendResult(PushSendOutcome.Rejected, ErrorKind: kind),
        };
    }

    internal static string? ExtractErrorKind(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("error", out var error))
                return null;
            if (error.TryGetProperty("details", out var details)
                && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.TryGetProperty("errorCode", out var code)
                        && code.GetString() is { Length: > 0 } value)
                        return value;
                }
            }
            return error.TryGetProperty("status", out var status)
                ? status.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsTokenFormatError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("error", out var error))
                return false;
            var message = error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            return message.Contains("registration token", StringComparison.OrdinalIgnoreCase)
                || message.Contains("fid", StringComparison.OrdinalIgnoreCase)
                || message.Contains("not a valid FCM", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal string BuildPayload(PushSendRequest request)
    {
        var ttlSeconds = Math.Clamp((int)request.Ttl.TotalSeconds, 0, 2419200);
        // Data keys are the FE service-worker contract: kind,
        // orderId, deepLink, dedupeKey, eventId (category/path kept
        // as harmless extras). dedupeKey = event id: one ledger
        // event, one buzz per device, re-delivery replaces via tag.
        var data = new Dictionary<string, string>
        {
            ["kind"] = request.Kind,
            ["category"] = request.Category,
            ["eventId"] = request.EventId.ToString(),
            ["dedupeKey"] = request.EventId.ToString(),
            ["deepLink"] = request.DeepLinkPath,
            ["path"] = request.DeepLinkPath,
        };
        if (request.OrderId is { } orderId)
            data["orderId"] = orderId.ToString();

        var webpush = new Dictionary<string, object?>
        {
            ["headers"] = new Dictionary<string, string>
            {
                ["Urgency"] = request.Urgency,
                ["TTL"] = ttlSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            // tag = event id: re-delivery replaces, never stacks.
            ["notification"] = new Dictionary<string, string>
            {
                ["tag"] = request.EventId.ToString(),
            },
        };
        if (!string.IsNullOrWhiteSpace(_options.AppBaseUrl)
            && Uri.TryCreate(_options.AppBaseUrl.TrimEnd('/') + request.DeepLinkPath,
                UriKind.Absolute, out var link)
            && link.Scheme == Uri.UriSchemeHttps)
        {
            webpush["fcm_options"] = new Dictionary<string, string> { ["link"] = link.ToString() };
        }

        var message = new Dictionary<string, object?>
        {
            // fid is the recommended web identifier; token is the
            // legacy getToken() shape. Kind was stored at
            // registration; the identifier itself is opaque.
            [request.IdentifierKind == "fid" ? "fid" : "token"] = request.Identifier,
            ["notification"] = new Dictionary<string, string>
            {
                ["title"] = request.Title,
                ["body"] = request.Body,
            },
            ["data"] = data,
            ["webpush"] = webpush,
        };
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["message"] = message });
    }

    // -----------------------------------------------------------------
    // OAuth2 service-account token mint (RS256 JWT → token endpoint).
    // -----------------------------------------------------------------

    private void InvalidateToken()
    {
        _accessToken = null;
        _accessTokenExpiresAt = default;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        if (_accessToken is not null && _time.GetUtcNow() < _accessTokenExpiresAt)
            return _accessToken;
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_accessToken is not null && _time.GetUtcNow() < _accessTokenExpiresAt)
                return _accessToken;

            string tokenUri, jwt;
            try
            {
                var (clientEmail, privateKeyPem, uri) = ReadServiceAccount();
                tokenUri = uri;
                jwt = MintJwt(clientEmail, privateKeyPem, tokenUri);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Credential file unreadable, JSON malformed, key
                // unusable: nothing a retry fixes.
                throw new TokenMintException(transient: false, "credential_error");
            }

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = jwt,
            });
            HttpResponseMessage response;
            try
            {
                response = await _http.PostAsync(tokenUri, content, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Network/DNS/timeout reaching the OAuth endpoint.
                throw new TokenMintException(transient: true, "credential_unavailable");
            }
            using (response)
            {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                // 429/5xx from the token endpoint is a provider
                // blip; a 4xx refusal (invalid_grant, bad client)
                // is config and never retries unchanged.
                var transient = (int)response.StatusCode == 429
                    || (int)response.StatusCode >= 500;
                throw new TokenMintException(transient,
                    transient ? "credential_unavailable" : "credential_error");
            }
            string token;
            int expiresIn;
            try
            {
                using var doc = JsonDocument.Parse(body);
                token = doc.RootElement.GetProperty("access_token").GetString()
                    ?? throw new TokenMintException(transient: true, "credential_unavailable");
                expiresIn = doc.RootElement.TryGetProperty("expires_in", out var e)
                    ? e.GetInt32() : 3600;
            }
            catch (TokenMintException) { throw; }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Malformed success body: provider-side, retry.
                throw new TokenMintException(transient: true, "credential_unavailable");
            }
            _accessToken = token;
            // Refresh a minute early; never cache past the grant.
            _accessTokenExpiresAt = _time.GetUtcNow()
                + TimeSpan.FromSeconds(Math.Max(60, expiresIn - 60));
            return token;
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private (string ClientEmail, string PrivateKeyPem, string TokenUri) ReadServiceAccount()
    {
        // File-only credential (inline JSON removed); startup
        // validation already proved the file, this re-read is what
        // lets a rotated file take effect without a restart.
        var json = !string.IsNullOrWhiteSpace(_options.ServiceAccountPath)
            ? File.ReadAllText(_options.ServiceAccountPath)
            : throw new InvalidOperationException("No FCM service-account credential is configured.");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var email = root.GetProperty("client_email").GetString()
            ?? throw new InvalidOperationException("Service-account JSON has no client_email.");
        var key = root.GetProperty("private_key").GetString()
            ?? throw new InvalidOperationException("Service-account JSON has no private_key.");
        // token_uri is PINNED: a swapped endpoint would receive the
        // signed service-account JWT. Anything but Google's OAuth
        // endpoint is a credential error, never followed.
        var tokenUri = root.TryGetProperty("token_uri", out var t)
            ? t.GetString() ?? PushOptionsValidator.PinnedTokenUri
            : PushOptionsValidator.PinnedTokenUri;
        if (!string.Equals(tokenUri.Trim(), PushOptionsValidator.PinnedTokenUri,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Service-account token_uri is not the pinned Google OAuth endpoint.");
        var projectId = root.TryGetProperty("project_id", out var p) ? p.GetString() : null;
        if (!string.IsNullOrWhiteSpace(projectId)
            && !string.Equals(projectId, _options.ProjectId?.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("Service-account project_id does not match Notifications:Push:ProjectId.");
        return (email, key, tokenUri);
    }

    private string MintJwt(string clientEmail, string privateKeyPem, string tokenUri)
    {
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(
            new Dictionary<string, string> { ["alg"] = "RS256", ["typ"] = "JWT" }));
        var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iss"] = clientEmail,
            ["scope"] = Scope,
            ["aud"] = tokenUri,
            ["iat"] = now,
            ["exp"] = now + 3600,
        }));
        var unsigned = $"{header}.{claims}";
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(unsigned),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{unsigned}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
