using System.Net;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Q-15d/Q-16/Q-17 public-surface pins: ETag revalidation on public
/// GETs (private + no-cache, handler still runs every request — only
/// an identical body answers 304), the store currency on the public
/// profile, the removed single-branch JSON endpoint, and the retained
/// domain-resolution seams answering one oracle-free 404.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class PublicSurfaceQualityHttpTests
{
    private readonly WebHttpFixture _fx;

    public PublicSurfaceQualityHttpTests(WebHttpFixture fx) => _fx = fx;

    private async Task<HttpResponseMessage> GetAsync(string path, string? ifNoneMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        if (ifNoneMatch is not null)
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        return await _fx.Host.Client.SendAsync(request);
    }

    [Theory]
    [InlineData("/s/{0}")]
    [InlineData("/s/{0}/branches")]
    public async Task Public_get_revalidates_with_etag(string template)
    {
        var path = string.Format(template, WebHttpSeed.PublicSlug);
        using var first = await GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var etag = first.Headers.ETag?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(etag));
        Assert.Contains("private", first.Headers.CacheControl?.ToString() ?? "");
        Assert.Contains("no-cache", first.Headers.CacheControl?.ToString() ?? "");
        Assert.NotEmpty(await first.Content.ReadAsStringAsync());

        using var second = await GetAsync(path, etag);
        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
        Assert.Empty(await second.Content.ReadAsStringAsync());

        // A stale validator gets the full body again, never a 304.
        using var stale = await GetAsync(path, "\"q15-stale\"");
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
    }

    [Fact]
    public async Task Public_profile_carries_store_currency()
    {
        using var response = await GetAsync($"/s/{WebHttpSeed.PublicSlug}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"currency\":\"PKR\"", body);
    }

    [Fact]
    public async Task Single_branch_json_endpoint_is_gone()
    {
        // Q-17 (L12-09): removed — no FE consumer. Navigation redirects
        // to the SPA branch route are pinned in SharePreviewTests.
        using var response = await GetAsync($"/s/{WebHttpSeed.PublicSlug}/branches/main");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/domains/resolve?host=no-such-shop.example")]
    [InlineData("/domains/resolve")]
    [InlineData("/domains/current")]
    [InlineData("/domains/current/storefront")]
    public async Task Retained_domain_seams_answer_one_oracle_free_404(string path)
    {
        using var response = await GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "");
    }
}
