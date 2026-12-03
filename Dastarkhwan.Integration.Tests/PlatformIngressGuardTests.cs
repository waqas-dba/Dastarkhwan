using System.Net;
using Dastarkhwan.Web.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

public sealed class PlatformIngressGuardTests
{
    [Fact]
    public async Task ProductionPlatformRequestFromUntrustedPeerIsNotFound()
    {
        var context = CreatePlatformContext("203.0.113.8", "admin.example.com");
        var nextCalled = false;
        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task ProductionPlatformRequestThroughConfiguredProxyContinues()
    {
        var proxy = IPAddress.Parse("192.0.2.10");
        var context = CreatePlatformContext(proxy.ToString(), "admin.example.com");
        var nextCalled = false;
        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, options => options.KnownProxies.Add(proxy));

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task ProductionPlatformRequestRequiresForwardedHost()
    {
        var proxy = IPAddress.Parse("192.0.2.10");
        var context = CreatePlatformContext(proxy.ToString(), forwardedHost: null);
        var middleware = CreateMiddleware(_ => Task.CompletedTask, options => options.KnownProxies.Add(proxy));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Fact]
    public async Task NonPlatformTrafficDoesNotRequireTrustedProxy()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/health/live";
        var nextCalled = false;
        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task DevelopmentPlatformRequestCanUseLocalHostWithoutProxy()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/platform/auth/mfa/setup";
        var nextCalled = false;
        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, environmentName: Environments.Development);

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task CaptureMiddlewareStoresSocketPeerAndForwardedHostBeforeForwarding()
    {
        var peer = IPAddress.Parse("192.0.2.10");
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = peer;
        context.Request.Headers["X-Forwarded-Host"] = "admin.example.com";
        var middleware = new PlatformIngressCaptureMiddleware(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context);

        Assert.Equal(peer, context.Items[PlatformIngressCaptureMiddleware.OriginalPeerItemKey]);
        Assert.Equal("admin.example.com", context.Items[PlatformIngressCaptureMiddleware.ForwardedHostItemKey]);
    }

    [Fact]
    public void TrustedProxyCanBeConfiguredAsAnIpNetwork()
    {
        var options = new ForwardedHeadersOptions();
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("192.0.2.0/24"));

        Assert.True(PlatformIngressGuardMiddleware.IsTrustedProxy(IPAddress.Parse("192.0.2.42"), options));
        Assert.False(PlatformIngressGuardMiddleware.IsTrustedProxy(IPAddress.Parse("192.0.3.42"), options));
    }

    private static DefaultHttpContext CreatePlatformContext(string peer, string? forwardedHost)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/platform/auth/mfa/setup";
        context.Items[PlatformIngressCaptureMiddleware.OriginalPeerItemKey] = IPAddress.Parse(peer);
        context.Items[PlatformIngressCaptureMiddleware.ForwardedHostItemKey] = forwardedHost;
        return context;
    }

    private static PlatformIngressGuardMiddleware CreateMiddleware(
        RequestDelegate next,
        Action<ForwardedHeadersOptions>? configure = null,
        string environmentName = "Production")
    {
        var options = new ForwardedHeadersOptions();
        configure?.Invoke(options);
        var environment = new TestHostEnvironment { EnvironmentName = environmentName };
        return new PlatformIngressGuardMiddleware(next, Options.Create(options), environment);
    }

    private sealed class TestHostEnvironment : IHostEnvironment, IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Dastarkhwan.Integration.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
