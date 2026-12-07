using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Configuration;

internal sealed class ForwardedHeadersStartupCheck : IHostedService
{
    private readonly ForwardedHeadersOptions _options;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _env;
    private readonly ILogger<ForwardedHeadersStartupCheck> _log;

    public ForwardedHeadersStartupCheck(
        IOptions<ForwardedHeadersOptions> options,
        IConfiguration configuration,
        IHostEnvironment env,
        ILogger<ForwardedHeadersStartupCheck> log)
    {
        _options = options.Value; _configuration = configuration; _env = env; _log = log;
    }

    public Task StartAsync(CancellationToken ct)
    {
        var hasProxyConfig = _options.KnownProxies.Count > 0 || _options.KnownIPNetworks.Count > 0;
        if (!_env.IsDevelopment() && !hasProxyConfig)
        {
            var hasPlatformHost = !string.IsNullOrWhiteSpace(_configuration["Platform:Host"])
                || (_configuration.GetSection("Platform:Hosts").Get<string[]>()?.Any(h => !string.IsNullOrWhiteSpace(h)) == true);
            if (hasPlatformHost)
            {
                throw new InvalidOperationException(
                    "Platform:Host/Hosts is configured outside Development without ForwardedHeaders:KnownProxies or KnownIPNetworks. " +
                    "PlatformIngressGuardMiddleware rejects all /platform/* requests unless a trusted proxy peer is configured.");
            }

            _log.LogWarning(
                "ForwardedHeaders has no KnownProxies/KnownIPNetworks configured. " +
                "If this app is behind a load balancer, RemoteIpAddress will be the proxy IP, " +
                "affecting rate limiting and IP-based decisions. " +
                "Production /platform requests will also be denied unless the proxy peer is trusted. " +
                "Configure ForwardedHeaders:KnownProxies or KnownIPNetworks.");
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
