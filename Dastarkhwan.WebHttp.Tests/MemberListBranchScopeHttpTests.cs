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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// FA-BE-01: a branch-only Branch Manager (tenants.members.read held in
/// branch scope only, X-Branch-Id selected) must not read the whole-tenant
/// member list with email/mobile, nor the tenant-scope Access role /
/// assignment reads. The owner keeps the full list. Branch surfaces
/// (staff list, assignable-members) stay contact-free for the manager.
/// </summary>
public sealed class MemberListBranchScopeHttpTests
{
    [Fact]
    public async Task Branch_only_manager_cannot_read_tenant_member_list_or_tenant_access_reads()
    {
        await using var host = await WebHttpHost.StartAsync();
        var ownerToken = await RegisterOwnerAsync(host);
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken);
        var branchId = await SeedBranchAsync(host, tenantId, storeId);
        await SeedEntitlementAsync(host, tenantId, limit: 5);

        var roles = await GetJsonAsync(host, $"/access/branches/{branchId}/roles", ownerToken);
        var branchManagerRole = roles.RootElement.EnumerateArray()
            .Single(r => r.GetProperty("name").GetString() == "Branch Manager")
            .GetProperty("id").GetGuid();

        var (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", ownerToken, new
            {
                displayName = "Branch Manager", email = "fa-be01-bm@example.com",
                mobile = "03001112222", branchId, roleId = branchManagerRole
            });
        Assert.Equal(HttpStatusCode.Created, status);
        using var created = JsonDocument.Parse(body);
        var bmUserId = created.RootElement.GetProperty("employee")
            .GetProperty("userId").GetGuid();
        var activationToken = created.RootElement.GetProperty("activationToken").GetString();
        await ActivateAsync(host, activationToken!, "BmPass12345!");
        var bmToken = await LoginAsync(host, "fa-be01-bm@example.com", "BmPass12345!");

        // The leak shape: branch grant + selected branch header.
        (status, body) = await SendAsync(host, HttpMethod.Get,
            $"/tenants/{tenantId}/members", bmToken, branchId: branchId);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.DoesNotContain("fa-be01-owner@example.com", body, StringComparison.Ordinal);

        // Same family: tenant-scope Access reads deny the branch-only holder.
        (status, _) = await SendAsync(host, HttpMethod.Get, "/access/roles", bmToken,
            branchId: branchId);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Get,
            $"/access/users/{bmUserId}/roles", bmToken, branchId: branchId);
        Assert.Equal(HttpStatusCode.Forbidden, status);

        // Branch surfaces still work and stay contact-free.
        var staff = await GetJsonAsync(host, $"/access/branches/{branchId}/staff", bmToken);
        Assert.All(staff.RootElement.EnumerateArray(), e =>
            Assert.Equal(JsonValueKind.Null, e.GetProperty("email").ValueKind));

        // Owner unchanged: full member list with contacts.
        var members = await GetJsonAsync(host, $"/tenants/{tenantId}/members", ownerToken);
        Assert.Contains(members.RootElement.EnumerateArray(), e =>
            e.GetProperty("email").GetString() == "fa-be01-bm@example.com");
    }

    private static async Task<string> RegisterOwnerAsync(WebHttpHost host)
    {
        const string email = "fa-be01-owner@example.com";
        const string password = "OwnerPass123!";
        var (status, _) = await SendAsync(host, HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "FA BE01 Owner", mobile = "03009990002" });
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
            new { name = "FA BE01 Foods" });
        Assert.Equal(HttpStatusCode.Created, status);
        return await LoginAsync(host, email, password);
    }

    private static async Task<(Guid TenantId, Guid StoreId)> CreateStoreAsync(
        WebHttpHost host, string token)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/store/", token,
            new { name = "FA BE01 Foods", slug = "fa-be01-foods" });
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

    private static async Task SeedEntitlementAsync(WebHttpHost host, Guid tenantId, int limit)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>();
        var now = DateTime.UtcNow;
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "FABE01", Name = "FA BE01",
            Visibility = PlanVisibility.Private,
            Status = PlanStatus.Published, CreatedAtUtc = now
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1,
            Name = "FA BE01 v1", MonthlyPrice = 0, AnnualPrice = 0,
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
            NumericValue = limit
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

    private static async Task ActivateAsync(WebHttpHost host, string token, string password)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/activate-employee", null, new { token, newPassword = password });
        Assert.True(status == HttpStatusCode.NoContent,
            $"activate-employee returned {(int)status}: {body}");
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
        WebHttpHost host, HttpMethod method, string url, string? bearer,
        object? body = null, Guid? branchId = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (branchId is { } id)
            request.Headers.Add("X-Branch-Id", id.ToString());
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await host.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
