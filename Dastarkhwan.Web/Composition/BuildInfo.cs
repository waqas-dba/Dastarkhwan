using System.Reflection;

namespace Dastarkhwan.Web.Composition;

/// <summary>
/// MVP readiness MVP-01: the running build identifies itself. The commit
/// and build date are stamped at image-build time (Dockerfile build args
/// SOURCE_COMMIT / BUILD_DATE, passed by scripts/deploy-pair.sh) into the
/// assembly informational version ("1.0.0+&lt;sha&gt;") and the
/// DK_BUILD_SHA / DK_BUILD_DATE environment variables. These are public
/// release facts only — never secrets, configuration values, host names
/// or connection details. An unstamped local/dev build honestly reports
/// commit "unknown" instead of inventing one.
/// </summary>
public sealed record BuildInfoDto(string Service, string Version, string Commit, string? BuiltAtUtc);

public static class BuildInfo
{
    public const string UnknownCommit = "unknown";

    private static readonly BuildInfoDto Cached = Resolve(
        Environment.GetEnvironmentVariable("DK_BUILD_SHA"),
        Environment.GetEnvironmentVariable("DK_BUILD_DATE"),
        typeof(BuildInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static BuildInfoDto Current => Cached;

    /// <summary>Pure resolution, unit-tested: env stamp wins, then the
    /// informational-version "+sha" suffix, then "unknown".</summary>
    public static BuildInfoDto Resolve(string? envSha, string? envDate, string? informationalVersion)
    {
        var version = "1.0.0";
        string? suffixSha = null;
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var plus = informationalVersion.IndexOf('+');
            if (plus > 0)
            {
                version = informationalVersion[..plus];
                suffixSha = informationalVersion[(plus + 1)..];
            }
            else
            {
                version = informationalVersion.Trim();
            }
        }

        var commit = FirstUsable(envSha) ?? FirstUsable(suffixSha) ?? UnknownCommit;
        var builtAt = string.IsNullOrWhiteSpace(envDate) ? null : envDate.Trim();
        return new BuildInfoDto("dastarkhwan-web", version, commit, builtAt);
    }

    private static string? FirstUsable(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        // A stamp is a git sha (short or full hex). Anything else is a
        // misconfiguration and must not be echoed back as a "commit".
        return trimmed.Length is >= 7 and <= 40
            && trimmed.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')
            ? trimmed.ToLowerInvariant()
            : null;
    }
}
