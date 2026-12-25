using System.Net;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Coverage item 7 (Theme C, QA-1, D-061): the store.public rate-limit policy
/// actually fires over HTTP. Since FQA-018 the generous storefront
/// partition is 300 permits/minute per store+IP (STR-SEC-011; the old
/// 60/min/IP shared across all stores 429'd every shop behind one
/// carrier-NAT egress), and every loopback request here shares one
/// store+IP partition, so this test gets its OWN host instance — the
/// shared fixture's partition is already partly consumed by the
/// surface tests, and a shared partition would make the boundary
/// count depend on execution order. On a fresh host the boundary is
/// exact: requests 1..300 pass the limiter (and 404 on the unknown
/// slug), request 301 is rejected 429. Partition-key behaviour
/// (per-store isolation, case/malformed/host handling) is covered
/// unit-wise by StorePublicRateLimitPartitionTests in
/// Dastarkhwan.Integration.Tests.
/// </summary>
public sealed class StorePublicRateLimitTests : IAsyncLifetime
{
    private WebHttpHost _host = null!;

    public async Task InitializeAsync() => _host = await WebHttpHost.StartAsync();

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task The_301st_public_request_in_the_window_is_429()
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 301; i++)
        {
            using var response = await _host.Client.GetAsync($"/s/{WebHttpSeed.UnknownSlug}");
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(300), s => Assert.Equal(HttpStatusCode.NotFound, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[300]);
    }

    [Fact]
    public async Task Store_qr_resolution_draws_from_the_generous_partition_not_the_strict_one()
    {
        // A-02 (D-134): the strict partition was narrowed to
        // /qr/table… — a shop-wall store QR scanned by many customers
        // behind one NAT IP must draw from the generous partition
        // (300/min IP-only for this storeless route since FQA-018).
        // Proof by boundary: if /qr/{token} still sat in the strict
        // partition, an early request would already be 429; here requests 1..300
        // pass the limiter (and 404 on the unknown token) and only the
        // 301st is rejected.
        var token = new string('a', 43); // well-formed, never issued
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 301; i++)
        {
            using var response = await _host.Client.GetAsync($"/qr/{token}");
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(300), s => Assert.Equal(HttpStatusCode.NotFound, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[300]);
    }

    [Fact]
    public async Task Public_order_credential_routes_have_their_own_tighter_partition()
    {
        // S-01 (L4-01): status/receipt/cancel/whatsapp-link attempts
        // ride a dedicated 30/min/IP partition — credential guessing
        // and number/phone enumeration probing throttle independently
        // of, and tighter than, the generous storefront budget.
        // Boundary proof: requests 1..30 pass the limiter (404 on the
        // unknown order), the 31st is 429, and ordinary browsing from
        // the same IP is still served (its partition is untouched).
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 31; i++)
        {
            using var content = new StringContent(
                "{\"phone\":\"03001234567\"}", System.Text.Encoding.UTF8, "application/json");
            using var response = await _host.Client.PostAsync(
                $"/s/{WebHttpSeed.UnknownSlug}/orders/DK-main-20261217-0001/status", content);
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(30), s => Assert.Equal(HttpStatusCode.NotFound, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[30]);

        using var browsing = await _host.Client.GetAsync($"/s/{WebHttpSeed.UnknownSlug}");
        Assert.Equal(HttpStatusCode.NotFound, browsing.StatusCode);
    }

    [Fact]
    public async Task Public_order_credential_routes_match_case_insensitively()
    {
        // S-01 fix cycle 1: routing is case-insensitive, so a
        // capitalised credential path reaches the same handler — it
        // must land in the same 30/min partition, not slip into the
        // generous storefront budget by capitalisation. Same
        // boundary proof as the lowercase route: 1..30 pass the
        // limiter (404 on the unknown order), the 31st is 429, and
        // ordinary browsing from the same IP is still served.
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 31; i++)
        {
            using var content = new StringContent(
                "{\"phone\":\"03001234567\"}", System.Text.Encoding.UTF8, "application/json");
            using var response = await _host.Client.PostAsync(
                $"/S/{WebHttpSeed.UnknownSlug}/ORDERS/DK-main-20261217-0001/STATUS", content);
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(30), s => Assert.Equal(HttpStatusCode.NotFound, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[30]);

        using var browsing = await _host.Client.GetAsync($"/s/{WebHttpSeed.UnknownSlug}");
        Assert.Equal(HttpStatusCode.NotFound, browsing.StatusCode);
    }

    [Fact]
    public async Task Table_qr_validation_keeps_the_qr_table_partition()
    {
        // B9: /qr/table/* partition is 120/min/IP (polling diners behind
        // one NAT IP) — request 121 is 429.
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 121; i++)
        {
            using var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            using var response = await _host.Client.PostAsync("/qr/table/validate", content);
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(120), s => Assert.Equal(HttpStatusCode.NotFound, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[120]);
    }
}
