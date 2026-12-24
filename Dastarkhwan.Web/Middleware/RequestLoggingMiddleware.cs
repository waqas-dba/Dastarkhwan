using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Web.Middleware;

/// <summary>
/// OPS-02 request completion log: one line per real request with method,
/// path (query string excluded), status, duration, and the correlation/trace
/// ids established by <see cref="CorrelationIdMiddleware"/>. Health,
/// version, runtime-config and favicon probes are skipped so polling
/// and browser noise does not flood the log.
/// </summary>
public sealed class RequestLoggingMiddleware
{
    private const string CorrelationItem = CorrelationIdMiddleware.HeaderName;
    private static readonly string[] SkippedPrefixes = ["/health", "/version", "/runtime-config", "/favicon.ico"];

    private readonly RequestDelegate _next;
    private readonly ILogger<RequestLoggingMiddleware> _logger;

    public RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (IsSkipped(context.Request.Path))
        {
            await _next(context);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await _next(context);
        }
        finally
        {
            stopwatch.Stop();
            var status = context.Response.StatusCode;
            var level = status >= 500 ? LogLevel.Error : status >= 400 ? LogLevel.Warning : LogLevel.Information;
            context.Items.TryGetValue(CorrelationItem, out var correlationId);
            context.Items.TryGetValue("TraceId", out var traceId);
            _logger.Log(
                level,
                "HTTP {Method} {Path} responded {StatusCode} in {DurationMs} ms | CorrelationId={CorrelationId} | TraceId={TraceId}",
                context.Request.Method,
                context.Request.Path,
                status,
                stopwatch.ElapsedMilliseconds,
                correlationId ?? "-",
                traceId ?? "-");
        }
    }

    private static bool IsSkipped(PathString path)
        => path.Value is { } value && SkippedPrefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}