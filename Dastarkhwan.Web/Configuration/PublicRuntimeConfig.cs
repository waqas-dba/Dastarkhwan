using CoreKit.FeatureFlags.Contracts;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Configuration;

/// <summary>Public map-provider config ("Map" section). Public by
/// definition — tile/geocoding URLs are fetched by browsers; a
/// provider that needs a secret key must not be configured here.</summary>
public sealed class MapOptions
{
    public const string SectionName = "Map";
    // Free OSM/Nominatim defaults matching the FE client defaults;
    // appsettings carries the same values, and an empty env override
    // (compose forwards blank when unset) falls back to these in the
    // endpoint rather than blanking the public config.
    public const string DefaultTileUrl = "https://tile.openstreetmap.org/{z}/{x}/{y}.png";
    public const string DefaultTileAttribution =
        "&copy; <a href=\"https://www.openstreetmap.org/copyright\">OpenStreetMap</a> contributors";
    public const string DefaultGeocodingUrl = "https://nominatim.openstreetmap.org/search";

    public string? TileUrl { get; set; } = DefaultTileUrl;
    public string? TileAttribution { get; set; } = DefaultTileAttribution;
    public string? GeocodingUrl { get; set; } = DefaultGeocodingUrl;
}

/// <summary>
/// Backend-served PUBLIC runtime config (proposal §4.8, §6 decision 4):
/// platform hosts and map providers move off build-time VITE_* baking
/// to GET /runtime-config, the same pattern as the already
/// backend-served Firebase/captcha public config. Anonymous; contains
/// only public values, ever. Empty fields mean "not provided" and the
/// client keeps its build-time/default fallback.
/// </summary>
public static class PublicRuntimeConfig
{
    public static IServiceCollection AddPublicRuntimeConfig(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MapOptions>()
            .Bind(configuration.GetSection(MapOptions.SectionName))
            .Validate(o => IsPublicHttpUrlOrEmpty(o.TileUrl),
                "Map:TileUrl must be an absolute http(s) URL without embedded credentials, or empty.")
            .Validate(o => IsPublicHttpUrlOrEmpty(o.GeocodingUrl),
                "Map:GeocodingUrl must be an absolute http(s) URL without embedded credentials, or empty.")
            .Validate(o => o.TileAttribution is null || o.TileAttribution.Length <= 500,
                "Map:TileAttribution must be at most 500 characters.")
            .ValidateOnStart();
        return services;
    }

    private static bool IsPublicHttpUrlOrEmpty(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;
        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && string.IsNullOrEmpty(uri.UserInfo);
    }

    public static IEndpointRouteBuilder MapPublicRuntimeConfig(this IEndpointRouteBuilder app)
    {
        app.MapGet("/runtime-config", async (
            HttpContext http, IConfiguration configuration, IOptions<MapOptions> map,
            IOptions<GoogleSignInOptions> google) =>
        {
            // Public, slowly-changing config: short shared cache so a
            // host/map change propagates within a minute without a
            // rebuild; never private/no-store theatre for public data.
            http.Response.Headers.CacheControl = "public, max-age=60";
            var hosts = new List<string>();
            var single = configuration["Platform:Host"];
            if (!string.IsNullOrWhiteSpace(single))
                hosts.Add(single.Trim().ToLowerInvariant());
            foreach (var host in configuration.GetSection("Platform:Hosts").Get<string[]>()
                         ?? Array.Empty<string>())
            {
                // Compose forwards PLATFORM_HOSTS as one comma-separated
                // value in Platform__Hosts__0; split so both shapes work.
                foreach (var part in (host ?? string.Empty).Split(',',
                             StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var normalized = part.ToLowerInvariant();
                    if (!hosts.Contains(normalized))
                        hosts.Add(normalized);
                }
            }
            var m = map.Value;
            // Google sign-in public leg: enabled only when config
            // AND the born-dark identity.google_sign_in flag both
            // pass (same server truth the endpoints enforce), and
            // only the public client id is served - never the
            // secret. Flag evaluation uses the fixed platform
            // scope id (pre-tenant surface; literal parity with
            // AccessScope.PlatformId). Any failure = disabled.
            var googleEnabled = false;
            // Host-gated (security review P2-6): the Google leg is
            // advertised only on the central domain named by the
            // allowlisted RedirectUri — shop custom domains never
            // learn a client id or see an enabled Google surface.
            var onCentralHost = google.Value.IsConfigured
                && Uri.TryCreate(google.Value.RedirectUri.Trim(),
                       UriKind.Absolute, out var redirectUri)
                && string.Equals(http.Request.Host.Host, redirectUri.Host,
                       StringComparison.OrdinalIgnoreCase)
                && (http.Request.Host.Port is not { } requestPort
                    || requestPort == redirectUri.Port);
            if (onCentralHost
                && http.RequestServices.GetService<IFeatureFlagEvaluator>() is { } flags)
            {
                try
                {
                    googleEnabled = await flags.IsEnabledAsync(
                        KnownFeatureFlags.IdentityGoogleSignIn,
                        Guid.Parse("00000000-0000-0000-0000-000000000001"),
                        http.RequestAborted);
                }
                catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
                {
                    googleEnabled = false;
                }
            }
            return Results.Json(new
            {
                platformHosts = hosts,
                map = new
                {
                    tileUrl = string.IsNullOrWhiteSpace(m.TileUrl)
                        ? MapOptions.DefaultTileUrl : m.TileUrl,
                    tileAttribution = string.IsNullOrWhiteSpace(m.TileAttribution)
                        ? MapOptions.DefaultTileAttribution : m.TileAttribution,
                    geocodingUrl = string.IsNullOrWhiteSpace(m.GeocodingUrl)
                        ? MapOptions.DefaultGeocodingUrl : m.GeocodingUrl,
                },
                google = new
                {
                    enabled = googleEnabled,
                    clientId = googleEnabled
                        ? google.Value.ClientId.Trim() : null,
                },
            });
        }).AllowAnonymous();
        return app;
    }
}
