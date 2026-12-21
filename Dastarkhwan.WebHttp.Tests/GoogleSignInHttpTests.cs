using System.Net;
using System.Text.Json;
using Dastarkhwan.Web.Configuration;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Google sign-in disabled shape (owner-approved 2026-12-21): this
/// harness configures no Google client and the identity.google_sign_in
/// flag is born dark, so the start/callback surface answers 404 and
/// runtime-config advertises google disabled with no client id —
/// the button stays absent, never fake/disabled.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class GoogleSignInHttpTests
{
    private readonly WebHttpFixture _fixture;

    public GoogleSignInHttpTests(WebHttpFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData("/identity/auth/google/start?intent=login")]
    [InlineData("/identity/auth/google/start?intent=register")]
    [InlineData("/identity/auth/google/callback?code=x&state=y")]
    [InlineData("/identity/auth/google/start?intent=link")]
    [InlineData("/identity/auth/google/pending")]
    public async Task Google_surface_is_404_while_disabled(string path)
    {
        var (status, _) = await _fixture.SendAsync(HttpMethod.Get, path, null);
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Runtime_config_advertises_google_disabled_without_client_id()
    {
        var (status, body) = await _fixture.SendAsync(HttpMethod.Get, "/runtime-config", null);
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        var google = doc.RootElement.GetProperty("google");
        Assert.False(google.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, google.GetProperty("clientId").ValueKind);
        Assert.DoesNotContain("secret", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Partial_google_config_refuses_startup_naming_keys_only()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Google:Enabled"] = "true",
                ["Identity:Google:ClientId"] = "some-client-id",
            })
            .Build();
        var ex = Assert.Throws<InvalidOperationException>(
            () => CentralizedConfiguration.GuardPartialIntegrations(config));
        Assert.Contains("Identity:Google:ClientSecret", ex.Message);
        Assert.Contains("Identity:Google:RedirectUri", ex.Message);
        Assert.DoesNotContain("some-client-id", ex.Message);
    }

    [Fact]
    public void Google_config_registry_classification()
    {
        Assert.True(ConfigRegistry.IsSecretKey("Identity:Google:ClientSecret"));
        Assert.False(ConfigRegistry.IsSecretKey("Identity:Google:ClientId"));
        Assert.Contains("Identity:Google:ClientSecret", ConfigRegistry.SecretFileKeys);
        Assert.Contains(ConfigRegistry.Entries,
            e => e.Key == "Identity:Google:ClientSecretFile"
                 && e.OperatorName == "GOOGLE_CLIENT_SECRET_FILE");
    }
}
