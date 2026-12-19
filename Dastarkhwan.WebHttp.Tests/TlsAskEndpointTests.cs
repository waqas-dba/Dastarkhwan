using System.Net;
using System.Net.Sockets;
using CoreKit.Store.Contracts;
using Dastarkhwan.Web.Deployment;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Phase 2 review R1-04/R3-05/R3-13: the on-demand TLS ask endpoint.
/// Exercised over real HTTP on a minimal host carrying the production
/// endpoint mapping and the production rate-limit registration, with the
/// domain resolver faked at its contract seam (the resolver's own
/// Active+primary+entitled legs are pinned by Store domain tests).
/// </summary>
public sealed class TlsAskEndpointTests
{
    private sealed class FakeResolver : IStoreDomainResolver
    {
        public Task<string?> ResolveSlugByHostAsync(string? host, CancellationToken ct = default)
            => Task.FromResult(host == "shop.example.com" ? "shop" : null);
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
        });
        // Bind both loopback families on a reserved port and address the
        // host as "localhost" (the WebHttpHost shape): some sandboxed /
        // proxied environments intercept raw 127.0.0.1 TCP but allow
        // localhost, and Kestrel cannot bind a dynamic port to localhost.
        var port = ReserveLoopbackPort();
        // H-2: Development DI validation, as in Program.cs/WebHttpHost.
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}", $"http://[::1]:{port}");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Platform:Host"] = "platform.example.com",
        });
        builder.Services.AddSingleton<IStoreDomainResolver, FakeResolver>();
        builder.Services.AddTlsAskRateLimiting();
        var app = builder.Build();
        app.UseRateLimiter();
        app.MapTlsAsk();
        await app.StartAsync();
        // Loopback-only test host: never route through an ambient
        // HTTP_PROXY (proxied CI/dev environments otherwise intercept
        // the request and the ask endpoint is never reached).
        return (app, new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://localhost:{port}"),
        });
    }

    private static int ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Approved_and_platform_domains_answer_200_everything_else_bare_404()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;

        // Active+primary+entitled custom domain (resolver approves).
        using (var ok = await client.GetAsync("/internal/tls-ask?domain=shop.example.com"))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("no-store", ok.Headers.CacheControl?.ToString());
        }
        // Normalization: case + trailing dot still approve.
        using (var ok = await client.GetAsync("/internal/tls-ask?domain=SHOP.example.com."))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        // Configured platform host approves without the resolver.
        using (var ok = await client.GetAsync("/internal/tls-ask?domain=platform.example.com"))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        // Unknown / pending / unentitled (resolver null), missing, and
        // oversized domains all answer the same bare 404 — no oracle.
        foreach (var path in new[]
                 {
                     "/internal/tls-ask?domain=unknown.example.com",
                     "/internal/tls-ask?domain=shop.example.com.evil.test",
                     "/internal/tls-ask",
                     "/internal/tls-ask?domain=",
                     $"/internal/tls-ask?domain={new string('a', 250)}.example.com",
                 })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task Rate_limit_is_partitioned_by_domain_not_one_global_bucket()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;

        // Exhaust one bogus domain's partition (all asks share this
        // client's IP, exactly as all production asks share Caddy's).
        HttpStatusCode last = HttpStatusCode.OK;
        for (var i = 0; i <= TlsAskEndpoint.PermitLimitPerDomain; i++)
        {
            using var response = await client.GetAsync(
                "/internal/tls-ask?domain=bogus.example.com");
            last = response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, last);

        // A legitimate domain's first certificate ask is NOT starved by
        // the bogus name's spam — the R1-04 defect this partition fixes.
        using var legit = await client.GetAsync("/internal/tls-ask?domain=shop.example.com");
        Assert.Equal(HttpStatusCode.OK, legit.StatusCode);
        using var platform = await client.GetAsync(
            "/internal/tls-ask?domain=platform.example.com");
        Assert.Equal(HttpStatusCode.OK, platform.StatusCode);
    }
}
