using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Middleware;

/// <summary>
/// Captures the socket peer and forwarded host before forwarded-header processing can replace
/// connection/request values with proxy-provided values.
/// </summary>
public sealed class PlatformIngressCaptureMiddleware
{
    public const string OriginalPeerItemKey = "Dastarkhwan.Platform.OriginalPeer";
    public const string ForwardedHostItemKey = "Dastarkhwan.Platform.ForwardedHost";

    private readonly RequestDelegate _next;

    public PlatformIngressCaptureMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context)
    {
        context.Items[OriginalPeerItemKey] = context.Connection.RemoteIpAddress;
        context.Items[ForwardedHostItemKey] = context.Request.Headers["X-Forwarded-Host"].ToString();
        return _next(context);
    }
}

/// <summary>
/// In non-development environments, platform endpoints are reachable only through a configured
/// trusted proxy that supplied the forwarded host used by RequireHost. The proxy must replace
/// client-supplied X-Forwarded-Host and Host values with its validated external host.
/// </summary>
public sealed class PlatformIngressGuardMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ForwardedHeadersOptions _options;
    private readonly IHostEnvironment _environment;

    public PlatformIngressGuardMiddleware(
        RequestDelegate next,
        IOptions<ForwardedHeadersOptions> options,
        IHostEnvironment environment)
    {
        _next = next;
        _options = options.Value;
        _environment = environment;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/platform") || _environment.IsDevelopment())
        {
            await _next(context);
            return;
        }

        var peer = context.Items.TryGetValue(PlatformIngressCaptureMiddleware.OriginalPeerItemKey, out var peerValue)
            ? peerValue as IPAddress
            : null;
        var forwardedHost = context.Items.TryGetValue(PlatformIngressCaptureMiddleware.ForwardedHostItemKey, out var hostValue)
            ? hostValue as string
            : null;

        if (!IsTrustedProxy(peer, _options) || string.IsNullOrWhiteSpace(forwardedHost))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await _next(context);
    }

    public static bool IsTrustedProxy(IPAddress? address, ForwardedHeadersOptions options)
    {
        if (address is null)
            return false;

        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return options.KnownProxies.Any(proxy => AddressEquals(proxy, normalized)) ||
               options.KnownIPNetworks.Any(network => network.Contains(normalized));
    }

    private static bool AddressEquals(IPAddress left, IPAddress right)
    {
        var normalizedLeft = left.IsIPv4MappedToIPv6 ? left.MapToIPv4() : left;
        return normalizedLeft.Equals(right);
    }
}
