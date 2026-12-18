using Microsoft.AspNetCore.Http;
using System.Linq;

namespace CoreKit.Access.Endpoints;

/// <summary>The one place that turns an AccessError into an HTTP status code using RFC 9457 Problem Details.</summary>
public static class AccessResultExtensions
{
    public static IResult ToHttpResult(this AccessResult result, Func<IResult>? onSuccess = null)
        => result.IsSuccess ? (onSuccess?.Invoke() ?? Results.NoContent()) : result.Error!.ToHttpResult();

    public static IResult ToHttpResult<T>(this AccessResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : result.Error!.ToHttpResult();

    public static IResult ToHttpResult(this PlatformMemberResult result)
        => result.IsSuccess ? Results.Ok(result) : result.Error!.ToHttpResult();

    public static IResult ToHttpResult(this AccessError error)
    {
        var (statusCode, title) = MapErrorKind(error.Kind);

        return Results.Problem(
            detail: error.Message,
            statusCode: statusCode,
            title: title,
            type: $"urn:corekit:access:error:{error.Code}",
            extensions: Extensions(error));
    }

    /// <summary>OB-09: canonical extensions, plus the additive "errors"
    /// field-error list on validation failures that carry one.</summary>
    private static Dictionary<string, object?> Extensions(AccessError error)
    {
        var extensions = new Dictionary<string, object?>
        {
            ["errorCode"] = error.Code,
            ["traceId"] = System.Diagnostics.Activity.Current?.Id
        };
        if (error.Extensions is not null)
            foreach (var pair in error.Extensions) extensions[pair.Key] = pair.Value;
        if (error.FieldErrors is { Count: > 0 } fieldErrors)
            extensions["errors"] = fieldErrors
                .Select(e => new { field = e.Field, message = e.Message }).ToArray();
        return extensions;
    }

    private static (int StatusCode, string Title) MapErrorKind(AccessErrorKind kind) => kind switch
    {
        AccessErrorKind.Validation => (StatusCodes.Status400BadRequest, "Invalid request"),
        AccessErrorKind.Unauthorized => (StatusCodes.Status401Unauthorized, "Unauthorized"),
        AccessErrorKind.Forbidden => (StatusCodes.Status403Forbidden, "Forbidden"),
        AccessErrorKind.NotFound => (StatusCodes.Status404NotFound, "Not found"),
        AccessErrorKind.Conflict => (StatusCodes.Status409Conflict, "Conflict"),
        _ => (StatusCodes.Status500InternalServerError, "Internal server error")
    };
}