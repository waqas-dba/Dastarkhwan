using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// The shared host + seed for the HTTP surface tests. Seeding goes through the
/// REAL HTTP surface wherever a route exists (register → verify-email → login →
/// onboarding → login → store create/profile/activate), so the fixture itself
/// exercises the pipeline the tests then assert against; the one non-HTTP seam
/// is reading the verification token out of the host's own Development inbox
/// (the Console email sender's store — the same seam the host's /dev endpoints
/// expose), plus tenant A's Active main branch: branch creation is
/// entitlement-gated (store.max_branches) and this harness seeds no plan, so
/// the HTTP create would fail closed at limit 0; the branch row is seeded
/// directly, like PlatformSupportHttpTests seeds stuck outbox rows. Two
/// tenants are seeded: A owns a public Active store with an Active main
/// branch (code "main"), B owns a store that is never activated (Draft =
/// hidden on the public surface).
/// </summary>
public sealed class WebHttpFixture : IAsyncLifetime
{
    public WebHttpHost Host { get; private set; } = null!;

    public HttpClient Client => Host.Client;

    /// <summary>Tenant A's access token from its second login — the first token
    /// that carries the tenant_id claim (issued after onboarding created the
    /// membership, via the real TenantClaimsContributor).</summary>
    public string TenantAToken { get; private set; } = string.Empty;

    public Guid PublicStoreId { get; private set; }

    public Guid PublicTenantId { get; private set; }

    public async Task InitializeAsync()
    {
        Host = await WebHttpHost.StartAsync();
        await SeedTenantAAsync();
        await SeedTenantBAsync();
    }

    public async Task DisposeAsync() => await Host.DisposeAsync();

    /// <summary>Seeds any missing registry feature rows directly (the
    /// branch-row seam): J-07 publish completeness requires a plan to
    /// state every registry key, whose entitlements must reference
    /// active features, and creating thirteen features over HTTP would
    /// burn the platform write rate limit. Features a test already
    /// created over HTTP keep their stated name/visibility.</summary>
    public async Task SeedRegistryFeaturesAsync()
    {
        using var scope = Host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>();
        var existing = await db.Features.Select(x => x.Key).ToListAsync();
        foreach (var key in KnownEntitlementKeys.All.Where(k => !existing.Contains(k.Key)))
            db.Features.Add(new SubscriptionFeature
            {
                Key = key.Key, Name = key.Name, Type = key.Type, Unit = key.Unit,
                PubliclyDisplayed = true, UnlimitedAllowed = key.UnlimitedAllowed,
                Active = true, CreatedAtUtc = DateTime.UtcNow,
            });
        await db.SaveChangesAsync();
    }

    private async Task SeedTenantAAsync()
    {
        var tenantToken = await RegisterVerifyOnboardAsync(
            WebHttpSeed.TenantAEmail, WebHttpSeed.TenantAPassword,
            WebHttpSeed.TenantAMobile, WebHttpSeed.TenantABusinessName);
        TenantAToken = tenantToken;

        var (status, body) = await SendAsync(HttpMethod.Post, "/store/", tenantToken,
            new { name = WebHttpSeed.TenantABusinessName, slug = WebHttpSeed.PublicSlug });
        Require(status == HttpStatusCode.OK, $"POST /store/ (tenant A) returned {(int)status}: {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            PublicStoreId = doc.RootElement.GetProperty("id").GetGuid();
            PublicTenantId = doc.RootElement.GetProperty("tenantId").GetGuid();
        }

        // Activation is gated on completeness (business type STR-FR-001/028 +
        // a public contact, owner directive 2026-12-10), so set the profile
        // first (businessType 0 = Restaurant; the host carries no string-enum
        // converter, so enums travel as numbers), keeping the store public,
        // then activate.
        (status, body) = await SendAsync(HttpMethod.Put, "/store/profile", tenantToken, new
        {
            name = WebHttpSeed.TenantABusinessName,
            descriptionShort = (string?)null,
            descriptionFull = (string?)null,
            phone = "+92 300 1234567",
            whatsAppNumber = (string?)null,
            email = (string?)null,
            websiteUrl = (string?)null,
            defaultCurrency = "PKR",
            defaultLocale = "en-PK",
            isPublic = true,
            businessType = 0,
        });
        Require(status == HttpStatusCode.OK, $"PUT /store/profile (tenant A) returned {(int)status}: {body}");

        (status, body) = await SendAsync(HttpMethod.Post, "/store/activate", tenantToken);
        Require(status == HttpStatusCode.OK, $"POST /store/activate (tenant A) returned {(int)status}: {body}");

        // Active main branch (code "main") for the public branch surface
        // (/s/{slug}/branches/main) — seeded directly, see class remarks.
        using var scope = Host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
        store.Branches.Add(new StoreBranch
        {
            Id = Guid.NewGuid(),
            TenantId = PublicTenantId,
            StoreId = PublicStoreId,
            Name = "Main Branch",
            Code = "main",
            IsMain = true,
            Status = StoreBranchStatus.Active,
            CreatedAtUtc = DateTime.UtcNow,
        });
        await store.SaveChangesAsync();
    }

