using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Coverage item (N-3, D-068; QA-5 residue): the identity-auth rate-limit
/// policy actually fires over HTTP. The policy (CoreKit.Identity,
/// IdentityRateLimiting.AuthPolicy = "identity-auth") is a fixed window of
/// 10 permits per 60 seconds, partitioned by client IP + normalized request
/// path, with no queue — so the 11th request to the SAME auth path from the
/// SAME address inside the window is rejected 429 while the first 10 pass
/// the limiter (and fail login on their merits: 401 for an unknown
/// identifier; captcha is Off by default and no account exists to lock out).
///
/// This test gets its OWN host instance, like the store.public rate-limit
/// test: the shared fixture's host RAISES Identity:RateLimit:PermitLimit to
/// 100 so its seed flow cannot trip the limiter, which would mask the
/// production boundary. The dedicated host restores the production permit
/// limit (10 — the IdentityRateLimitOptions default, matching the
/// shipped appsettings/.env.example value) via a configuration
/// override, leaving every other test value untouched; nothing else calls
/// the login route on this host, so the partition starts empty and the
/// boundary is exact regardless of execution order.
/// </summary>
public sealed class IdentityAuthRateLimitTests : IAsyncLifetime
{
    private WebHttpHost _host = null!;

    public async Task InitializeAsync() => _host = await WebHttpHost.StartAsync(
        new Dictionary<string, string?> { ["Identity:RateLimit:PermitLimit"] = "10" });

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task The_eleventh_login_attempt_in_the_window_is_429()
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++)
        {
            using var response = await _host.Client.PostAsJsonAsync(
                "/identity/auth/login",
                new { email = "webhttp.ratelimit@example.com", password = "Wrong!Password-2026" });
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(10), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[10]);
    }

    /// <summary>
    /// M4 (final auth review 2026-12-23): the 429 contract itself —
    /// canonical envelope with errorCode "rate_limited" plus a
    /// Retry-After header (seconds, within the 60s window) — pinned
    /// on a credential endpoint, so a middleware reorder cannot
    /// silently break either half while status-only tests stay
    /// green. Unexecuted in the sandbox (no dotnet); CI/owner run
    /// is the first verdict.
    /// </summary>
    [Fact]
    public async Task The_429_carries_the_rate_limited_envelope_and_retry_after()
    {
        HttpResponseMessage? rejected = null;
        for (var i = 0; i < 11; i++)
        {
            rejected?.Dispose();
            rejected = await _host.Client.PostAsJsonAsync(
                "/identity/auth/login",
                new { email = "webhttp.ratelimit@example.com", password = "Wrong!Password-2026" });
        }

        using (rejected)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, rejected!.StatusCode);

            Assert.True(rejected.Headers.TryGetValues("Retry-After", out var retryAfterValues),
                "429 response carries no Retry-After header.");
            var retryAfter = Assert.Single(retryAfterValues);
            Assert.True(int.TryParse(retryAfter, out var retryAfterSeconds),
                $"Retry-After '{retryAfter}' is not whole seconds.");
            Assert.InRange(retryAfterSeconds, 1, 60);

            using var doc = JsonDocument.Parse(
                await rejected.Content.ReadAsStringAsync());
            Assert.Equal(429, doc.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("rate_limited",
                doc.RootElement.GetProperty("errorCode").GetString());
        }
    }

    /// <summary>
    /// AUTH-BE-04: refresh has its own higher limit
    /// (Identity:RateLimit:RefreshPermitLimit, 60/min/IP from
    /// appsettings) — cookie possession is not credential guessing, so
    /// the 11th..60th refresh in the window still pass the limiter
    /// (failing on their merits: 401 for a bogus cookie) and only the
    /// 61st is 429. The credential limit above is untouched.
    /// </summary>
    [Fact]
    public async Task Refresh_is_limited_at_sixty_per_minute_not_the_credential_limit()
    {
        using var raw = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = _host.Client.BaseAddress,
        };
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 61; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/identity/auth/refresh")
            {
                Content = JsonContent.Create(new { }),
            };
            request.Headers.Add("Cookie", "dk_refresh=not-a-real-token");
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            using var response = await raw.SendAsync(request);
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(60), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[60]);
    }
}
