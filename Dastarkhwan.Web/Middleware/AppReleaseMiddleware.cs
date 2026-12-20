using System.Text.Json;

namespace Dastarkhwan.Web.Middleware;

/// <summary>
/// Client release identity + minimum-release gate (VER-04 follow-up).
/// The frontend sends X-App-Release on every API call, stamped from
/// its build identity (release id YYYY.MM.DD.N, docs/release §1; an
/// unstamped bundle honestly sends "unknown"). The value rides the
/// log scope of every request (sanitized — a release id is public,
/// but a header is attacker-controlled text and never reaches a log
/// unsanitized), so support can see which client release a request
/// came from.
///
/// The gate is OFF unless the operator configures
/// Compatibility:MinimumAppRelease (env
/// Compatibility__MinimumAppRelease): unset/blank/invalid never
/// blocks anything. When a valid minimum is configured, a MUTATING
/// request (POST/PUT/PATCH/DELETE) whose client release is missing,
/// unparseable or below the minimum is refused 409
/// { code: "client_too_old", minRelease } before any endpoint runs —
/// the documented "clear client_too_old + refresh prompt, never
/// silent corruption" for an operation an old tab must not perform.
/// Reads are never blocked: an old tab can still look, it just
/// cannot write until it refreshes onto the new bundle. Raising the
/// minimum is an operator act, taken only when a release is known
/// incompatible with older clients.
/// </summary>
public sealed class AppReleaseMiddleware
{
    public const string HeaderName = "X-App-Release";
    public const string MinimumReleaseConfigKey = "Compatibility:MinimumAppRelease";

    private readonly RequestDelegate _next;
    private readonly ILogger<AppReleaseMiddleware> _logger;
    private readonly string? _minimumRelease;
    private readonly long[]? _minimumSegments;

    public AppReleaseMiddleware(
        RequestDelegate next,
        string? minimumRelease,
        ILogger<AppReleaseMiddleware> logger)
    {
        _next = next;
        _logger = logger;
        if (!string.IsNullOrWhiteSpace(minimumRelease))
        {
            if (AppRelease.TryParse(minimumRelease, out var segments))
            {
                _minimumRelease = minimumRelease.Trim();
                _minimumSegments = segments;
            }
            else
            {
                // A misconfigured minimum must never block the shop:
                // warn loudly and run with the gate off.
                _logger.LogWarning(
                    "Compatibility:MinimumAppRelease value {MinimumRelease} is not a dotted-numeric release id (YYYY.MM.DD.N); the minimum-release gate is OFF.",
                    AppRelease.SanitizeForLog(minimumRelease));
            }
        }
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var raw = context.Request.Headers[HeaderName].FirstOrDefault();
        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["AppRelease"] = AppRelease.SanitizeForLog(raw) ?? "absent",
        }))
        {
            if (_minimumSegments is not null
                && AppRelease.IsMutating(context.Request.Method)
                && AppRelease.IsBelowMinimum(raw, _minimumSegments))
            {
                _logger.LogWarning(
                    "Refused mutating request from too-old client: method={Method} path={Path} clientRelease={ClientRelease} minRelease={MinRelease}.",
                    context.Request.Method, context.Request.Path,
                    AppRelease.SanitizeForLog(raw) ?? "absent", _minimumRelease);
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    code = "client_too_old",
                    minRelease = _minimumRelease,
                    message = "This version of Dastarkhwan is too old to save changes. Refresh the page to get the new version, then try again.",
                }), context.RequestAborted);
                return;
            }
            await _next(context);
        }
    }
}

/// <summary>Pure release-id rules, unit-tested: dotted-numeric
/// segments compared numerically, missing segments read as zero
/// (2026.12.20 == 2026.12.20.0 &lt; 2026.12.20.1).</summary>
public static class AppRelease
{
    public static bool IsMutating(string method)
        => HttpMethods.IsPost(method) || HttpMethods.IsPut(method)
            || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

    public static bool TryParse(string? value, out long[] segments)
    {
        segments = Array.Empty<long>();
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Trim().Split('.');
        if (parts.Length is < 2 or > 6) return false;
        var parsed = new long[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            // Digits only, bounded length: "unknown", a git sha and
            // header junk are all honestly unparseable (= too old
            // once a minimum is configured).
            if (parts[i].Length is 0 or > 9
                || !parts[i].All(char.IsAsciiDigit)
                || !long.TryParse(parts[i], out parsed[i]))
                return false;
        }
        segments = parsed;
        return true;
    }

    /// <summary>True when the client release is missing/unparseable
    /// or numerically below the configured minimum.</summary>
    public static bool IsBelowMinimum(string? clientRelease, long[] minimumSegments)
    {
        if (!TryParse(clientRelease, out var client)) return true;
        var length = Math.Max(client.Length, minimumSegments.Length);
        for (var i = 0; i < length; i++)
        {
            var c = i < client.Length ? client[i] : 0L;
            var m = i < minimumSegments.Length ? minimumSegments[i] : 0L;
            if (c != m) return c < m;
        }
        return false;
    }

    /// <summary>Header text safe for a log line/scope, or null when
    /// absent/unsafe (the CorrelationIdMiddleware discipline).</summary>
    public static string? SanitizeForLog(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > 64) return null;
        foreach (var c in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
                return null;
        }
        return trimmed;
    }
}
