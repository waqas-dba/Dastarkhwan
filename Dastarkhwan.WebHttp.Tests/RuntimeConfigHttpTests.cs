using System.Net;
using System.Text.Json;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>Backend-served public runtime config: anonymous
/// GET /runtime-config answers the FE contract
/// {platformHosts, map:{tileUrl, tileAttribution, geocodingUrl}}
/// with public values only and sane cache headers.</summary>
[Collection(WebHttpCollection.Name)]
public sealed class RuntimeConfigHttpTests
{
    private readonly WebHttpFixture _fixture;

    public RuntimeConfigHttpTests(WebHttpFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Runtime_config_answers_anonymously_with_public_shape()
    {
        var (status, body) = await _fixture.SendAsync(
            HttpMethod.Get, "/runtime-config", null);

        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Array, root.GetProperty("platformHosts").ValueKind);
        var map = root.GetProperty("map");
        Assert.Contains("tile.openstreetmap.org",
            map.GetProperty("tileUrl").GetString());
        Assert.Contains("OpenStreetMap",
            map.GetProperty("tileAttribution").GetString());
        Assert.Contains("nominatim.openstreetmap.org",
            map.GetProperty("geocodingUrl").GetString());
        // No secret-shaped field may ever ride this payload.
        Assert.DoesNotContain("key", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", body, StringComparison.OrdinalIgnoreCase);
    }
}
