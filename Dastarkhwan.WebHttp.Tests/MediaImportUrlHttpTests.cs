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
using Dastarkhwan.Web.Email;
using Dastarkhwan.Web.Media;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Food-editor Concept A endpoint proof for POST /media/import-url over
/// the real HTTP pipeline (own host, tiny media quota): a payment proof
/// can never be a fetched link, a cashier without catalog.manage is
/// refused before any fetch, and a full photo space is refused by the
/// quota precheck BEFORE the outbound fetch (the URL used is private —
/// a fetch-first order would answer media.link_private instead).
/// </summary>
public sealed class MediaImportUrlHttpTests
{
    [Fact]
    public async Task Import_url_proof_permission_and_quota_precheck()
    {
        await using var host = await WebHttpHost.StartAsync(new Dictionary<string, string?>
        {
            ["Media:MaxBytes"] = "1024",
            ["Media:TenantQuotaBytes"] = "1024",
        });
        var ownerToken = await RegisterOwnerAsync(host);
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken);
        var branchId = await SeedBranchAsync(host, tenantId, storeId);
        await SeedEntitlementAsync(host, tenantId);

        // Payment proof: never a fetched link, even for the owner.
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/media/import-url", ownerToken,
            new { url = "https://cdn.example.com/receipt.png", purpose = "payment-proof" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("media.invalid_purpose", body, StringComparison.Ordinal);

        // Anonymous: no fetch, no store.
        (status, _) = await SendAsync(host, HttpMethod.Post, "/media/import-url", null,
            new { url = "https://cdn.example.com/biryani.png", purpose = "menu-item" });
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        // Cashier (no catalog.manage): refused before any fetch.
        var roles = await GetJsonAsync(host, $"/access/branches/{branchId}/roles", ownerToken);
        var cashierRole = roles.RootElement.EnumerateArray()
            .Single(r => r.GetProperty("name").GetString() == "Cashier")
            .GetProperty("id").GetGuid();
        (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", ownerToken, new
            {
                displayName = "Media Cashier", email = "media-cashier@example.com",
                mobile = "03003330001", branchId, roleId = cashierRole
            });
        Assert.Equal(HttpStatusCode.Created, status);
        string activationToken;
        using (var created = JsonDocument.Parse(body))
            activationToken = created.RootElement.GetProperty("activationToken").GetString()!;
        (status, body) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/activate-employee", null,
            new { token = activationToken, newPassword = "CashierPass123!" });
        Assert.True(status == HttpStatusCode.NoContent, $"activate returned {(int)status}: {body}");
        var cashierToken = await LoginAsync(host, "media-cashier@example.com", "CashierPass123!");
        (status, body) = await SendAsync(host, HttpMethod.Post, "/media/import-url", cashierToken,
            new { url = "https://cdn.example.com/biryani.png", purpose = "menu-item" });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("media.forbidden", body, StringComparison.Ordinal);

        // Quota precheck: fill the tenant's photo space to the quota,
        // then a private URL must still answer quota — proof the fetch
        // never ran (fetch-first would answer media.link_private).
        var storage = host.Services.GetRequiredService<IFileStorage>();
        await storage.SaveAsync(
            $"{tenantId:N}/{Guid.NewGuid():N}.png", new byte[1024], "menu-item");
        (status, body) = await SendAsync(host, HttpMethod.Post, "/media/import-url", ownerToken,
            new { url = "https://169.254.169.254/latest/meta-data/", purpose = "menu-item" });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
        Assert.Contains("media.quota_exceeded", body, StringComparison.Ordinal);
    }

    private static async Task<string> RegisterOwnerAsync(WebHttpHost host)
    {
        const string email = "media-owner@example.com";
        const string password = "OwnerPass123!";
        var (status, _) = await SendAsync(host, HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "Media Owner", mobile = "03009990002" });
        Assert.Equal(HttpStatusCode.Accepted, status);
        var inbox = host.Services.GetRequiredService<DevEmailInbox>();
        string? token = null;
        for (var i = 0; i < 300 && token is null; i++)
        {
            token = inbox.Get(email);
            if (token is null) await Task.Delay(100);
        }
        Assert.NotNull(token);
        (status, _) = await SendAsync(host, HttpMethod.Post, "/identity/auth/verify-email", null,
            new { token });
        Assert.Equal(HttpStatusCode.NoContent, status);
        var preTenant = await LoginAsync(host, email, password);
        (status, _) = await SendAsync(host, HttpMethod.Post, "/onboarding/business", preTenant,
            new { name = "Media Test Foods" });
        Assert.Equal(HttpStatusCode.Created, status);
        return await LoginAsync(host, email, password);
    }

    private static async Task<(Guid TenantId, Guid StoreId)> CreateStoreAsync(
        WebHttpHost host, string token)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/store/", token,
            new { name = "Media Test Foods", slug = "media-test-foods" });
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.GetProperty("tenantId").GetGuid(),
            doc.RootElement.GetProperty("id").GetGuid());
    }

    private static async Task<Guid> SeedBranchAsync(
        WebHttpHost host, Guid tenantId, Guid storeId)
    {
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
        var branch = new StoreBranch
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeId,
            Name = "Main", Code = "main", IsMain = true,
            Status = StoreBranchStatus.Active, CreatedAtUtc = DateTime.UtcNow
        };
        store.Branches.Add(branch);
        await store.SaveChangesAsync();
        return branch.Id;
    }

    private static async Task SeedEntitlementAsync(WebHttpHost host, Guid tenantId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>();
        var now = DateTime.UtcNow;
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "MEDTEST", Name = "Media Test",
            Visibility = PlanVisibility.Private,
            Status = PlanStatus.Published, CreatedAtUtc = now
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1,
            Name = "Media Test v1", MonthlyPrice = 0, AnnualPrice = 0,
            Currency = "PKR", Status = PlanStatus.Draft, CreatedAtUtc = now,
            EffectiveAtUtc = now, PublishedAtUtc = now
        };
        db.Features.Add(new SubscriptionFeature
        {
            Key = "store.max_employees_per_branch", Name = "Employees per branch",
            Type = EntitlementType.Numeric, Unit = "employees",
            UnlimitedAllowed = true, Active = true, CreatedAtUtc = now
        });
        db.Plans.Add(plan);
        db.PlanVersions.Add(version);
        db.PlanEntitlements.Add(new PlanEntitlement
        {
            PlanVersionId = version.Id, FeatureKey = "store.max_employees_per_branch",
            NumericValue = 5
        });
        await db.SaveChangesAsync();
        version.Status = PlanStatus.Published;
        db.Subscriptions.Add(new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly, Currency = "PKR",
            PlanNameSnapshot = plan.Name, PlanVersionNumber = 1,
            StartsAtUtc = now.AddDays(-1), CurrentPeriodStartsAtUtc = now.AddDays(-1),
            CurrentPeriodEndsAtUtc = now.AddDays(30)
        });
        await db.SaveChangesAsync();
    }

    private static async Task<string> LoginAsync(WebHttpHost host, string email, string password)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/identity/auth/login", null,
            new { email, password });
        Assert.True(status == HttpStatusCode.OK, $"login {email} returned {(int)status}: {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static async Task<JsonDocument> GetJsonAsync(WebHttpHost host, string url, string token)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Get, url, token);
        Assert.True(status == HttpStatusCode.OK, $"GET {url} returned {(int)status}: {body}");
        return JsonDocument.Parse(body);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        WebHttpHost host, HttpMethod method, string url, string? bearer, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await host.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
