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
/// - no proxy (a proxy would bypass the pin), one total timeout,
///   and the body is read with a hard size cap. The claimed
///   Content-Type is NOT trusted (owner live report, iStock link):
///   stock-photo CDNs transcode silently — WebP bytes under a .jpg
///   URL claiming image/jpeg, JPEG claiming image/webp, or a plain
///   application/octet-stream — and refusing on the claim made
///   working picture links fail. The MAGIC BYTES decide: only a
///   real JPG/PNG/WebP body is accepted, under its detected type;
///   an HTML page or PDF fails the same check whatever it claims.
///   Content-Encoding is decoded explicitly (gzip/deflate/br — some
///   CDNs compress despite Accept-Encoding: identity, and the
///   compressed bytes then fail magic-byte validation) with the
///   size cap applied to the DECODED stream. The caller still
///   strips metadata and applies the tenant quota exactly like an
///   upload.
///
/// Resolver/handler seams exist only so tests can prove the refusals
/// without real DNS or network.
/// </summary>
public sealed class RemoteImageFetcher
{
    public const int MaxRedirects = 3;

    /// <summary>Backend picture-link length limit (characters);
    /// longer links refuse before any parsing/fetch.</summary>
    public const int MaxUrlLength = 2048;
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

    /// <summary>Wraps the body stream in the decoders its
    /// Content-Encoding names (applied in reverse order, per HTTP).
    /// Unknown encodings pass through raw — magic-byte validation
    /// then refuses whatever they actually are. The caller's size
    /// cap reads the decoded stream, so a compression bomb is
    /// refused at the cap, never buffered whole.</summary>
    private static Stream DecodeContentEncoding(
        Stream stream, ICollection<string> encodings)
    {
        var result = stream;
        foreach (var encoding in encodings.Reverse())
        {
            result = encoding.Trim().ToLowerInvariant() switch
            {
                "gzip" or "x-gzip" => new System.IO.Compression.GZipStream(
                    result, System.IO.Compression.CompressionMode.Decompress),
                "deflate" => new System.IO.Compression.DeflateStream(
                    result, System.IO.Compression.CompressionMode.Decompress),
                "br" => new System.IO.Compression.BrotliStream(
                    result, System.IO.Compression.CompressionMode.Decompress),
                _ => result,
            };
        }
        return result;
    }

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
        if (string.IsNullOrEmpty(text) || text.Length > MaxUrlLength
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

                // Bracketed IPv6 literal edge: Uri.Host may carry the
                // "[...]" brackets, which IPAddress.TryParse rejects —
                // the literal then fell through to DNS resolution
                // instead of the public-address check. Strip the
                // brackets (and refuse zone ids) so an IPv6 literal is
                // always classified here, never resolved.
                var host = uri.Host.Trim();
                if (host.StartsWith('[') && host.EndsWith(']'))
                    host = host[1..^1];
                if (host.Contains('%'))
                    return RemoteImageResult.Fail("media.link_private",
                        "That picture link points inside a private network, so it cannot be used. Choose the picture from your phone instead.");
                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literal))
                {
                    addresses = new[] { literal };
                }
                else
                {
                    try
                    {
                        addresses = await _resolve(host, timeout.Token);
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
                request.Headers.AcceptEncoding.ParseAdd("gzip, deflate, br");
                // Mozilla-compatible token: several stock-photo CDNs
                // 403 unknown bot agents on otherwise public picture
                // URLs; the agent still names itself honestly.
                request.Headers.UserAgent.ParseAdd(
                    "Mozilla/5.0 (compatible; Dastarkhwan/1.0; +image import)");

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

                // Declared length is only an early refusal when the
                // body is NOT compressed (a compressed length says
                // nothing about the decoded size the cap governs).
                var encodings = response.Content.Headers.ContentEncoding;
                if (encodings.Count == 0
                    && response.Content.Headers.ContentLength is { } declared
                    && declared > maxBytes)
                    return RemoteImageResult.Fail("media.file_too_large",
                        $"That picture is too big. Please use one smaller than {Math.Max(1, maxBytes / (1024 * 1024))} MB.",
                        StatusCodes.Status413PayloadTooLarge);

                await using var rawStream = await response.Content.ReadAsStreamAsync(timeout.Token);
                await using var stream = DecodeContentEncoding(rawStream, encodings);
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
                var bytes = buffer.ToArray();
                // Magic bytes decide, never the claimed Content-Type
                // or the URL extension (iStock-style CDN transcodes).
                var kind = MediaFileValidator.Detect(bytes);
                if (kind is not (MediaKind.Jpeg or MediaKind.Png or MediaKind.WebP))
                    return RemoteImageResult.Fail("media.link_not_image",
                        "That link is not a JPG, PNG or WebP picture. Paste a link to the picture itself, not a web page.");
                return RemoteImageResult.Ok(bytes, MediaFileValidator.ContentTypeOf(kind.Value));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return RemoteImageResult.Fail("media.link_timeout",
                "That picture link took too long. Try again, or choose the picture from your phone instead.",
                StatusCodes.Status504GatewayTimeout);
        }
        catch (Exception e) when (e is HttpRequestException or SocketException or IOException or InvalidDataException)
        {
            return RemoteImageResult.Fail("media.link_unreachable",
                "That picture link could not be reached. Check the link, or choose the picture from your phone instead.");
        }
    }
}
