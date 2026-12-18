using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// THE canonical error envelope (D-059, API-2): the shape Identity, Access
/// and Tenant already emitted, now the one shape every producer in this
/// composition emits. An error response is an RFC 9457 ProblemDetails with:
/// <list type="bullet">
/// <item><c>type</c> = <c>urn:corekit:{module}:error:{errorCode}</c>;</item>
/// <item><c>title</c> = the generic human title for the status (never the code);</item>
/// <item><c>detail</c> = the failure's message;</item>
/// <item><c>errorCode</c> extension = the machine code (module-prefixed
/// values such as <c>store.*</c> / <c>subscription.*</c> are unchanged);</item>
/// <item><c>traceId</c> extension = <see cref="Activity.Current"/>'s id;</item>
/// <item>no <c>instance</c>.</item>
/// </list>
/// The old Subscription/Store shape (extension key <c>code</c>, title = the
/// code itself, no type, no traceId) is gone; there is no second envelope.
/// </summary>
internal static class CanonicalProblem
{
    public static IResult Create(string module, string code, string message, int statusCode)
        => Create(module, code, message, statusCode, null);

    /// <summary>The same canonical envelope with caller-supplied extension
    /// data merged in (A-08, D-132: a whole-batch failure's offending ids —
    /// ids only). The canonical errorCode/traceId extensions always win
    /// over a colliding caller key.</summary>
    public static IResult Create(string module, string code, string message, int statusCode,
        IReadOnlyDictionary<string, object?>? extraExtensions)
    {
        var extensions = new Dictionary<string, object?>();
        if (extraExtensions is not null)
            foreach (var pair in extraExtensions) extensions[pair.Key] = pair.Value;
        extensions["errorCode"] = code;
        extensions["traceId"] = Activity.Current?.Id;
        return Results.Problem(
            detail: message,
            statusCode: statusCode,
            title: TitleForStatus(statusCode),
            type: $"urn:corekit:{module}:error:{code}",
            extensions: extensions);
    }

    /// <summary>OB-09: the additive field-level validation extension —
    /// <c>errors: [{field, message}]</c> with JSON camelCase field paths
    /// of the caller's own input ("" = whole form). Returns null when
    /// there are no field errors, so non-validation problems keep the
    /// exact pre-OB-09 shape. detail/errorCode are never changed by
    /// this: detail remains the first message.</summary>
    public static IReadOnlyDictionary<string, object?>? ErrorsExtension(
        IEnumerable<(string Field, string Message)>? fieldErrors)
    {
        if (fieldErrors is null) return null;
        var errors = fieldErrors
            .Select(e => new { field = e.Field, message = e.Message })
            .ToArray();
        return errors.Length == 0
            ? null
            : new Dictionary<string, object?> { ["errors"] = errors };
    }

    /// <summary>OB-09: merge field errors into a caller's existing
    /// extension set (e.g. Access's used/limit facts, Catalog's
    /// itemIds/problems) without dropping either.</summary>
    public static IReadOnlyDictionary<string, object?>? WithFieldErrors(
        IReadOnlyDictionary<string, object?>? existing,
        IEnumerable<(string Field, string Message)>? fieldErrors)
    {
        var errors = ErrorsExtension(fieldErrors);
        if (errors is null) return existing;
        if (existing is null) return errors;
        var merged = new Dictionary<string, object?>();
        foreach (var pair in existing) merged[pair.Key] = pair.Value;
        foreach (var pair in errors) merged[pair.Key] = pair.Value;
        return merged;
    }

    /// <summary>OB-09: field errors straight from a FluentValidation
    /// result at an endpoint that validates inline (employee/platform
    /// staff/switch-tenant shapes). Property paths become the JSON
    /// camelCase paths the client sent.</summary>
    public static IReadOnlyDictionary<string, object?>? ErrorsExtension(
        FluentValidation.Results.ValidationResult validation)
        => ErrorsExtension(validation.Errors
            .Select(e => (JsonFieldPath(e.PropertyName), e.ErrorMessage))
            .Distinct().Take(50));

    private static string JsonFieldPath(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName)) return "";
        var parts = propertyName.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var bracket = part.IndexOf('[');
            var head = bracket >= 0 ? part[..bracket] : part;
            var tail = bracket >= 0 ? part[bracket..] : "";
            if (head.Length > 0) head = char.ToLowerInvariant(head[0]) + head[1..];
            parts[i] = head + tail;
        }
        return string.Join(".", parts);
    }

    /// <summary>
    /// The degenerate case of a failure that carries no machine code at all:
    /// the canonical title and traceId still apply, but no type/errorCode can
    /// be formed. Currently unreachable from the onboarding endpoint (every
    /// failure path sets a code); it exists so a future codeless failure
    /// degrades to the canonical envelope minus the code, not to a new shape.
    /// </summary>
    public static IResult CreateUncoded(string message, int statusCode)
        => Results.Problem(
            detail: message,
            statusCode: statusCode,
            title: TitleForStatus(statusCode),
            extensions: new Dictionary<string, object?>
            {
                ["traceId"] = Activity.Current?.Id
            });

    /// <summary>The canonical title table — identical to the one Identity,
    /// Access and Tenant map their error kinds through.</summary>
    public static string TitleForStatus(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "Invalid request",
        StatusCodes.Status401Unauthorized => "Unauthorized",
        StatusCodes.Status403Forbidden => "Forbidden",
        StatusCodes.Status404NotFound => "Not found",
        StatusCodes.Status409Conflict => "Conflict",
        _ => statusCode >= 500 ? "Internal server error" : "Invalid request"
    };
}
