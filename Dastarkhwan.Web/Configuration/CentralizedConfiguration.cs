using System.Text.RegularExpressions;

namespace Dastarkhwan.Web.Configuration;

/// <summary>
/// Centralized configuration startup guard (proposal §4.1/§4.5/§4.6/
/// §4.10), replacing the removed ${VAR} expander: standard ASP.NET
/// precedence applies (appsettings → appsettings.{Env} → User Secrets
/// in Development → environment → command line), crown-jewel secrets
/// may arrive as mounted files, and anything placeholder-shaped,
/// partially configured, or in an unknown environment refuses startup
/// naming the exact key — never a value.
/// </summary>
public static class CentralizedConfiguration
{
    /// <summary>The supported environment set. "SaaS" was deleted with
    /// its orphan appsettings file; unknown names refuse startup so a
    /// quasi-production environment cannot silently skip the
    /// Production posture legs. "Testing" is NOT in the set: no test
    /// host in this repo uses it (WebHttpHost runs Development), and
    /// in the production binary it would skip Production-only legs
    /// such as the RequireMfa hard check (review P3-7). A future test
    /// host that genuinely needs it must opt in explicitly via
    /// <see cref="AllowTestingEnvironmentVariable"/>.</summary>
    public static readonly string[] AllowedEnvironments =
        { "Development", "Staging", "Production" };

    /// <summary>Explicit opt-in that re-allows the Testing environment
    /// name (test hosts only; never set on a deployed host).</summary>
    public const string AllowTestingEnvironmentVariable =
        "DASTARKHWAN_ALLOW_TESTING_ENVIRONMENT";

    private static readonly Regex PlaceholderPattern =
        new(@"\$\{[^}]+\}", RegexOptions.Compiled);

    /// <summary>Call once in Program.cs before any service
    /// registration reads configuration.</summary>
    public static WebApplicationBuilder AddCentralizedConfiguration(
        this WebApplicationBuilder builder)
    {
        ValidateEnvironmentName(
            builder.Environment.EnvironmentName,
            allowTesting: string.Equals(
                Environment.GetEnvironmentVariable(AllowTestingEnvironmentVariable),
                "true", StringComparison.OrdinalIgnoreCase));
        ApplySecretFiles(builder);
        Validate(builder.Configuration, builder.Environment.IsDevelopment());
        return builder;
    }

    public static void ValidateEnvironmentName(
        string environmentName, bool allowTesting = false)
    {
        if (allowTesting
            && string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase))
            return;
        if (!AllowedEnvironments.Contains(environmentName, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"ASPNETCORE_ENVIRONMENT '{environmentName}' is not a supported environment. "
                + $"Supported: {string.Join(", ", AllowedEnvironments)}. "
                + "Unknown environments are refused so production posture checks cannot be skipped by a typo. "
                + $"(Testing is refused in the deployed binary; a test host may opt in with {AllowTestingEnvironmentVariable}=true.)");
    }