    private async Task SeedTenantBAsync()
    {
        var tenantToken = await RegisterVerifyOnboardAsync(
            WebHttpSeed.TenantBEmail, WebHttpSeed.TenantBPassword,
            WebHttpSeed.TenantBMobile, WebHttpSeed.TenantBBusinessName);

        // Tenant B's store is created and left in Draft — never profiled, never
        // activated — so the public surface must treat it as non-existent.
        var (status, body) = await SendAsync(HttpMethod.Post, "/store/", tenantToken,
            new { name = WebHttpSeed.TenantBBusinessName, slug = WebHttpSeed.DraftSlug });
        Require(status == HttpStatusCode.OK, $"POST /store/ (tenant B) returned {(int)status}: {body}");
    }

    /// <summary>
    /// register → verify-email → login → POST /onboarding/business → login.
    /// Returns the SECOND login's token: the first predates the membership and
    /// carries no tenant claim; the second is the first token that does.
    /// </summary>
    private async Task<string> RegisterVerifyOnboardAsync(
        string email, string password, string mobile, string businessName)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "WebHttp Owner", mobile });
        Require(status == HttpStatusCode.Accepted, $"POST /identity/auth/register ({email}) returned {(int)status}: {body}");

        // Registration queues the verification email on Identity's background
        // work queue; the Console sender stores the token in the host's
        // Development inbox. Poll briefly for the queue to drain.
        var inbox = Host.Services.GetRequiredService<DevEmailInbox>();
        string? verificationToken = null;
        for (var attempt = 0; attempt < 300 && verificationToken is null; attempt++)
        {
            verificationToken = inbox.Get(email);
            if (verificationToken is null)
                await Task.Delay(100);
        }
        Require(verificationToken is not null, $"No verification token reached the DevEmailInbox for {email}.");

        (status, body) = await SendAsync(HttpMethod.Post, "/identity/auth/verify-email", null,
            new { token = verificationToken });
        Require(status == HttpStatusCode.NoContent, $"POST /identity/auth/verify-email ({email}) returned {(int)status}: {body}");

        var preTenantToken = await LoginAsync(email, password);

        (status, body) = await SendAsync(HttpMethod.Post, "/onboarding/business", preTenantToken,
            new { name = businessName });
        Require(status == HttpStatusCode.Created, $"POST /onboarding/business ({email}) returned {(int)status}: {body}");

        return await LoginAsync(email, password);
    }

    public async Task<string> LoginAsync(string email, string password)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/identity/auth/login", null,
            new { email, password });
        Require(status == HttpStatusCode.OK, $"POST /identity/auth/login ({email}) returned {(int)status}: {body}");
        using var doc = JsonDocument.Parse(body);
        var token = doc.RootElement.GetProperty("accessToken").GetString();
        Require(!string.IsNullOrWhiteSpace(token), $"Login for {email} returned no access token: {body}");
        return token!;
    }

    public async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpMethod method, string url, string? bearerToken, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (bearerToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("WebHttp seed failed: " + message);
    }
}

[CollectionDefinition(Name)]
public sealed class WebHttpCollection : ICollectionFixture<WebHttpFixture>
{
    public const string Name = "WebHttp";
}
