using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Web.Configuration;

/// <summary>
/// Fails startup outside Development when platform hosts are configured but ForwardedHeaders has
/// no trusted proxy: PlatformIngressGuardMiddleware would then reject every /platform/* request.
///
/// The check reads the CONFIGURATION, not ForwardedHeadersOptions: the options' KnownProxies/
/// KnownIPNetworks always contain ASP.NET Core's loopback defaults, so inspecting the options made
/// this guard unconditionally pass (verified defect). Only an operator-supplied value counts.
/// </summary>
internal sealed class ForwardedHeadersStartupCheck : IHostedService
{
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _env;
    private readonly ILogger<ForwardedHeadersStartupCheck> _log;

    public ForwardedHeadersStartupCheck(
        IConfiguration configuration,
        IHostEnvironment env,
        ILogger<ForwardedHeadersStartupCheck> log)
    {
        _configuration = configuration; _env = env; _log = log;
    }

    public Task StartAsync(CancellationToken ct)
    {
        var configured = _configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>()
            ?? Array.Empty<string>();
        var hasProxyConfig = configured.Any(value => !string.IsNullOrWhiteSpace(value));
        if (!_env.IsDevelopment() && !hasProxyConfig)
        {
            // Without trusted proxies, PlatformIngressGuardMiddleware rejects every
            // /platform/* request (no peer can ever be trusted), so platform
            // administration is effectively bricked. Fail fast in Production instead
            // of deploying into a broken state.
            throw new InvalidOperationException(
                "ForwardedHeaders has no KnownProxies or KnownIPNetworks configured outside Development. " +
                "PlatformIngressGuardMiddleware requires a trusted proxy peer for all /platform/* requests. " +
                "Configure ForwardedHeaders:KnownProxies or KnownIPNetworks.");
        }
        _log.LogInformation(
            "ForwardedHeaders trusted proxies configured by configuration ({ProxyCount} entries).",
            configured.Count(value => !string.IsNullOrWhiteSpace(value)));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
