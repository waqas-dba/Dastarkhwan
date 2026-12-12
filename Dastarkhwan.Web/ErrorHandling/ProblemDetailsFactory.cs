using Microsoft.AspNetCore.Http;

namespace Dastarkhwan.Web.ErrorHandling;

/// <summary>
/// RFC 9457 Problem Details factory for the platform exception handler,
/// emitting THE canonical error envelope (D-059, API-2) — the shape
/// Identity/Access/Tenant established and every producer now emits:
/// <c>type</c> = <c>urn:corekit:platform:error:{errorCode}</c>, a generic
/// human <c>title</c> for the status (never the code, never a URL-style
/// type), the machine code in the <c>errorCode</c> extension, a
/// <c>traceId</c> extension, and no <c>instance</c>. This factory was the
/// fourth, divergent shape before D-059 (an https-URL-style type and a
/// snake_case code vocabulary); both are gone.
/// </summary>
public static class ProblemDetailsFactory
{
    /// <summary>Creates a Problem Details response for an error.</summary>
    /// <param name="errorCode">Stable machine code (see <see cref="ErrorCodes"/>).</param>
    /// <param name="detail">Specific details about this occurrence.</param>
    /// <param name="statusCode">HTTP status code; the title is derived from it.</param>
    /// <param name="traceId">Trace identifier for correlation (optional).</param>
    public static IResult Create(
        string errorCode,
        string detail,
        int statusCode,
        string? traceId = null)
    {
        var problem = new Dictionary<string, object?>
        {
            ["type"] = $"urn:corekit:platform:error:{errorCode}",
            ["title"] = TitleForStatus(statusCode),
            ["status"] = statusCode,
            ["detail"] = detail,
            ["errorCode"] = errorCode,
            ["traceId"] = traceId
        };

        return Results.Json(problem, statusCode: statusCode, contentType: "application/problem+json");
    }

    /// <summary>
    /// The canonical title table — the same titles Identity/Access/Tenant map
    /// their error kinds through, plus the two statuses only the platform
    /// handler emits (503/504), whose generic titles are retained from the
    /// handler's previous per-exception titles.
    /// </summary>
    public static string TitleForStatus(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "Invalid request",
        StatusCodes.Status401Unauthorized => "Unauthorized",
        StatusCodes.Status403Forbidden => "Forbidden",
        StatusCodes.Status404NotFound => "Not found",
        StatusCodes.Status405MethodNotAllowed => "Method not allowed",
        StatusCodes.Status429TooManyRequests => "Too many requests",
        StatusCodes.Status409Conflict => "Conflict",
        StatusCodes.Status503ServiceUnavailable => "Service unavailable",
        StatusCodes.Status504GatewayTimeout => "Timed out",
        _ => statusCode >= 500 ? "Internal server error" : "Invalid request"
    };

    /// <summary>Maps an error kind to standard HTTP status code and title.</summary>
    public static (int StatusCode, string Title) Map(ErrorKind kind)
    {
        var statusCode = kind switch
        {
            ErrorKind.Validation => StatusCodes.Status400BadRequest,
            ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            ErrorKind.NotFound => StatusCodes.Status404NotFound,
            ErrorKind.Conflict => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status500InternalServerError
        };
        return (statusCode, TitleForStatus(statusCode));
    }
}

/// <summary>Standard error kinds matching RFC 9457 and common HTTP semantics.</summary>
public enum ErrorKind
{
    Validation,
    Unauthorized,
    Forbidden,
    NotFound,
    Conflict,
    Internal
}
