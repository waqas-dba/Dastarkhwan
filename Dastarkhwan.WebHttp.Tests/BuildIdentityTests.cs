using System.Net;
using System.Text.Json;
using Dastarkhwan.Web.Composition;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>MVP-01 build identity: /version + health build stamp shape,
/// and the pure stamp-resolution rules. Public release facts only.</summary>
[Collection(WebHttpCollection.Name)]
public sealed class BuildIdentityTests
{
    private readonly WebHttpFixture _fx;
    public BuildIdentityTests(WebHttpFixture fx) => _fx = fx;

    [Fact]
    public async Task Version_endpoint_names_the_running_build()
    {
        using var response = await _fx.Client.GetAsync("/version");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("dastarkhwan-web", root.GetProperty("service").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("version").GetString()));
        var commit = root.GetProperty("commit").GetString();
        Assert.True(commit == "unknown" || commit!.All(c => Uri.IsHexDigit(c)),
            $"commit must be a sha or 'unknown', got '{commit}'");
        // No secret/config-shaped fields ever leave this endpoint.
        foreach (var forbidden in new[] { "connectionString", "signingKey", "password", "secret", "host" })
            Assert.False(root.TryGetProperty(forbidden, out _), forbidden);
    }

    [Fact]
    public async Task Health_live_carries_the_build_stamp()
    {
        using var response = await _fx.Client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("live", doc.RootElement.GetProperty("status").GetString());
        var build = doc.RootElement.GetProperty("build");
        Assert.Equal("dastarkhwan-web", build.GetProperty("service").GetString());
        Assert.False(string.IsNullOrWhiteSpace(build.GetProperty("commit").GetString()));
    }

    [Fact]
    public void Stamp_resolution_prefers_env_then_informational_suffix_then_unknown()
    {
        Assert.Equal("32d6ecb", BuildInfo.Resolve("32D6ECB", "2026-12-20T00:00:00Z", "1.0.0+aaaaaaa").Commit);
        Assert.Equal("2026-12-20T00:00:00Z",
            BuildInfo.Resolve("32d6ecb", "2026-12-20T00:00:00Z", null).BuiltAtUtc);
        var fromAssembly = BuildInfo.Resolve(null, null, "1.0.0+e67931c");
        Assert.Equal("1.0.0", fromAssembly.Version);
        Assert.Equal("e67931c", fromAssembly.Commit);
        Assert.Equal("unknown", BuildInfo.Resolve(null, null, "1.0.0").Commit);
        Assert.Equal("unknown", BuildInfo.Resolve(null, null, null).Commit);
        // A non-sha stamp is a misconfiguration, never echoed as a commit.
        Assert.Equal("unknown", BuildInfo.Resolve("not-a-sha!", null, null).Commit);
        Assert.Null(BuildInfo.Resolve(null, "  ", null).BuiltAtUtc);
    }
}
