using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// BILL-03 commission rate endpoints (#1–#9) over real HTTP: platform
/// default / tenant / branch rate set-read-clear with dedupe and
/// idempotent delete, unknown tenant/branch 404s with canonical
/// errorCodes, tenant-token and anonymous refusal, and the plan-rate
/// public projection (D8). Own host/fixture instance, like
/// PlanLifecycleHttpTests, so rate state is this class's own. The
/// platform administrator holds platform.commission.manage through
/// the administrator grant (BILL-02 §10.1); SoD legs between the two
/// keys are proven at service level in CommissionRateTests.
/// </summary>
public sealed class CommissionRateHttpTests : IAsyncLifetime
{
    private readonly WebHttpFixture _fx = new();
    private string _platformToken = string.Empty;

    public async Task InitializeAsync()
    {
        await _fx.InitializeAsync();
        _platformToken = await LoginPlatformAdminAsync();
    }

    public async Task DisposeAsync() => await _fx.DisposeAsync();

    [Fact]
    public async Task DefaultRate_SetDedupeHistoryClear_IdempotentDelete()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/subscriptions/commission/default-rate", _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"get empty: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("Platform", doc.RootElement.GetProperty("scope").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("current").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("scheduled").ValueKind);
        }

        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            "/platform/subscriptions/commission/default-rate", _platformToken,
            new { ratePercent = 3m, reason = "standard rate" });
        Assert.True(status == HttpStatusCode.OK, $"put: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.True(doc.RootElement.GetProperty("changed").GetBoolean());
            Assert.Equal(3m, doc.RootElement.GetProperty("current").GetProperty("ratePercent").GetDecimal());
            Assert.Equal("Current", doc.RootElement.GetProperty("current").GetProperty("state").GetString());
        }

        // Natural dedupe replay: same rate, changed=false.
        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            "/platform/subscriptions/commission/default-rate", _platformToken,
            new { ratePercent = 3m, reason = "replay" });
        Assert.True(status == HttpStatusCode.OK, $"dedupe: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.False(doc.RootElement.GetProperty("changed").GetBoolean());

        // Backdated and invalid writes refuse with canonical codes.
        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            "/platform/subscriptions/commission/default-rate", _platformToken,
            new { ratePercent = 2m, effectiveFromUtc = DateTime.UtcNow.AddDays(-1).ToString("o"), reason = "backdate" });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("subscription.commission_rate_backdated", body);

        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            "/platform/subscriptions/commission/default-rate", _platformToken,
            new { ratePercent = 1.12345m, reason = "too precise" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("subscription.validation", body);

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/subscriptions/commission/default-rate?history=true", _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"history: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(1, doc.RootElement.GetProperty("totalCount").GetInt32());

        (status, body) = await _fx.SendAsync(HttpMethod.Delete,
            "/platform/subscriptions/commission/default-rate", _platformToken,
            new { reason = "stop for now" });
        Assert.True(status == HttpStatusCode.OK, $"delete: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.True(doc.RootElement.GetProperty("changed").GetBoolean());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("current").ValueKind);
        }

        // Repeat delete: idempotent 200 no-op.
        (status, body) = await _fx.SendAsync(HttpMethod.Delete,
            "/platform/subscriptions/commission/default-rate", _platformToken,
            new { reason = "again" });
        Assert.True(status == HttpStatusCode.OK, $"delete again: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.False(doc.RootElement.GetProperty("changed").GetBoolean());
    }

    [Fact]
    public async Task TenantAndBranchRates_UnknownScope404()
    {
        var tenantId = _fx.PublicTenantId;
        Guid branchId;
        using (var scope = _fx.Host.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
            branchId = await store.Branches.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId).Select(x => x.Id).FirstAsync();
        }

        var (status, body) = await _fx.SendAsync(HttpMethod.Put,
            $"/platform/subscriptions/{tenantId}/commission-rate", _platformToken,
            new { ratePercent = 2m, reason = "tenant deal" });
        Assert.True(status == HttpStatusCode.OK, $"tenant put: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("Tenant", doc.RootElement.GetProperty("scope").GetString());
            Assert.Equal(2m, doc.RootElement.GetProperty("current").GetProperty("ratePercent").GetDecimal());
        }

        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            $"/platform/subscriptions/{tenantId}/branches/{branchId}/commission-rate", _platformToken,
            new { ratePercent = 0m, reason = "free branch" });
        Assert.True(status == HttpStatusCode.OK, $"branch put: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("Branch", doc.RootElement.GetProperty("scope").GetString());
            Assert.Equal(0m, doc.RootElement.GetProperty("current").GetProperty("ratePercent").GetDecimal());
        }

        // Unknown tenant: 404 tenant_not_found on read and write alike.
        var unknownTenant = Guid.NewGuid();
        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{unknownTenant}/commission-rate", _platformToken);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.tenant_not_found", body);
        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            $"/platform/subscriptions/{unknownTenant}/commission-rate", _platformToken,
            new { ratePercent = 2m, reason = "orphan" });
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.tenant_not_found", body);

        // Known tenant, unknown branch: 404 branch_not_found.
        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            $"/platform/subscriptions/{tenantId}/branches/{Guid.NewGuid()}/commission-rate", _platformToken,
            new { ratePercent = 2m, reason = "no such branch" });
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.branch_not_found", body);
    }

    [Fact]
    public async Task RateEndpoints_RefuseAnonymousAndTenantTokens()
    {
        var (status, _) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/subscriptions/commission/default-rate", null);
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"anonymous read: {(int)status}");

        (status, _) = await _fx.SendAsync(HttpMethod.Put,
            "/platform/subscriptions/commission/default-rate", _fx.TenantAToken,
            new { ratePercent = 1m, reason = "tenant trying" });
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"tenant write: {(int)status}");
    }

    [Fact]
    public async Task PlanRate_PublishedEffectiveRateOnPublicPricing()
    {
        await _fx.SeedRegistryFeaturesAsync();
        var (status, body) = await _fx.SendAsync(HttpMethod.Post,
            "/platform/subscriptions/plans", _platformToken,
            new
            {
                name = "Commissioned",
                description = (string?)null,
                visibility = 0,
                displayOrder = 1,
                recommended = false,
                monthlyPrice = 1999m,
                annualPrice = 19990m,
                currency = "PKR",
                trialDays = 0,
                gracePeriodDays = 7,
                entitlements = PlanFixtureHttp.Complete(),
                commissionRatePercent = 3m,
            });
        Assert.True(status == HttpStatusCode.OK, $"create plan: {(int)status} {body}");
        string planId;
        using (var doc = JsonDocument.Parse(body))
        {
            planId = doc.RootElement.GetProperty("id").GetString()!;
            Assert.Equal(3m, doc.RootElement.GetProperty("draftVersion")
                .GetProperty("commissionRatePercent").GetDecimal());
            // Draft rate does not project as the plan rate.
            Assert.Equal(JsonValueKind.Null,
                doc.RootElement.GetProperty("commissionRatePercent").ValueKind);
        }

        // Anonymous pricing does not show the draft plan at all.
        (status, body) = await _fx.SendAsync(HttpMethod.Get, "/subscription/plans", null);
        Assert.True(status == HttpStatusCode.OK, $"public before publish: {(int)status} {body}");
        Assert.DoesNotContain("Commissioned", body);

        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/plans/{planId}/publish", _platformToken,
            new { effectiveAtUtc = DateTime.UtcNow.ToString("o") });
        Assert.True(status == HttpStatusCode.OK, $"publish: {(int)status} {body}");

        (status, body) = await _fx.SendAsync(HttpMethod.Get, "/subscription/plans", null);
        Assert.True(status == HttpStatusCode.OK, $"public after publish: {(int)status} {body}");
        using var publicDoc = JsonDocument.Parse(body);
        var plan = publicDoc.RootElement.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("name").GetString() == "Commissioned");
        Assert.Equal(3m, plan.GetProperty("commissionRatePercent").GetDecimal());
        Assert.Equal(JsonValueKind.Null, plan.GetProperty("draftVersion").ValueKind);
    }

    private async Task<string> LoginPlatformAdminAsync()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            Credentials());
        if (status != HttpStatusCode.OK)
        {
            (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/setup", null,
                Credentials());
            Assert.True(status == HttpStatusCode.OK, $"mfa setup: {(int)status} {body}");
            string enrollmentUri;
            using (var doc = JsonDocument.Parse(body))
                enrollmentUri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
            var secret = Regex.Match(enrollmentUri, "[?&]secret=([^&]+)").Groups[1].Value;
            (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/confirm", null,
                Credentials(Totp.ComputeCode(secret, stepOffset: 0)));
            Assert.True(status == HttpStatusCode.OK, $"mfa confirm: {(int)status} {body}");
            (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
                Credentials(Totp.ComputeCode(secret, stepOffset: 1)));
        }
        Assert.True(status == HttpStatusCode.OK, $"platform login: {(int)status} {body}");
        using var login = JsonDocument.Parse(body);
        return login.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static object Credentials(string? code = null) => code is null
        ? new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword }
        : new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, code };
}