    /// <summary>Crown-jewel file secrets: when "&lt;Key&gt;File" names a
    /// mounted file, its trimmed contents become the value of Key,
    /// overriding any env value. A named-but-unreadable file refuses
    /// startup naming the key (never the contents).</summary>
    public static void ApplySecretFiles(WebApplicationBuilder builder)
    {
        var overrides = new Dictionary<string, string?>();
        foreach (var key in ConfigRegistry.SecretFileKeys)
        {
            var path = builder.Configuration[key + "File"];
            if (string.IsNullOrWhiteSpace(path))
                continue;
            string value;
            try
            {
                value = File.ReadAllText(path.Trim()).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"{key}File points at a secret file that cannot be read. "
                    + "Mount the file read-only for the container user (see docs/deployment/DEPLOYMENT.md) "
                    + $"or unset {key}File and supply {key} through the environment.");
            }
            if (value.Length == 0)
                throw new InvalidOperationException(
                    $"{key}File points at an empty secret file; refusing to start with an empty {key}.");
            overrides[key] = value;
        }
        if (overrides.Count > 0)
            builder.Configuration.AddInMemoryCollection(overrides);
    }

    /// <summary>Pure validation over a built configuration; separated
    /// for tests. Throws naming keys only.</summary>
    public static void Validate(IConfiguration configuration, bool isDevelopment)
    {
        RejectPlaceholders(configuration);
        if (isDevelopment)
            GuardDevelopment(configuration);
        else
            GuardSeedBlanking(configuration);
        GuardPartialIntegrations(configuration);
    }

    /// <summary>No ${VAR} placeholder may survive into runtime config
    /// (the expander that resolved them is removed; env binding is the
    /// mechanism now), and no secret-shaped key may hold an
    /// example/placeholder value.</summary>
    public static void RejectPlaceholders(IConfiguration configuration)
    {
        var offenders = new List<string>();
        foreach (var (key, value) in configuration.AsEnumerable())
        {
            if (string.IsNullOrEmpty(value))
                continue;
            if (PlaceholderPattern.IsMatch(value))
                offenders.Add(key);
            else if (ConfigRegistry.IsSecretKey(key) && IsPlaceholderSecret(value))
                offenders.Add(key);
        }
        if (offenders.Count > 0)
            throw new InvalidOperationException(
                "Configuration contains unresolved placeholder values for: "
                + string.Join(", ", offenders.Distinct(StringComparer.OrdinalIgnoreCase).Order())
                + ". Supply real values through User Secrets (Development), the protected "
                + "operator .env / secret files (production), or remove the key. "
                + "${VAR} expansion in appsettings is no longer supported.");
    }

    private static bool IsPlaceholderSecret(string value)
    {
        var v = value.Trim();
        return v.Contains("your-", StringComparison.OrdinalIgnoreCase)
            || v.Contains("example", StringComparison.OrdinalIgnoreCase)
            || v.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
            || v.Contains("changeme", StringComparison.OrdinalIgnoreCase)
            || v.Contains("change-me", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Development defence-in-depth (proposal §4.10):
    /// Development against a non-local database or non-local email
    /// base URL is refused — that combination is how a production
    /// host accidentally runs with dev posture (EF SQL logging,
    /// token-logging console email, auto-migrations).</summary>
    public static void GuardDevelopment(IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (!string.IsNullOrWhiteSpace(connection))
        {
            var host = ConnectionHost(connection);
            if (host is not null && !IsLocalHost(host))
                throw new InvalidOperationException(
                    "Development environment refuses a non-local ConnectionStrings:Default host. "
                    + "Point Development at a local database, or run with ASPNETCORE_ENVIRONMENT=Staging/Production "
                    + "for a remote database (Development enables SQL logging, console email and auto-migrations).");
        }
        var emailBase = configuration["Email:BaseUrl"];
        if (!string.IsNullOrWhiteSpace(emailBase)
            && Uri.TryCreate(emailBase, UriKind.Absolute, out var uri)
            && !IsLocalHost(uri.Host))
            throw new InvalidOperationException(
                "Development environment refuses a non-local Email:BaseUrl. "
                + "Use a localhost base URL in Development, or run Staging/Production for real email links.");
    }

    private static string? ConnectionHost(string connection)
    {
        foreach (var part in connection.Split(';'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var name = part[..eq].Trim();
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Server", StringComparison.OrdinalIgnoreCase))
            {
                var host = part[(eq + 1)..].Trim();
                var comma = host.IndexOf(',');
                if (comma > 0) host = host[..comma];
                var colon = host.LastIndexOf(':');
                if (colon > 0 && host.Count(c => c == ':') == 1) host = host[..colon];
                return host.Trim('[', ']');
            }
        }
        return null;
    }

    private static bool IsLocalHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || host is "127.0.0.1" or "::1";

    /// <summary>Seed blanking enforcement: outside Development, seed
    /// secrets left in configuration while seeding is disabled refuse
    /// startup — the ceremony values must be blanked and the process
    /// restarted, not left sitting in the operator .env.</summary>
    public static void GuardSeedBlanking(IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("Identity:Seed:Enabled"))
            return;
        var leftovers = new[]
            {
                "Identity:Seed:AdminPassword",
                "Identity:Seed:MfaEnrollmentToken",
            }
            .Where(k => !string.IsNullOrWhiteSpace(configuration[k]))
            .ToArray();
        if (leftovers.Length > 0)
            throw new InvalidOperationException(
                "Seed ceremony secrets are still configured while Identity:Seed:Enabled is false: "
                + string.Join(", ", leftovers)
                + ". Blank SEED_ADMIN_PASSWORD / SEED_MFA_ENROLLMENT_TOKEN in the operator .env and restart.");
    }

    /// <summary>Optional integrations are off cleanly or configured
    /// fully; a half-configured pair is named at startup instead of
    /// silently staying off (proposal §4.6).</summary>
    public static void GuardPartialIntegrations(IConfiguration configuration)
    {
        var monitoringUrl = configuration["Monitoring:IngestUrl"];
        var monitoringKey = configuration["Monitoring:IngestKey"];
        if (string.IsNullOrWhiteSpace(monitoringUrl) != string.IsNullOrWhiteSpace(monitoringKey))
            throw new InvalidOperationException(
                "Monitoring is partially configured: Monitoring:IngestUrl and Monitoring:IngestKey "
                + "must both be set (sender on) or both blank (sender off).");
        // Google sign-in: enabled requires the complete triple.
        // (Options validation in Identity is the second leg; this
        // guard fires before service registration, naming keys only.)
        if (configuration.GetValue<bool>("Identity:Google:Enabled"))
        {
            var missing = new[] { "Identity:Google:ClientId", "Identity:Google:ClientSecret",
                    "Identity:Google:RedirectUri" }
                .Where(key => string.IsNullOrWhiteSpace(configuration[key]))
                .ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException(
                    "Google sign-in is partially configured: Identity:Google:Enabled is true but "
                    + string.Join(", ", missing) + " is missing.");
        }
    }

    /// <summary>One startup log line naming configured/disabled
    /// integrations, no values (proposal §4.6).</summary>
    public static string IntegrationSummary(IConfiguration configuration)
    {
        var push = configuration.GetValue<bool>("Notifications:Push:Enabled")
            ? "push=enabled" : "push=disabled";
        var monitoring = string.IsNullOrWhiteSpace(configuration["Monitoring:IngestUrl"])
            ? "monitoring=disabled" : "monitoring=configured";
        var captcha = string.Equals(configuration["Identity:Captcha:Mode"], "Off",
                StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(configuration["Identity:Captcha:Mode"])
            ? "captcha=off" : "captcha=configured";
        var email = $"email={configuration["Email:Provider"] ?? "Console"}";
        var google = configuration.GetValue<bool>("Identity:Google:Enabled")
            ? "google-sign-in=enabled" : "google-sign-in=disabled";
        return $"Integrations: {email}, {push}, {monitoring}, {captcha}, {google}.";
    }
}
