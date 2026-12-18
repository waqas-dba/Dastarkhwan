using Microsoft.AspNetCore.Http;
using System.Linq;

namespace CoreKit.Identity.Endpoints;

/// <summary>The one place that turns an IdentityError into an HTTP status code using RFC 9457 Problem Details.</summary>
internal static class IdentityResultExtensions
{
    public static IResult ToHttpResult(this Common.IdentityResult result, Func<IResult>? onSuccess = null)
        => result.IsSuccess ? (onSuccess?.Invoke() ?? Results.NoContent()) : Problem(result.Error!);

    public static IResult ToHttpResult<T>(this IdentityResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : Problem(result.Error!);

    private static IResult Problem(Common.IdentityError error)
    {
        var (statusCode, title) = MapErrorKind(error.Kind);

        return Results.Problem(
            detail: error.Message,
            statusCode: statusCode,
            title: title,
            type: $"urn:corekit:identity:error:{error.Code}",
            extensions: Extensions(error));
    }

    /// <summary>OB-09: canonical extensions, plus the additive "errors"
    /// field-error list on validation failures that carry one.</summary>
    private static Dictionary<string, object?> Extensions(Common.IdentityError error)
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

    private static (int StatusCode, string Title) MapErrorKind(IdentityErrorKind kind) => kind switch
    {
        IdentityErrorKind.Validation => (StatusCodes.Status400BadRequest, "Invalid request"),
        IdentityErrorKind.Unauthorized => (StatusCodes.Status401Unauthorized, "Unauthorized"),
        IdentityErrorKind.Forbidden => (StatusCodes.Status403Forbidden, "Forbidden"),
        IdentityErrorKind.NotFound => (StatusCodes.Status404NotFound, "Not found"),
        IdentityErrorKind.Conflict => (StatusCodes.Status409Conflict, "Conflict"),
        _ => (StatusCodes.Status500InternalServerError, "Internal server error")
    };
}