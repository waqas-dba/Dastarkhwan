using System.Net;
using System.Net.Sockets;

namespace Dastarkhwan.Web.Media;

/// <summary>Outcome of fetching a remote picture for POST /media/import-url.</summary>
public sealed record RemoteImageResult(
    byte[]? Content, string? ContentType, string? ErrorCode, string? ErrorMessage, int StatusCode)
{
    public bool IsValid => Content is not null;
    public static RemoteImageResult Ok(byte[] content, string contentType)
        => new(content, contentType, null, null, StatusCodes.Status200OK);
    public static RemoteImageResult Fail(string code, string message, int status = StatusCodes.Status400BadRequest)
        => new(null, null, code, message, status);
}

/// <summary>
/// Server-side fetch of a tenant-supplied image link, so the picture is
/// copied into the shop's own media storage instead of hotlinked
/// (food-editor Concept A, 2026-12-30). This is the SSRF boundary, so
/// every hop is treated as hostile:
///
/// - https only, port 443 only, no user-info, no localhost/.local/
///   .internal names;
/// - the host is resolved HERE and EVERY returned address must be a
///   public address (private, loopback, link-local, CGNAT, multicast,
///   documentation, benchmarking and other reserved ranges refuse,
///   IPv4 and IPv6, including IPv4-mapped IPv6);
/// - the TCP connection is PINNED to a validated address via
///   SocketsHttpHandler.ConnectCallback, so a DNS answer that changes
///   between check and connect (rebinding) cannot redirect the fetch
///   inward; TLS still authenticates the original host name;
/// - redirects are followed manually (max 3) and each target goes
///   through the same validation — a public URL cannot bounce the
///   fetch to a private address;
/// - no proxy (a proxy would bypass the pin), no automatic
///   decompression, one total timeout, the response Content-Type must
///   be JPG/PNG/WebP and the body is read with a hard size cap. The
///   caller still magic-byte validates, strips metadata and applies
///   the tenant quota exactly like an upload.
///
/// Resolver/handler seams exist only so tests can prove the refusals
/// without real DNS or network.
/// </summary>
public sealed class RemoteImageFetcher
{
    public const int MaxRedirects = 3;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<Uri, IPAddress[], HttpMessageHandler> _handlerFactory;
    private readonly TimeSpan _timeout;

    public RemoteImageFetcher(
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Func<Uri, IPAddress[], HttpMessageHandler>? handlerFactory = null,
        TimeSpan? timeout = null)
    {
        _resolve = resolve ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        _handlerFactory = handlerFactory ?? PinnedHandler;
        _timeout = timeout ?? DefaultTimeout;
    }

