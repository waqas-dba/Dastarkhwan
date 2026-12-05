using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Coverage item (N-3, D-068; QA-5 residue): the identity-auth rate-limit
/// policy actually fires over HTTP. The policy (CoreKit.Identity,
/// IdentityRateLimiting.AuthPolicy = "identity-auth") is a fixed window of
/// 30 permits per 60 seconds, partitioned by client IP + normalized request
/// path, with no queue — so the 31st request to the SAME auth path from the
/// SAME address inside the window is rejected 429 while the first 30 pass
/// the limiter (and fail login on their merits: 401 for an unknown
/// identifier; captcha is Off by default and no account exists to lock out).
///
/// This test gets its OWN host instance, like the store.public rate-limit
/// test: the shared fixture's host RAISES Identity:RateLimit:PermitLimit to
/// 100 so its seed flow cannot trip the limiter, which would mask the
/// production boundary. The dedicated host restores the production permit
/// limit (30 — the IdentityRateLimitOptions default) via a configuration
/// override, leaving every other test value untouched; nothing else calls
/// the login route on this host, so the partition starts empty and the
/// boundary is exact regardless of execution order.
/// </summary>
public sealed class IdentityAuthRateLimitTests : IAsyncLifetime
{
    private WebHttpHost _host = null!;

    public async Task InitializeAsync() => _host = await WebHttpHost.StartAsync(
        new Dictionary<string, string?> { ["Identity:RateLimit:PermitLimit"] = "30" });

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task The_thirty_first_login_attempt_in_the_window_is_429()
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 31; i++)
        {
            using var response = await _host.Client.PostAsJsonAsync(
                "/identity/auth/login",
                new { email = "webhttp.ratelimit@example.com", password = "Wrong!Password-2026" });
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(30), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[30]);
    }
}
