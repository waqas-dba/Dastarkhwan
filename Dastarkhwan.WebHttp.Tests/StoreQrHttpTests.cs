using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// A-02 over real HTTP (D-134): the tenant-plane issue surface and the
/// anonymous resolve surface, exercised against the shared fixture's
/// public Active store (tenant A). The resolve happy path is asserted
/// with a non-redirecting client so the 302 itself — status, Location and
/// no-store — is the observation, not the storefront page behind it.
/// The branch-scope happy path is NOT asserted here: the WebHttp harness
/// seeds no subscription entitlements, so no branch can be created
/// through the real surface in this fixture (the ST-08 HTTP-caveat
/// pattern — branch resolution is covered at the Store service/resolver
/// level in StoreStoreQrServiceTests).
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class StoreQrHttpTests
{
    private readonly WebHttpFixture _fixture;

    public StoreQrHttpTests(WebHttpFixture fixture) => _fixture = fixture;

    private HttpClient NoRedirectClient() => new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = _fixture.Client.BaseAddress
    };

    private async Task<string> IssueStoreQrAsync()
    {
        var (status, body) = await _fixture.SendAsync(HttpMethod.Post, "/store/qr", _fixture.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        var rawToken = doc.RootElement.GetProperty("rawToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(rawToken));
        // The payload URL is composed at the endpoint layer from the
        // configured PublicStorefront base (unset in this harness, so the
        // development fallback — request scheme + host — applies) and
        // ends with the resolve path carrying THIS token.
        var payloadUrl = doc.RootElement.GetProperty("payloadUrl").GetString();
        Assert.EndsWith($"/qr/{rawToken}", payloadUrl);
        return rawToken!;
    }

    [Fact]
    public async Task Issue_then_resolve_redirects_302_to_the_canonical_storefront()
    {
        var rawToken = await IssueStoreQrAsync();

        using var client = NoRedirectClient();
        using var response = await client.GetAsync($"/qr/{rawToken}");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode); // 302, never 301/308
        Assert.Equal($"/s/{WebHttpSeed.PublicSlug}", response.Headers.Location?.OriginalString);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task The_image_endpoint_renders_the_just_issued_code_as_a_png_download()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/store/qr/image");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fixture.TenantAToken);
        using var response = await _fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal($"dastarkhwan-qr-store-{WebHttpSeed.PublicSlug}.png",
            response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        var bytes = await response.Content.ReadAsByteArrayAsync();
        // PNG magic: 89 50 4E 47 0D 0A 1A 0A.
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes.Take(8).ToArray());
    }

    [Fact]
    public async Task Unknown_and_malformed_tokens_get_the_one_identical_404()
    {
        using var client = NoRedirectClient();
        foreach (var token in new[] { new string('z', 43), "not-a-token" })
        {
            using var response = await client.GetAsync($"/qr/{token}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            var body = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            // The canonical problem shape: the code rides in the body's
            // code field (the surface's one generic failure).
            Assert.Contains("store.qr_invalid", body, StringComparison.Ordinal);
        }
    }
}
