using System.Diagnostics;

namespace Dastarkhwan.Web.ErrorHandling;

/// <summary>
/// Audit E-05: framework/short-circuit errors (fallback-policy 401/403,
/// unmatched-route 404, 405, bare Results.NotFound()/Forbid() such as the
/// media and platform-ingress oracle-free refusals) previously answered
/// with an empty body — a second error contract beside the canonical
/// D-059 envelope. This middleware wraps the pipeline and, when the
/// response is one of those statuses with no body written, emits the
/// canonical envelope with a generic code/detail. Oracle-free surfaces
/// stay oracle-free: the detail never names what was looked up. Responses
/// that already carry a body (every module producer) pass untouched, as
/// do health probes (200/503 are not in the set).
/// </summary>
public sealed class FrameworkErrorEnvelopeMiddleware
{
    private readonly RequestDelegate _next;

    public FrameworkErrorEnvelopeMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        await _next(context);

        var status = context.Response.StatusCode;
        if (context.Response.HasStarted
            || status is not (StatusCodes.Status401Unauthorized
                or StatusCodes.Status403Forbidden
                or StatusCodes.Status404NotFound
                or StatusCodes.Status405MethodNotAllowed
                or StatusCodes.Status429TooManyRequests)
            || context.Response.ContentLength is > 0
            || !string.IsNullOrEmpty(context.Response.ContentType))
            return;

        var (code, detail) = status switch
        {
            StatusCodes.Status401Unauthorized =>
                (ErrorCodes.NotAuthenticated, "Authentication is required."),
            StatusCodes.Status403Forbidden =>
                (ErrorCodes.Forbidden, "The operation is not permitted."),
            StatusCodes.Status404NotFound =>
                (ErrorCodes.NotFound, "The requested resource was not found."),
            StatusCodes.Status405MethodNotAllowed =>
                ("method_not_allowed", "The method is not allowed for this resource."),
            _ => ("rate_limited", "Too many requests. Please retry later."),
        };

        var result = ProblemDetailsFactory.Create(
            code, detail, status, Activity.Current?.Id ?? context.TraceIdentifier);
        await result.ExecuteAsync(context);
    }
}

public static class FrameworkErrorEnvelopeMiddlewareExtensions
{
    public static IApplicationBuilder UseFrameworkErrorEnvelope(this IApplicationBuilder builder)
        => builder.UseMiddleware<FrameworkErrorEnvelopeMiddleware>();
}
