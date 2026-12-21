using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CoreKit.Notifications.Domain;
using CoreKit.Notifications.Push;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CoreKit.Notifications.Tests;

public sealed class PushSenderTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public List<(string Url, string Body, string? Authorization)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.ToString(), body,
                request.Headers.Authorization?.ToString()));
            return respond(request, body);
        }
    }

    private static PushOptions Options()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var json = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["type"] = "service_account",
            ["project_id"] = "test-project",
            ["client_email"] = "fcm@test.iam.gserviceaccount.com",
            ["private_key"] = pem,
            ["token_uri"] = "https://oauth2.googleapis.com/token",
        });
        var path = Path.Combine(Path.GetTempPath(),
            "dk-test-service-account-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return new PushOptions
        {
            Enabled = true,
            ApiKey = "test-api-key",
            AuthDomain = "test.firebaseapp.com",
            ProjectId = "test-project",
            MessagingSenderId = "1234567890",
            AppId = "1:123:web:abc",
            VapidKey = "test-vapid",
            ServiceAccountPath = path,
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string? retryAfter = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (retryAfter is not null)
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return response;
    }

    private static FakeHandler Handler(Func<string, HttpResponseMessage> fcmRespond)
        => new((request, _) =>
            request.RequestUri!.Host.Contains("oauth2")
                ? Json(HttpStatusCode.OK, "{\"access_token\":\"test-token\",\"expires_in\":3600}")
                : fcmRespond(request.RequestUri.ToString()));

    private static PushSendRequest Request(string kind = "fid") => new(
        "device-identifier-xyz", kind, "New order", "Order A-101 · Main Branch",
        "NewOrder", "orders", Guid.NewGuid(), Guid.NewGuid(),
        "/app/orders/" + Guid.NewGuid(), "high", TimeSpan.FromMinutes(10));

    [Fact]
    public async Task Success_is_accepted_with_message_id_and_fid_field()
    {
        var handler = Handler(_ => Json(HttpStatusCode.OK,
            "{\"name\":\"projects/test-project/messages/0:123\"}"));
        var sender = new FcmPushSender(new HttpClient(handler), Options());
        var result = await sender.SendAsync(Request(), CancellationToken.None);
        Assert.Equal(PushSendOutcome.Accepted, result.Outcome);
        Assert.Equal("projects/test-project/messages/0:123", result.ProviderMessageId);

        var fcm = handler.Requests.Single(r => r.Url.Contains("fcm.googleapis.com"));
        Assert.Equal("Bearer test-token", fcm.Authorization);
        using var doc = JsonDocument.Parse(fcm.Body);
        var message = doc.RootElement.GetProperty("message");
        Assert.Equal("device-identifier-xyz", message.GetProperty("fid").GetString());
        Assert.False(message.TryGetProperty("token", out _));
        var webpush = message.GetProperty("webpush");
        Assert.Equal("high", webpush.GetProperty("headers").GetProperty("Urgency").GetString());
        Assert.Equal("600", webpush.GetProperty("headers").GetProperty("TTL").GetString());
        Assert.Equal(message.GetProperty("data").GetProperty("eventId").GetString(),
            webpush.GetProperty("notification").GetProperty("tag").GetString());
    }

    [Fact]
    public async Task Token_kind_uses_token_field_and_oauth_token_is_cached()
    {
        var handler = Handler(_ => Json(HttpStatusCode.OK, "{\"name\":\"m/1\"}"));
        var sender = new FcmPushSender(new HttpClient(handler), Options());
        await sender.SendAsync(Request("token"), CancellationToken.None);
        await sender.SendAsync(Request("token"), CancellationToken.None);
        Assert.Single(handler.Requests, r => r.Url.Contains("oauth2"));
        var fcm = handler.Requests.First(r => r.Url.Contains("fcm.googleapis.com"));
        using var doc = JsonDocument.Parse(fcm.Body);
        Assert.Equal("device-identifier-xyz",
            doc.RootElement.GetProperty("message").GetProperty("token").GetString());
    }

    [Theory]
    [InlineData("UNREGISTERED", PushSendOutcome.InvalidDevice)]
    [InlineData("QUOTA_EXCEEDED", PushSendOutcome.RetryLater)]
    [InlineData("UNAVAILABLE", PushSendOutcome.RetryLater)]
    [InlineData("SENDER_ID_MISMATCH", PushSendOutcome.Rejected)]
    [InlineData("THIRD_PARTY_AUTH_ERROR", PushSendOutcome.Rejected)]
    public async Task Error_codes_classify(string errorCode, PushSendOutcome expected)
    {
        var body = "{\"error\":{\"status\":\"INVALID_ARGUMENT\",\"details\":["
            + "{\"@type\":\"type.googleapis.com/google.firebase.fcm.v1.FcmError\","
            + "\"errorCode\":\"" + errorCode + "\"}]}}";
        var sender = new FcmPushSender(new HttpClient(Handler(_ =>
            Json(HttpStatusCode.BadRequest, body))), Options());
        var result = await sender.SendAsync(Request(), CancellationToken.None);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(errorCode, result.ErrorKind);
    }

    [Fact]
    public async Task Invalid_token_argument_is_invalid_device_payload_argument_is_rejected()
    {
        var tokenBody = "{\"error\":{\"status\":\"INVALID_ARGUMENT\",\"message\":"
            + "\"The registration token is not a valid FCM registration token\"}}";
        var sender = new FcmPushSender(new HttpClient(Handler(_ =>
            Json(HttpStatusCode.BadRequest, tokenBody))), Options());
        Assert.Equal(PushSendOutcome.InvalidDevice,
            (await sender.SendAsync(Request(), CancellationToken.None)).Outcome);

        var payloadBody = "{\"error\":{\"status\":\"INVALID_ARGUMENT\",\"message\":"
            + "\"Invalid value at 'message.webpush.headers'\"}}";
        var sender2 = new FcmPushSender(new HttpClient(Handler(_ =>
            Json(HttpStatusCode.BadRequest, payloadBody))), Options());
        Assert.Equal(PushSendOutcome.Rejected,
            (await sender2.SendAsync(Request(), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Http_429_honours_retry_after()
    {
        var sender = new FcmPushSender(new HttpClient(Handler(_ =>
            Json(HttpStatusCode.TooManyRequests, "{}", retryAfter: "120"))), Options());
        var result = await sender.SendAsync(Request(), CancellationToken.None);
        Assert.Equal(PushSendOutcome.RetryLater, result.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(120), result.RetryAfter);
    }

    [Fact]
    public async Task Fcm_web_kind_sends_via_token_field_with_fe_data_keys()
    {
        var handler = Handler(_ => Json(HttpStatusCode.OK, "{\"name\":\"m/1\"}"));
        var sender = new FcmPushSender(new HttpClient(handler), Options());
        var request = Request("fcm-web");
        await sender.SendAsync(request, CancellationToken.None);
        var fcm = handler.Requests.Single(r => r.Url.Contains("fcm.googleapis.com"));
        using var doc = JsonDocument.Parse(fcm.Body);
        var message = doc.RootElement.GetProperty("message");
        Assert.Equal("device-identifier-xyz", message.GetProperty("token").GetString());
        var data = message.GetProperty("data");
        Assert.Equal("NewOrder", data.GetProperty("kind").GetString());
        Assert.Equal(request.EventId.ToString(), data.GetProperty("eventId").GetString());
        Assert.Equal(request.EventId.ToString(), data.GetProperty("dedupeKey").GetString());
        Assert.Equal(request.DeepLinkPath, data.GetProperty("deepLink").GetString());
        Assert.Equal(request.OrderId.ToString(), data.GetProperty("orderId").GetString());
    }

    private sealed class CapturingLogger : ILogger<FcmPushSender>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private static FakeHandler TokenHandler(
        Func<HttpResponseMessage> tokenRespond) => new((request, _) =>
            request.RequestUri!.Host.Contains("oauth2")
                ? tokenRespond()
                : Json(HttpStatusCode.OK, "{\"name\":\"m/1\"}"));

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Token_mint_5xx_and_429_are_retryable_not_dead_lettered(
        HttpStatusCode status)
    {
        var logger = new CapturingLogger();
        var sender = new FcmPushSender(
            new HttpClient(TokenHandler(() => Json(status, "{}"))),
            Options(), logger: logger);
        var result = await sender.SendAsync(Request(), CancellationToken.None);
        Assert.Equal(PushSendOutcome.RetryLater, result.Outcome);
        Assert.Equal("credential_unavailable", result.ErrorKind);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("credential_unavailable", warning.Message);
        Assert.DoesNotContain("device-identifier-xyz", warning.Message);
    }

    [Fact]
    public async Task Token_mint_network_failure_is_retryable()
    {
        var handler = new FakeHandler((request, _) =>
            request.RequestUri!.Host.Contains("oauth2")
                ? throw new HttpRequestException("dns blip")
                : Json(HttpStatusCode.OK, "{\"name\":\"m/1\"}"));
        var sender = new FcmPushSender(new HttpClient(handler), Options());
        var result = await sender.SendAsync(Request(), CancellationToken.None);
        Assert.Equal(PushSendOutcome.RetryLater, result.Outcome);
        Assert.Equal("credential_unavailable", result.ErrorKind);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Token_mint_refused_4xx_is_config_permanent(HttpStatusCode status)
    {
        var logger = new CapturingLogger();
        var sender = new FcmPushSender(
            new HttpClient(TokenHandler(() => Json(status,
                "{\"error\":\"invalid_grant\"}"))),
            Options(), logger: logger);
        var result = await sender.SendAsync(Request(), CancellationToken.None);
        Assert.Equal(PushSendOutcome.Rejected, result.Outcome);
        Assert.Equal("credential_error", result.ErrorKind);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("config-permanent", warning.Message);
        Assert.DoesNotContain("device-identifier-xyz", warning.Message);
    }

    [Fact]
    public async Task Unreadable_credential_is_config_permanent()
    {
        var options = Options();
        options.ServiceAccountPath = "/nonexistent/service-account.json";
        var sender = new FcmPushSender(
            new HttpClient(Handler(_ => Json(HttpStatusCode.OK, "{}"))), options);
        var result = await sender.SendAsync(Request(), CancellationToken.None);
        Assert.Equal(PushSendOutcome.Rejected, result.Outcome);
        Assert.Equal("credential_error", result.ErrorKind);
    }

    [Fact]
    public async Task Transient_mint_failure_recovers_on_next_attempt()
    {
        var tokenCalls = 0;
        var handler = TokenHandler(() => ++tokenCalls == 1
            ? Json(HttpStatusCode.ServiceUnavailable, "{}")
            : Json(HttpStatusCode.OK,
                "{\"access_token\":\"test-token\",\"expires_in\":3600}"));
        var sender = new FcmPushSender(new HttpClient(handler), Options());
        Assert.Equal(PushSendOutcome.RetryLater,
            (await sender.SendAsync(Request(), CancellationToken.None)).Outcome);
        Assert.Equal(PushSendOutcome.Accepted,
            (await sender.SendAsync(Request(), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Disabled_sender_reports_not_configured()
    {
        var result = await new DisabledPushSender().SendAsync(Request(), CancellationToken.None);
        Assert.Equal(PushSendOutcome.NotConfigured, result.Outcome);
    }

    [Fact]
    public void Every_catalogue_payload_is_pii_free()
    {
        // Order number + branch snapshot are the only substitutions;
        // everything else is fixed plain words: no money, no phone,
        // no email, no link tokens, no identifiers.
        foreach (var kind in PushKindCatalog.All)
        {
            var evt = new NotificationEvent
            {
                OrderNumber = "A-101",
                BranchNameSnapshot = "Main Branch",
            };
            var text = kind.Title + " " + PushKindCatalog.BodyFor(kind, evt);
            Assert.DoesNotContain("@", text);
            Assert.DoesNotContain("Rs", text);
            Assert.DoesNotContain("http", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password is", text, StringComparison.OrdinalIgnoreCase);
            // No long digit runs (phone/account shaped) beyond the
            // order number fixture.
            var scrubbed = text.Replace("A-101", string.Empty);
            Assert.False(scrubbed.Any(char.IsDigit),
                $"Payload for {kind.Kind} carries digits: {text}");
        }
    }

    [Fact]
    public void Catalogue_covers_mvp_kinds_and_phase2_ledger_kinds()
    {
        var kinds = PushKindCatalog.All.Select(k => k.Kind).ToHashSet();
        foreach (var expected in new[]
        {
            "NewOrder", "OrderCancelled", "CodFailed",
            "PaymentDue", "GraceEnding", "SubscriptionExpired",
            "SubscriptionSuspended", "PaymentRejected", "TrialEnding",
            "PasswordResetCompleted", "AdminPasswordReset",
            "LockoutTriggered", "RefreshTokenReuseDetected",
            "PlatformMfaReset", "PlatformMfaEnrollmentConfirmed",
            "ManualPaymentSubmitted", "PlatformAttentionDigest",
            "FeatureFlagKillSwitchThrown", "Test",
        })
            Assert.Contains(expected, kinds);
        // Phase-2 inbox kinds stay unmapped on purpose.
        foreach (var unmapped in new[]
            { "OrderRejected", "OrderReady", "RiderAssigned", "PaymentApproved", "PlanActive" })
            Assert.DoesNotContain(unmapped, kinds);
    }
}
