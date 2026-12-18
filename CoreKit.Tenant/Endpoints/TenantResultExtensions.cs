using Microsoft.AspNetCore.Http;
using System.Linq;

namespace CoreKit.Tenant.Endpoints;

/// <summary>The one place that turns a TenantError into an HTTP status code.</summary>
public static class TenantResultExtensions
{
    public static IResult ToHttpResult(this TenantResult result, Func<IResult>? onSuccess = null)
        => result.IsSuccess ? (onSuccess?.Invoke() ?? Results.NoContent()) : result.Error!.ToHttpResult();

    public static IResult ToHttpResult<T>(this TenantResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : result.Error!.ToHttpResult();

    public static IResult ToHttpResult(this TenantError error)
    {
        var (statusCode, title) = MapErrorKind(error.Kind);

        return Results.Problem(
            detail: error.Message,
            statusCode: statusCode,
            title: title,
            type: $"urn:corekit:tenant:error:{error.Code}",
            // No instance (D-059, API-3): this extension used to hard-code
            // the instance to the root path on every problem — a wrong
            // value on every route but one. The canonical envelope omits
            // instance, as Identity and Access do.
            extensions: Extensions(error));
    }

    /// <summary>OB-09: canonical extensions, plus the additive "errors"
    /// field-error list on validation failures that carry one.</summary>
    private static Dictionary<string, object?> Extensions(TenantError error)
    {
        var extensions = new Dictionary<string, object?>
        {
            ["errorCode"] = error.Code,
            ["traceId"] = System.Diagnostics.Activity.Current?.Id
        };
        if (error.FieldErrors is { Count: > 0 } fieldErrors)
            extensions["errors"] = fieldErrors
                .Select(e => new { field = e.Field, message = e.Message }).ToArray();
        return extensions;
    }

    private static (int StatusCode, string Title) MapErrorKind(TenantErrorKind kind) => kind switch
    {
        TenantErrorKind.Validation => (StatusCodes.Status400BadRequest, "Invalid request"),
        TenantErrorKind.Unauthorized => (StatusCodes.Status401Unauthorized, "Unauthorized"),
        TenantErrorKind.Forbidden => (StatusCodes.Status403Forbidden, "Forbidden"),
        TenantErrorKind.NotFound => (StatusCodes.Status404NotFound, "Not found"),
        TenantErrorKind.Conflict => (StatusCodes.Status409Conflict, "Conflict"),
        _ => (StatusCodes.Status500InternalServerError, "Internal server error")
    };

    public static int StatusCodeFor(TenantErrorKind kind) => kind switch
    {
        TenantErrorKind.Validation => StatusCodes.Status400BadRequest,
        TenantErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
        TenantErrorKind.Forbidden => StatusCodes.Status403Forbidden,
        TenantErrorKind.NotFound => StatusCodes.Status404NotFound,
        TenantErrorKind.Conflict => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status500InternalServerError
    };
}