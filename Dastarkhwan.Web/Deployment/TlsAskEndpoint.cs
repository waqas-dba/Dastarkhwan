using System.Threading.RateLimiting;
using CoreKit.Store.Contracts;

namespace Dastarkhwan.Web.Deployment;

/// <summary>
/// On-demand TLS authorization for tenant custom domains (Phase 2 Lane C,
/// D-150 serving leg). The reverse proxy (Caddy, deploy/caddy/Caddyfile)
/// asks this endpoint before issuing a certificate for a host it does not
/// know statically: <c>GET /internal/tls-ask?domain={host}</c> answers 200
/// only when the host is an Active, primary, entitled custom domain (the
/// exact <see cref="IStoreDomainResolver"/> rule the storefront itself
/// uses) or a configured platform host; everything else answers the same
/// bare 404. Without this gate, anyone pointing DNS at the server could
/// make it mint certificates for arbitrary names (rate-limit exhaustion
/// and abuse); with it, certificates exist only for domains the platform
/// has verified and activated.
///
/// Exposure: the shipped Caddyfile deliberately does NOT proxy
/// /internal/* from the public internet — the ask call travels
/// container-to-container. The answer is in any case no oracle beyond
/// the existing anonymous GET /domains/resolve (same resolver, same
/// one-404 discipline).
///
/// Rate limiting (review R1-04/R3-13): this endpoint has its OWN policy
/// (<see cref="RateLimitPolicy"/>), partitioned by the REQUESTED DOMAIN,
/// never the shared store.public bucket. Every ask originates from the
/// Caddy container's single address, so an IP partition is one global
/// bucket for all tenant domains: TLS-handshake spam for bogus SNI names
/// could exhaust it and the resulting 429 would make Caddy refuse a
/// legitimate tenant domain's first certificate. Per-domain partitions
/// confine spam to the spammed name; missing/oversized domains share one
/// small invalid bucket. The host global limiter still caps total ask
/// volume from the proxy address. Partition keys come only from the
/// (length-capped) domain parameter of a container-internal call.
/// </summary>
public static class TlsAskEndpoint
{
    /// <summary>Own rate-limit policy name (never store.public).</summary>
    public const string RateLimitPolicy = "internal.tls-ask";

    /// <summary>Asks per minute for one requested domain. Certificate
    /// issuance needs a handful of asks (initial + retries); 30/min is
    /// generous for one name while confining per-name spam.</summary>
    public const int PermitLimitPerDomain = 30;

    /// <summary>Registers the tls-ask policy beside the host's other
    /// rate-limit policies (ServiceComposition.AddRateLimiting).</summary>
    public static IServiceCollection AddTlsAskRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(RateLimitPolicy, httpContext =>
            {
                var domain = httpContext.Request.Query["domain"].ToString();
                var key = string.IsNullOrWhiteSpace(domain) || domain.Length > 253
                    ? "tls-ask:invalid"
                    : $"tls-ask:domain:{domain.Trim().TrimEnd('.').ToLowerInvariant()}";
                return RateLimitPartition.GetFixedWindowLimiter(key,
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = PermitLimitPerDomain,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });
        });
        return services;
    }

    public static WebApplication MapTlsAsk(this WebApplication app)
    {
        app.MapGet("/internal/tls-ask", async (
            string? domain, HttpContext http, IStoreDomainResolver resolver,
            IConfiguration configuration, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253)
                return Results.NotFound();

            var host = domain.Trim().TrimEnd('.').ToLowerInvariant();

            // Configured platform hosts are first-party names; approving
            // them here keeps a proxy that routes every host through
            // on-demand issuance working. (The shipped Caddyfile lists
            // the platform host statically, so this is belt-and-braces.)
            foreach (var configured in PlatformHosts(configuration))
            {
                var configuredHost = configured.Split(':')[0].Trim().TrimEnd('.').ToLowerInvariant();
                if (string.Equals(host, configuredHost, StringComparison.Ordinal))
                    return Results.Ok();
            }

            var slug = await resolver.ResolveSlugByHostAsync(host, ct);
            return slug is null ? Results.NotFound() : Results.Ok();
        }).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);

        return app;
    }

    private static IEnumerable<string> PlatformHosts(IConfiguration configuration)
    {
        foreach (var host in configuration.GetSection("Platform:Hosts").Get<string[]>() ?? Array.Empty<string>())
            yield return host;
        var single = configuration["Platform:Host"];
        if (!string.IsNullOrWhiteSpace(single))
            foreach (var part in single.Split(new[] { ',', ';' },
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                yield return part;
    }
}
