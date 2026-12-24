using System.Diagnostics;
using CoreKit.Tenant.Resolution;

namespace Dastarkhwan.Web.Middleware;

/// <summary>
/// OPS-02 logging minimum: every log line of a request carries a
/// correlation id in its scope, rendered by the JSON console formatter
/// (appsettings Logging:Console). A caller-supplied X-Correlation-Id is
/// honoured only when it is a short token ([A-Za-z0-9._-], max 64) so
/// log injection through the header is impossible; otherwise the
/// server TraceIdentifier is used. The id is echoed on the response so
/// a user report can be matched to server logs. The same scope also
/// carries the Activity TraceId. No PII, no secrets: the scope carries
/// ids only.
/// </summary>
public sealed class CorrelationIdMiddleware
{
    public const string HeaderName = "X-Correlation-Id";
    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationIdMiddleware> _logger;

    public CorrelationIdMiddleware(
        RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = Sanitize(
            context.Request.Headers[HeaderName].FirstOrDefault())
            ?? context.TraceIdentifier;
        // TraceId is the OpenTelemetry/Activity id, which the exception
        // handler and monitoring reporter already use for their correlation;
        // putting it in the same scope makes every request log joinable
        // without a second lookup. It is a random id, not PII.
        var traceId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
        context.Items[HeaderName] = correlationId;
        context.Items["TraceId"] = traceId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlationId;
            return Task.CompletedTask;
        });
        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId,
            ["TraceId"] = traceId,
        }))
        {
            await _next(context);
        }
    }

    internal static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        if (trimmed.Length > 64)
            return null;
        foreach (var c in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
                return null;
        }
        return trimmed;
    }
}

/// <summary>
/// Adds the resolved tenant id (never tenant name/contact data) to the
/// log scope for the endpoint leg of the pipeline. Registered after
/// tenant resolution; requests without a resolved tenant (platform,
/// public, health) simply carry no TenantId scope value.
/// </summary>
public sealed class TenantLogScopeMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<TenantLogScopeMiddleware> _logger;

    public TenantLogScopeMiddleware(
        RequestDelegate next, ILogger<TenantLogScopeMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Items.TryGetValue(TenantContextItemKeys.TenantId, out var value)
            && value is Guid tenantId && tenantId != Guid.Empty)
        {
            using (_logger.BeginScope(new Dictionary<string, object>
            {
                ["TenantId"] = tenantId,
            }))
            {
                await _next(context);
                return;
            }
        }
        await _next(context);
    }
}
