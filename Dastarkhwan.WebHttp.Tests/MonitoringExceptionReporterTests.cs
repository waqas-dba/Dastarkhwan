using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dastarkhwan.Web.ErrorHandling;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// FA-MON-01: main-app exception sender hook for Dastarkhwan Monitoring.
/// Pins the ingest contract (signed payload, traceId correlation),
/// sanitization (no secrets/PII/query/token segments), config-gated OFF by
/// default, HTTP-500-only, and that sender failure never breaks the response.
/// </summary>
public sealed class MonitoringExceptionReporterTests
{
    private const string IngestKey = "test-ingest-key-not-a-real-secret";

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public TaskCompletionSource<(HttpRequestMessage Request, string Body)> Captured { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public Exception? Failure;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Captured.TrySetResult((request, body));
            if (Failure is not null)
                throw Failure;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingReporter : IMonitoringExceptionReporter
    {
        public List<(Exception Exception, string? Path, int Status, string? CorrelationId)> Reports { get; } = new();
        public void TryReport(Exception exception, string? path, int httpStatus, string? correlationId)
            => Reports.Add((exception, path, httpStatus, correlationId));
    }

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static MonitoringExceptionReporter CreateReporter(
        CapturingHandler handler, MonitoringOptions? options = null,
        IHostEnvironment? hostEnvironment = null) =>
        new(new FakeHttpClientFactory(handler),
            Options.Create(options ?? new MonitoringOptions
            {
                IngestUrl = "https://monitoring.example.com",
                IngestKey = IngestKey,
            }),
            NullLogger<MonitoringExceptionReporter>.Instance,
            hostEnvironment);

    [Fact]
    public async Task SendsSignedSanitizedPayloadFor500()
    {
        var handler = new CapturingHandler();
        var reporter = CreateReporter(handler);
        var exception = new InvalidOperationException(
            "Failed for customer@example.com password=hunter2 Bearer abc.def " +
            "phone 03001234567 see https://x.example/cb?token=sekret");

        reporter.TryReport(exception, "/qr/AbCdEfGhIjKlMnOpQrStUvWxYz0123456789/orders?token=sekret",
            500, "4bf92f3577b34da6a3ce929d0e0e4736");

        var (request, body) = await handler.Captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("https://monitoring.example.com/api/ingest/error", request.RequestUri!.ToString());

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("Production", root.GetProperty("environment").GetString());
        Assert.Equal("api", root.GetProperty("service").GetString());
        Assert.Equal("High", root.GetProperty("severity").GetString());
        Assert.Equal("api", root.GetProperty("category").GetString());
        Assert.Equal(nameof(InvalidOperationException), root.GetProperty("exceptionType").GetString());
        Assert.Equal("/qr/{redacted}/orders", root.GetProperty("endpoint").GetString());
        Assert.Equal(500, root.GetProperty("httpStatus").GetInt32());
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", root.GetProperty("correlationId").GetString());

        foreach (var forbidden in new[]
                 { "customer@example.com", "hunter2", "abc.def", "03001234567", "sekret", "AbCdEfGh" })
            Assert.DoesNotContain(forbidden, body);

        // Signing: hex HMAC-SHA256(key, "{timestamp}.{nonce}.{body}").
        var timestamp = Assert.Single(request.Headers.GetValues("X-Timestamp"));
        var nonce = Assert.Single(request.Headers.GetValues("X-Nonce"));
        var signature = Assert.Single(request.Headers.GetValues("X-Signature"));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(IngestKey));
        var expected = Convert.ToHexString(
            hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestamp}.{nonce}.{body}"))).ToLowerInvariant();
        Assert.Equal(expected, signature);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("https://monitoring.example.com", null)]
    [InlineData(null, IngestKey)]
    [InlineData("not-a-url", IngestKey)]
    public async Task DisabledUnlessUrlAndKeyConfigured(string? url, string? key)
    {
        var handler = new CapturingHandler();
        var reporter = CreateReporter(handler, new MonitoringOptions { IngestUrl = url, IngestKey = key });

        reporter.TryReport(new InvalidOperationException("boom"), "/orders", 500, "trace");

        await Task.Delay(200);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(503)]
    public async Task NeverSendsNon500(int status)
    {
        var handler = new CapturingHandler();
        var reporter = CreateReporter(handler);

        reporter.TryReport(new InvalidOperationException("boom"), "/orders", status, "trace");

        await Task.Delay(200);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task SenderFailureIsSwallowedAndNotRetried()
    {
        var handler = new CapturingHandler { Failure = new HttpRequestException("unreachable") };
        var reporter = CreateReporter(handler);

        reporter.TryReport(new InvalidOperationException("boom"), "/orders", 500, "trace");
        await handler.Captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200);

        Assert.Equal(1, handler.Calls); // single attempt, no retry storm
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task PlainHttpOutsideDevelopment_NeverSends(string environmentName)
    {
        // Must-fix 8: HTTPS required outside Development — a plain-http
        // ingest URL there disables the sender instead of leaking the
        // signed payload in cleartext.
        var handler = new CapturingHandler();
        var reporter = CreateReporter(handler,
            new MonitoringOptions { IngestUrl = "http://monitoring.example.com", IngestKey = IngestKey },
            new FakeHostEnvironment(environmentName));

        reporter.TryReport(new InvalidOperationException("boom"), "/orders", 500, "trace");

        await Task.Delay(200);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task PlainHttpWithoutHostEnvironment_FailsClosed()
    {
        var handler = new CapturingHandler();
        var reporter = CreateReporter(handler,
            new MonitoringOptions { IngestUrl = "http://localhost:5001", IngestKey = IngestKey });

        reporter.TryReport(new InvalidOperationException("boom"), "/orders", 500, "trace");

        await Task.Delay(200);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task PlainHttpInDevelopment_SendsToLocalMonitoring()
    {
        var handler = new CapturingHandler();
        var reporter = CreateReporter(handler,
            new MonitoringOptions { IngestUrl = "http://localhost:5001", IngestKey = IngestKey },
            new FakeHostEnvironment(Environments.Development));

        reporter.TryReport(new InvalidOperationException("boom"), "/orders", 500, "trace");

        var (request, _) = await handler.Captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("http://localhost:5001/api/ingest/error", request.RequestUri!.ToString());
    }

    [Fact]
    public async Task MessageWithheld_AndSpacedPhonesRedactedInRemainingFields()
    {
        // Must-fix 8: free-text message dropped entirely (names/addresses
        // cannot be pattern-redacted); phone variants with separators
        // (+92 / spaced / dashed) redacted in the fields that do leave.
        var handler = new CapturingHandler();
        var reporter = CreateReporter(handler, new MonitoringOptions
        {
            IngestUrl = "https://monitoring.example.com",
            IngestKey = IngestKey,
            Service = "api 0300 1234567",
        });
        var exception = new InvalidOperationException(
            "Order failed for Ayesha Khan, House 12 Street 3, call +92 300 1234567 or 0300-123-4567");

        reporter.TryReport(exception, "/orders/+923001234567", 500, "+92-300-1234567");

        var (_, body) = await handler.Captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(
            "Exception message withheld; see exceptionType and endpoint.",
            doc.RootElement.GetProperty("message").GetString());
        foreach (var forbidden in new[]
                 {
                     "Ayesha", "House 12", "1234567", "0300", "+92", "Order failed",
                 })
            Assert.DoesNotContain(forbidden, body);
        Assert.Contains("[phone]", body);
    }

    [Fact]
    public async Task MiddlewareReportsUnhandled500AndStillResponds()
    {
        var recording = new RecordingReporter();
        var middleware = new PlatformExceptionMiddleware(
            _ => throw new InvalidOperationException("boom"),
            NullLogger<PlatformExceptionMiddleware>.Instance,
            recording);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        context.Request.Path = "/orders";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.Equal(500, context.Response.StatusCode);
        var report = Assert.Single(recording.Reports);
        Assert.Equal(500, report.Status);
        Assert.Equal("/orders", report.Path);
        Assert.False(string.IsNullOrEmpty(report.CorrelationId));
    }

    [Fact]
    public async Task MiddlewareDoesNotReport4xx()
    {
        var recording = new RecordingReporter();
        var middleware = new PlatformExceptionMiddleware(
            _ => throw new KeyNotFoundException("missing"),
            NullLogger<PlatformExceptionMiddleware>.Instance,
            recording);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        context.Request.Path = "/orders/1";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.Equal(404, context.Response.StatusCode);
        Assert.Empty(recording.Reports);
    }
}
