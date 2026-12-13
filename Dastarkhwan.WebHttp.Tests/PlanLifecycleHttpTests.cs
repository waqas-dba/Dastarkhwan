using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Plan creation contract over real HTTP, using the EXACT payloads the
/// platform UI sends (frontend planContract.ts): feature create wraps
/// { feature: {...} } with numeric enum types; plan create carries every
/// required field (code, visibility, both prices, currency,
/// trial/grace, entitlements); publish carries effectiveAtUtc; feature
/// activation binds `active` from the query string. Pins the lifecycle:
/// create draft → publish → public pricing reflects it → next draft →
/// edit draft → publish v2 → pause. Own host/fixture instance, like
/// PlatformSupportHttpTests, so MFA enrollment is this class's own.
/// </summary>
public sealed class PlanLifecycleHttpTests : IAsyncLifetime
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
    public async Task PlanLifecycle_CreatePublishEditPublishPause()
    {
        // Features first — a plan's entitlements must reference active features.
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/subscriptions/features", _platformToken,
            new
            {
                feature = new
                {
                    key = "ordering.delivery",
                    name = "Delivery ordering",
                    description = (string?)null,
                    type = 0, // Boolean
                    unit = (string?)null,
                    publiclyDisplayed = true,
                    unlimitedAllowed = false,
                },
            });
        Assert.True(status == HttpStatusCode.OK, $"create boolean feature: {(int)status} {body}");

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/subscriptions/features", _platformToken,
            new
            {
                feature = new
                {
                    key = "store.max_branches",
                    name = "Branches",
                    description = (string?)null,
                    type = 1, // Numeric
                    unit = "branches",
                    publiclyDisplayed = true,
                    unlimitedAllowed = true,
                },
            });
        Assert.True(status == HttpStatusCode.OK, $"create numeric feature: {(int)status} {body}");

        // Create plan — the exact UI payload; lands as draft version 1.
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/subscriptions/plans", _platformToken,
            PlanBody(monthlyPrice: 2999m));
        Assert.True(status == HttpStatusCode.OK, $"create plan: {(int)status} {body}");
        string planId;
        using (var doc = JsonDocument.Parse(body))
        {
            planId = doc.RootElement.GetProperty("id").GetString()!;
            Assert.Equal(0, doc.RootElement.GetProperty("status").GetInt32()); // Draft
            Assert.Equal(1, doc.RootElement.GetProperty("draftVersion").GetProperty("versionNumber").GetInt32());
        }

        // T7 (owner 2026-12-13): the plan code is system-generated from the
        // name and the client-sent code is ignored, so repeating the same
        // create is NOT a duplicate-code conflict — it creates a second
        // draft whose generated code takes the next suffix (GROWTH-2),
        // with a distinct id. (This assertion previously expected Conflict
        // from the retired operator-typed-code contract.)
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/subscriptions/plans", _platformToken,
            PlanBody(monthlyPrice: 2999m));
        Assert.True(status == HttpStatusCode.OK, $"same-name plan create: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("GROWTH-2", doc.RootElement.GetProperty("code").GetString());
            Assert.NotEqual(planId, doc.RootElement.GetProperty("id").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("status").GetInt32()); // still a draft
        }

        // Publish with an effective date (an empty body can never publish).
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/plans/{planId}/publish", _platformToken,
            new { effectiveAtUtc = DateTime.UtcNow.ToString("o") });
        Assert.True(status == HttpStatusCode.OK, $"publish: {(int)status} {body}");

        // Tenant-facing public pricing reflects the published plan + limits.
        (status, body) = await _fx.SendAsync(HttpMethod.Get, "/subscription/plans", null);
        Assert.True(status == HttpStatusCode.OK, $"public plans: {(int)status} {body}");
        Assert.Contains("GROWTH", body);
        Assert.Contains("store.max_branches", body);

        // Editing a published plan goes through a new draft version.
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/plans/{planId}/draft", _platformToken, new { });
        Assert.True(status == HttpStatusCode.OK, $"next draft: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(2, doc.RootElement.GetProperty("draftVersion").GetProperty("versionNumber").GetInt32());

        // Update draft wholesale (no code field), then publish v2.
        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            $"/platform/subscriptions/plans/{planId}/draft", _platformToken,
            new
            {
                name = "Growth",
                description = "For growing restaurants",
                category = "Restaurant",
                visibility = 0,
                displayOrder = 1,
                recommended = true,
                monthlyPrice = 3499m,
                annualPrice = 34990m,
                currency = "PKR",
                trialDays = 14,
                gracePeriodDays = 7,
                entitlements = new object[]
                {
                    new { featureKey = "ordering.delivery", booleanValue = true, unlimited = false },
                    new { featureKey = "store.max_branches", numericValue = 5m, unlimited = false },
                },
            });
        Assert.True(status == HttpStatusCode.OK, $"update draft: {(int)status} {body}");

        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/plans/{planId}/publish", _platformToken,
            new { effectiveAtUtc = DateTime.UtcNow.ToString("o") });
        Assert.True(status == HttpStatusCode.OK, $"publish v2: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("publishedVersionNumber").GetInt32());
            Assert.Equal(3499m, doc.RootElement.GetProperty("monthlyPrice").GetDecimal());
        }

        // Versions list carries both, newest first.
        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/plans/{planId}/versions", _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"versions: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(2, doc.RootElement.GetArrayLength());

        // Status route accepts Inactive; Draft/Published are refused by design.
        (status, _) = await _fx.SendAsync(HttpMethod.Put,
            $"/platform/subscriptions/plans/{planId}/status/Draft", _platformToken, new { });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            $"/platform/subscriptions/plans/{planId}/status/Inactive", _platformToken, new { });
        Assert.True(status == HttpStatusCode.OK, $"pause plan: {(int)status} {body}");

        // Feature activation binds from the query string.
        (status, body) = await _fx.SendAsync(HttpMethod.Put,
            "/platform/subscriptions/features/ordering.delivery/active?active=false", _platformToken, new { });
        Assert.True(status == HttpStatusCode.Conflict, $"deactivate in-use feature refused: {(int)status} {body}");
    }

    [Fact]
    public async Task PlanCreate_InvalidPayloadsAreRefused()
    {
        // Missing required fields (visibility/prices/currency/entitlements) → validation refusal. Plan category was removed 2026-12-13 (T8); a stray category member is ignored.
        var (status, _) = await _fx.SendAsync(HttpMethod.Post, "/platform/subscriptions/plans", _platformToken,
            new { name = "Broken", code = "BROKEN", description = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, status);

        // Unknown entitlement feature → refused.
        (status, _) = await _fx.SendAsync(HttpMethod.Post, "/platform/subscriptions/plans", _platformToken,
            new
            {
                code = "BROKEN2",
                name = "Broken",
                description = (string?)null,
                category = "Restaurant",
                visibility = 0,
                displayOrder = 0,
                recommended = false,
                monthlyPrice = 100m,
                annualPrice = 1000m,
                currency = "PKR",
                trialDays = 0,
                gracePeriodDays = 0,
                entitlements = new object[]
                {
                    new { featureKey = "no.such.feature", booleanValue = true, unlimited = false },
                },
            });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    private static object PlanBody(decimal monthlyPrice) => new
    {
        code = "GROWTH",
        name = "Growth",
        description = "For growing restaurants",
        category = "Restaurant",
        visibility = 0, // Public
        displayOrder = 1,
        recommended = true,
        monthlyPrice,
        annualPrice = 29990m,
        currency = "PKR",
        trialDays = 14,
        gracePeriodDays = 7,
        entitlements = new object[]
        {
            new { featureKey = "ordering.delivery", booleanValue = true, unlimited = false },
            new { featureKey = "store.max_branches", numericValue = 3m, unlimited = false },
        },
    };

    private async Task<string> LoginPlatformAdminAsync()
    {
        // MFA is optional in Development posture (D-145): email + password
        // alone signs in. If the host requires enrollment, enroll first.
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
            var secret = Regex.Match(enrollmentUri, "[?&]secret=<redacted>").Groups[1].Value;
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
