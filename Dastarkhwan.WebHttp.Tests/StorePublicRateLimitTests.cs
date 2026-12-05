using System.Net;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Coverage item 7 (Theme C, QA-1, D-061): the store.public rate-limit policy
/// actually fires over HTTP. The policy is per-IP (60 permits/minute on the
/// storefront partition, STR-SEC-011) and every loopback request shares one
/// partition, so this test gets its OWN host instance — the shared fixture's
/// partition is already partly consumed by the surface tests, and a shared
/// partition would make the boundary count depend on execution order. On a
/// fresh host the boundary is exact: requests 1..60 pass the limiter (and 404
/// on the unknown slug), request 61 is rejected 429.
/// </summary>
public sealed class StorePublicRateLimitTests : IAsyncLifetime
{
    private WebHttpHost _host = null!;

    public async Task InitializeAsync() => _host = await WebHttpHost.StartAsync();

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task The_sixty_first_public_request_in_the_window_is_429()
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 61; i++)
        {
            using var response = await _host.Client.GetAsync($"/s/{WebHttpSeed.UnknownSlug}");
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(60), s => Assert.Equal(HttpStatusCode.NotFound, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[60]);
    }
}
