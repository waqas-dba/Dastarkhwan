using System.Diagnostics;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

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
///
/// One status correction: the fallback authorization policy (N-13)
/// challenges an anonymous caller before routing's own answer can surface,
/// so an unmatched route and a wrong-method route both answer 401 instead
/// of the framework's 404/405 (an authenticated caller already gets
/// 404/405). Those two shapes are not protected resources — no endpoint
/// exists, or the endpoint does not accept this method — so a bare 401
/// with no matched endpoint (404) or a method mismatch (405, with Allow)
/// is rewritten to the framework status. A 401 from a real, method-matched
/// endpoint is never touched.
/// </summary>
public sealed class FrameworkErrorEnvelopeMiddleware
{
    private readonly RequestDelegate _next;

    public FrameworkErrorEnvelopeMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        await _next(context);

        var status = context.Response.StatusCode;
        if (status == StatusCodes.Status401Unauthorized
            && !context.Response.HasStarted
            && context.Response.ContentLength is not > 0
            && string.IsNullOrEmpty(context.Response.ContentType))
        {
            var endpoint = context.GetEndpoint();
            if (endpoint is null)
            {
                status = StatusCodes.Status404NotFound;
                context.Response.StatusCode = status;
            }
            else if (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>() is { } methods
                && !methods.HttpMethods.Contains(context.Request.Method, StringComparer.OrdinalIgnoreCase)
                && !(HttpMethods.IsHead(context.Request.Method)
                    && methods.HttpMethods.Contains(HttpMethods.Get, StringComparer.OrdinalIgnoreCase)))
            {
                status = StatusCodes.Status405MethodNotAllowed;
                context.Response.StatusCode = status;
                context.Response.Headers.Allow = string.Join(", ", methods.HttpMethods);
            }
            else if (endpoint.DisplayName == "405 HTTP Method Not Supported"
                && endpoint.Metadata.Count == 0)
            {
                // Routing's own method-mismatch endpoint: no metadata, and
                // authorization challenged before its handler could answer
                // 405 with an Allow header. Restore the framework answer;
                // Allow is recovered from a literal-pattern endpoint for
                // the same path when one exists.
                status = StatusCodes.Status405MethodNotAllowed;
                context.Response.StatusCode = status;
                var path = (context.Request.Path.Value ?? string.Empty).Trim('/');
                var allowed = context.RequestServices
                    .GetServices<EndpointDataSource>()
                    .SelectMany(source => source.Endpoints)
                    .OfType<RouteEndpoint>()
                    .Where(candidate => string.Equals(
                        candidate.RoutePattern.RawText?.Trim('/'), path,
                        StringComparison.OrdinalIgnoreCase))
                    .SelectMany(candidate =>
                        candidate.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods
                        ?? Array.Empty<string>())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (allowed.Length > 0)
                    context.Response.Headers.Allow = string.Join(", ", allowed);
            }
        }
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
