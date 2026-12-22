using System.Net;
using System.Text.Json;
using CoreKit.Identity.Persistence;
using Dastarkhwan.Web.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
    public void Gate_summary_names_each_gate_without_secret_values()
    {
        // C-2: the startup line distinguishes config-off from
        // flag-off from host, and carries no client id / secret.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Google:Enabled"] = "true",
                ["Identity:Google:ClientId"] = "public-client-id.apps.googleusercontent.com",
                ["Identity:Google:ClientSecret"] = "do-not-log-me",
                ["Identity:Google:RedirectUri"] =
                    "https://app.example.com/identity/auth/google/callback",
            })
            .Build();
        var line = GoogleStartupGuard.GateSummary(config, "disabled");
        Assert.Contains("config=enabled", line);
        Assert.Contains("flag identity.google_sign_in=disabled", line);
        Assert.Contains("redirectHost=app.example.com", line);
        Assert.DoesNotContain("do-not-log-me", line);
        Assert.DoesNotContain("public-client-id", line);

        var off = GoogleStartupGuard.GateSummary(
            new ConfigurationBuilder().Build(), "not-evaluated");
        Assert.Contains("config=disabled", off);
        Assert.Contains("redirectHost=none", off);
    }

    [Fact]
    public async Task Enabled_config_with_missing_google_tables_refuses_startup()
    {
        // C-3: enabled before migration 20261221133219 is applied
        // must fail plainly naming the migration, not show a button
        // whose /start 500s. SQLite context with NO tables created
        // stands in for the unmigrated database.
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new IdentityDbContext(options);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => GoogleStartupGuard.EnsureTablesPresentAsync(db, googleConfigEnabled: true));
        Assert.Contains(GoogleStartupGuard.GoogleMigrationId, ex.Message);

        // Disabled config never touches the tables.
        await GoogleStartupGuard.EnsureTablesPresentAsync(db, googleConfigEnabled: false);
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

/// <summary>
/// C-1 (auth audit 2026-12-22): with Google CONFIGURED for a central
/// host, an authenticated linked owner signed in on a shop domain
/// must still get google/status (Disconnect reachability) — before
/// the fix it refused GoogleNotAvailable off-host. Enabled is masked
/// false off-host (linked state only, no Connect), runtime-config
/// keeps enabled=false/clientId=null off-host, and unauthenticated
/// status stays refused. Own host with Google config overrides; the
/// flag stays born-dark, so Enabled=false is also the central-host
/// truth here — the assertion that matters is 200 + linked off-host
/// where the old code refused.
/// </summary>
public sealed class GoogleStatusOffHostHttpTests : IAsyncLifetime
{
    private const string Email = "webhttp.google.status@example.com";
    private const string Password = "WebHttp!GoogleStatus-2026";
    private const string Mobile = "03002220003";
    private const string ClientId = "1234567890-test.apps.googleusercontent.com";

    private WebHttpHost _host = null!;
    private HttpClient _raw = null!;
    private string _accessToken = null!;

    public async Task InitializeAsync()
    {
        _host = await WebHttpHost.StartAsync(new Dictionary<string, string?>
        {
            ["Identity:Google:Enabled"] = "true",
            ["Identity:Google:ClientId"] = ClientId,
            ["Identity:Google:ClientSecret"] = "test-google-secret-9f2c7a41e5b83d06a1f4",
            ["Identity:Google:RedirectUri"] =
                "https://app.example.com/identity/auth/google/callback",
        });
        _raw = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = _host.Client.BaseAddress,
        };

        using var register = await PostJsonAsync("/identity/auth/register",
            new { email = Email, password = Password, displayName = "Status Owner", mobile = Mobile });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        var inbox = _host.Services.GetRequiredService<Dastarkhwan.Web.Email.DevEmailInbox>();
        string? token = null;
        for (var attempt = 0; attempt < 300 && token is null; attempt++)
        {
            token = inbox.Get(Email);
            if (token is null)
                await Task.Delay(100);
        }
        Assert.False(token is null, "No verification token reached the DevEmailInbox.");

        using var verify = await PostJsonAsync("/identity/auth/verify-email", new { token });
        Assert.Equal(HttpStatusCode.NoContent, verify.StatusCode);

        using var login = await PostJsonAsync("/identity/auth/login",
            new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        _accessToken = loginDoc.RootElement.GetProperty("accessToken").GetString()!;

        // Seed the link directly (the OAuth flow itself is covered by
        // the service suite with a fake provider).
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == Email);
        db.ExternalLogins.Add(new CoreKit.Identity.Entities.ExternalLogin
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Provider = CoreKit.Identity.Entities.ExternalLoginProviders.Google,
            ProviderSubject = "test-subject-status",
            EmailAtLink = Email,
            LinkedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        _raw.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Status_answers_off_central_host_for_authenticated_linked_user()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "/identity/auth/google/status");
        request.Headers.Host = "shop.example.com";
        request.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _accessToken);
        using var response = await _raw.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("linked").GetBoolean());
        Assert.Equal(Email, doc.RootElement.GetProperty("email").GetString());
        Assert.DoesNotContain(ClientId, body);
        Assert.DoesNotContain("secret", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Status_off_host_still_requires_authentication()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "/identity/auth/google/status");
        request.Headers.Host = "shop.example.com";
        using var response = await _raw.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Runtime_config_off_host_keeps_google_disabled_without_client_id()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/runtime-config");
        request.Headers.Host = "shop.example.com";
        using var response = await _raw.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        var google = doc.RootElement.GetProperty("google");
        Assert.False(google.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, google.GetProperty("clientId").ValueKind);
        Assert.DoesNotContain(ClientId, body);
    }

    private async Task<HttpResponseMessage> PostJsonAsync(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
        };
        return await _raw.SendAsync(request);
    }
}