    private static HttpMessageHandler PinnedHandler(Uri uri, IPAddress[] addresses)
        => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = async (context, ct) =>
            {
                // Pin to a validated address; the handler still does TLS
                // against context.DnsEndPoint.Host (the original name),
                // so certificate/SNI checks are unchanged.
                Exception? last = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true,
                    };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception e) when (e is SocketException or OperationCanceledException)
                    {
                        last = e;
                        socket.Dispose();
                        if (e is OperationCanceledException) throw;
                    }
                }
                throw last ?? new SocketException((int)SocketError.HostNotFound);
            },
        };

    /// <summary>True only for a globally routable unicast address.</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] switch
            {
                0 => false,                                   // "this host" / software
                10 => false,                                  // private
                100 when b[1] is >= 64 and <= 127 => false,   // CGNAT 100.64/10
                127 => false,                                 // loopback
                169 when b[1] == 254 => false,                // link-local (cloud metadata)
                172 when b[1] is >= 16 and <= 31 => false,    // private
                192 when b[1] == 0 && b[2] == 0 => false,     // 192.0.0.0/24 protocol assignments
                192 when b[1] == 0 && b[2] == 2 => false,     // TEST-NET-1
                192 when b[1] == 88 && b[2] == 99 => false,   // 6to4 relay anycast (deprecated)
                192 when b[1] == 168 => false,                // private
                198 when b[1] is 18 or 19 => false,           // benchmarking
                198 when b[1] == 51 && b[2] == 100 => false,  // TEST-NET-2
                203 when b[1] == 0 && b[2] == 113 => false,   // TEST-NET-3
                >= 224 => false,                              // multicast + reserved + broadcast
                _ => true,
            };
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            // Only global unicast 2000::/3, minus the special ranges
            // inside it that embed or alias other addresses.
            if ((b[0] & 0xE0) != 0x20) return false;
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false; // documentation
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false; // Teredo
            if (b[0] == 0x20 && b[1] == 0x02) return false;                                 // 6to4
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x02) return false; // benchmarking
            if (b[0] == 0x20 && b[1] == 0x01 && (b[2] & 0xF0) == 0x10) return false;        // ORCHID
            return true;
        }
        return false;
    }

    private static string? ValidateUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
            return "The picture link must start with https://";
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return "That picture link cannot be used. Paste the plain https:// address of the picture.";
        if (uri.Port != 443)
            return "That picture link cannot be used. Paste the plain https:// address of the picture.";
        var host = uri.Host.TrimEnd('.');
        if (host.Length == 0
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase))
            return "That picture link points inside a private network, so it cannot be used.";
        return null;
    }

    public async Task<RemoteImageResult> FetchAsync(string? url, long maxBytes, CancellationToken ct = default)
    {
        var text = url?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 2048
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return RemoteImageResult.Fail("media.link_invalid",
                "That does not look like a picture link. Paste the whole https:// address of the picture.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            for (var hop = 0; ; hop++)
            {
                if (ValidateUri(uri) is { } problem)
                    return RemoteImageResult.Fail("media.link_invalid", problem);

                IPAddress[] addresses;
                if (IPAddress.TryParse(uri.Host, out var literal))
                {
                    addresses = new[] { literal };
                }
                else
                {
                    try
                    {
                        addresses = await _resolve(uri.Host, timeout.Token);
                    }
                    catch (Exception e) when (e is SocketException or ArgumentException)
                    {
                        return RemoteImageResult.Fail("media.link_unreachable",
                            "That picture link could not be reached. Check the link, or choose the picture from your phone instead.");
                    }
                }
                if (addresses.Length == 0 || addresses.Any(a => !IsPublicAddress(a)))
                    return RemoteImageResult.Fail("media.link_private",
                        "That picture link points inside a private network, so it cannot be used. Choose the picture from your phone instead.");

                using var handler = _handlerFactory(uri, addresses);
                using var client = new HttpClient(handler, disposeHandler: false)
                {
                    Timeout = System.Threading.Timeout.InfiniteTimeSpan,
                };
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Accept.ParseAdd("image/jpeg, image/png, image/webp");
                request.Headers.AcceptEncoding.ParseAdd("identity");
                request.Headers.UserAgent.ParseAdd("Dastarkhwan/1.0 (+image import)");

                using var response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect)
                {
                    var location = response.Headers.Location;
                    if (location is null || hop >= MaxRedirects)
                        return RemoteImageResult.Fail("media.link_unreachable",
                            "That picture link kept sending us elsewhere and never gave a picture. Choose the picture from your phone instead.");
                    uri = new Uri(uri, location);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    return RemoteImageResult.Fail("media.link_unreachable",
                        "That picture link did not give a picture. Check the link opens the picture itself, or choose the picture from your phone instead.");

                var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (mediaType is not ("image/jpeg" or "image/jpg" or "image/png" or "image/webp"))
                    return RemoteImageResult.Fail("media.link_not_image",
                        "That link is not a JPG, PNG or WebP picture. Paste a link to the picture itself, not a web page.");
                if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
                    return RemoteImageResult.Fail("media.file_too_large",
                        $"That picture is too big. Please use one smaller than {Math.Max(1, maxBytes / (1024 * 1024))} MB.",
                        StatusCodes.Status413PayloadTooLarge);

                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > maxBytes)
                        return RemoteImageResult.Fail("media.file_too_large",
                            $"That picture is too big. Please use one smaller than {Math.Max(1, maxBytes / (1024 * 1024))} MB.",
                            StatusCodes.Status413PayloadTooLarge);
                }
                if (buffer.Length == 0)
                    return RemoteImageResult.Fail("media.link_not_image",
                        "That link gave an empty file, not a picture.");
                return RemoteImageResult.Ok(buffer.ToArray(),
                    mediaType == "image/jpg" ? "image/jpeg" : mediaType);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return RemoteImageResult.Fail("media.link_timeout",
                "That picture link took too long. Try again, or choose the picture from your phone instead.",
                StatusCodes.Status504GatewayTimeout);
        }
        catch (Exception e) when (e is HttpRequestException or SocketException or IOException)
        {
            return RemoteImageResult.Fail("media.link_unreachable",
                "That picture link could not be reached. Check the link, or choose the picture from your phone instead.");
        }
    }
}
