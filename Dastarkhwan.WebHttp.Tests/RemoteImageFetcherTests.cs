using System.IO.Compression;
using System.Net;
using System.Text;
using Dastarkhwan.Web.Media;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Food-editor Concept A image link: the server fetch is the SSRF
/// boundary. These tests pin the refusals — private/reserved DNS
/// answers, redirects into private space, non-https/non-443, wrong
/// content type, oversize, timeout — and the one public success path,
/// all without real DNS or network (resolver/handler seams).
/// </summary>
public sealed class RemoteImageFetcherTests
{
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };
    private const long Max = 5L * 1024 * 1024;

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static RemoteImageFetcher Fetcher(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        string[]? addresses = null, TimeSpan? timeout = null)
        => new(
            resolve: (_, _) => Task.FromResult(
                (addresses ?? new[] { "93.184.216.34" }).Select(IPAddress.Parse).ToArray()),
            handlerFactory: (_, _) => new StubHandler(respond),
            timeout: timeout);

    private static HttpResponseMessage Image(byte[] bytes, string type = "image/png")
        => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type) },
            },
        };

    [Theory]
    [InlineData("127.0.0.1")] [InlineData("10.0.0.5")] [InlineData("172.16.1.1")]
    [InlineData("192.168.1.1")] [InlineData("169.254.169.254")] [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")] [InlineData("224.0.0.1")] [InlineData("255.255.255.255")]
    [InlineData("192.0.2.1")] [InlineData("198.51.100.1")] [InlineData("203.0.113.1")]
    [InlineData("::1")] [InlineData("fe80::1")] [InlineData("fd00::1")]
    [InlineData("ff02::1")] [InlineData("2001:db8::1")] [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    public void Non_public_addresses_are_refused(string ip)
        => Assert.False(RemoteImageFetcher.IsPublicAddress(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("93.184.216.34")] [InlineData("8.8.8.8")] [InlineData("2606:4700:4700::1111")]
    public void Public_addresses_are_allowed(string ip)
        => Assert.True(RemoteImageFetcher.IsPublicAddress(IPAddress.Parse(ip)));

    [Fact]
    public async Task Public_image_is_fetched()
    {
        var result = await Fetcher(_ => Image(Png))
            .FetchAsync("https://cdn.example.com/biryani.png", Max);
        Assert.True(result.IsValid);
        Assert.Equal(Png, result.Content);
        Assert.Equal("image/png", result.ContentType);
    }

    [Fact]
    public async Task Private_dns_answer_is_refused_before_any_fetch()
    {
        var fetched = false;
        var result = await Fetcher(_ => { fetched = true; return Image(Png); },
                addresses: new[] { "93.184.216.34", "10.0.0.5" })
            .FetchAsync("https://cdn.example.com/biryani.png", Max);
        Assert.False(result.IsValid);
        Assert.Equal("media.link_private", result.ErrorCode);
        Assert.False(fetched);
    }

    [Fact]
    public async Task Redirect_to_private_address_is_refused()
    {
        var calls = 0;
        var fetcher = new RemoteImageFetcher(
            resolve: (host, _) => Task.FromResult(new[]
            {
                IPAddress.Parse(host == "internal.example.com" ? "169.254.169.254" : "93.184.216.34"),
            }),
            handlerFactory: (_, _) => new StubHandler(_ =>
            {
                calls++;
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri("https://internal.example.com/latest/meta-data/");
                return response;
            }));
        var result = await fetcher.FetchAsync("https://cdn.example.com/biryani.png", Max);
        Assert.False(result.IsValid);
        Assert.Equal("media.link_private", result.ErrorCode);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("http://cdn.example.com/a.png")]
    [InlineData("https://cdn.example.com:8443/a.png")]
    [InlineData("https://user:pass@cdn.example.com/a.png")]
    [InlineData("https://localhost/a.png")]
    [InlineData("https://printer.local/a.png")]
    [InlineData("not a url")]
    public async Task Unsafe_url_shapes_are_refused(string url)
    {
        var result = await Fetcher(_ => Image(Png)).FetchAsync(url, Max);
        Assert.False(result.IsValid);
    }

    [Fact]
    public async Task Html_page_is_not_an_image()
    {
        var result = await Fetcher(_ => Image(Encoding.UTF8.GetBytes("<html>hi</html>"), "text/html"))
            .FetchAsync("https://cdn.example.com/page", Max);
        Assert.False(result.IsValid);
        Assert.Equal("media.link_not_image", result.ErrorCode);
    }

    [Fact]
    public async Task Oversize_body_is_refused()
    {
        var result = await Fetcher(_ => Image(new byte[2048]))
            .FetchAsync("https://cdn.example.com/big.png", maxBytes: 1024);
        Assert.False(result.IsValid);
        Assert.Equal("media.file_too_large", result.ErrorCode);
        Assert.Equal(413, result.StatusCode);
    }

    [Fact]
    public async Task Slow_link_times_out_plainly()
    {
        var fetcher = new RemoteImageFetcher(
            resolve: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }),
            handlerFactory: (_, _) => new SlowHandler(),
            timeout: TimeSpan.FromMilliseconds(100));
        var result = await fetcher.FetchAsync("https://cdn.example.com/slow.png", Max);
        Assert.False(result.IsValid);
        Assert.Equal("media.link_timeout", result.ErrorCode);
    }

    // Owner live report (iStock link failed): stock-photo CDNs
    // transcode silently and claim whatever the URL extension says.
    // Magic bytes must decide, in both mismatch directions, and a
    // generic octet-stream claim must not refuse a real picture.
    [Theory]
    [InlineData("image/webp")]           // JPEG bytes, WebP claim
    [InlineData("application/octet-stream")]
    [InlineData("binary/octet-stream")]
    public async Task Istock_style_jpeg_with_wrong_claimed_type_is_fetched(string claimed)
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 0x4A, 0x46, 0x49, 0x46, 0 };
        var result = await Fetcher(_ => Image(jpeg, claimed)).FetchAsync(
            "https://media.istockphoto.com/id/123456789/photo/biryani.jpg?s=612x612&w=0&k=20&c=abc123=",
            Max);
        Assert.True(result.IsValid);
        Assert.Equal(jpeg, result.Content);
        Assert.Equal("image/jpeg", result.ContentType);
    }

    [Fact]
    public async Task Webp_bytes_under_a_jpg_url_claiming_jpeg_are_fetched_as_webp()
    {
        var webp = Encoding.ASCII.GetBytes("RIFF\x24\0\0\0WEBPVP8 ");
        var result = await Fetcher(_ => Image(webp, "image/jpeg")).FetchAsync(
            "https://media.istockphoto.com/id/123456789/photo/biryani.jpg?s=612x612&w=0&k=20&c=abc123=",
            Max);
        Assert.True(result.IsValid);
        Assert.Equal("image/webp", result.ContentType);
    }

    [Fact]
    public async Task Gzip_encoded_picture_body_is_decoded()
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(Png, 0, Png.Length);
        var result = await Fetcher(_ =>
        {
            var response = Image(compressed.ToArray(), "image/png");
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        }).FetchAsync("https://media.istockphoto.com/id/1/photo/x.jpg?s=612x612", Max);
        Assert.True(result.IsValid);
        Assert.Equal(Png, result.Content);
        Assert.Equal("image/png", result.ContentType);
    }

    [Fact]
    public async Task Pdf_body_claiming_to_be_a_picture_is_refused()
    {
        var result = await Fetcher(_ =>
                Image(Encoding.ASCII.GetBytes("%PDF-1.4 fake"), "image/jpeg"))
            .FetchAsync("https://cdn.example.com/not-a-picture.jpg", Max);
        Assert.False(result.IsValid);
        Assert.Equal("media.link_not_image", result.ErrorCode);
    }
}
