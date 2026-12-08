using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Configuration;

internal sealed class ForwardedHeadersStartupCheck : IHostedService
{
    private readonly ForwardedHeadersOptions _options;
    private readonly IHostEnvironment _env;
    private readonly ILogger<ForwardedHeadersStartupCheck> _log;

    public ForwardedHeadersStartupCheck(
        IOptions<ForwardedHeadersOptions> options,
        IHostEnvironment env,
        ILogger<ForwardedHeadersStartupCheck> log)
    {
        _options = options.Value; _env = env; _log = log;
    }

    public Task StartAsync(CancellationToken ct)
    {
        var hasProxyConfig = _options.KnownProxies.Count > 0 || _options.KnownIPNetworks.Count > 0;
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
        _log.LogInformation("ForwardedHeaders trusted proxies configured ({ProxyCount} proxies, {NetworkCount} networks).",
            _options.KnownProxies.Count, _options.KnownIPNetworks.Count);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
