using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Theme C (QA-1, D-061): the executed-HTTP facts. Every test in this class
/// talks to the real Web pipeline over a real socket (see WebHttpHost) — until
/// this suite existed, routing, middleware order, auth wiring, JSON
/// serialization, status codes and the anonymous /s + /qr surfaces had never
/// executed over HTTP in any of the seven suites (all 1,208 tests passed with
/// a mis-mapped route or a dead rate-limit policy).
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class WebHttpSurfaceTests
{
    private readonly WebHttpFixture _fx;

    public WebHttpSurfaceTests(WebHttpFixture fx) => _fx = fx;

    private HttpClient Client => _fx.Client;

    // Coverage item 1: an authenticated tenant route refuses anonymous calls.
    [Fact]
    public async Task Unauthenticated_request_to_a_tenant_route_is_401()
    {
        using var response = await Client.GetAsync("/store/");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // N-13: the fallback authorization policy requires an authenticated user
    // on every endpoint without its own metadata, while the audited anonymous
    // surface stays reachable. The health probe carries AllowAnonymous
    // explicitly, so it must still answer without credentials…
    [Fact]
    public async Task Health_live_stays_anonymous_under_the_fallback_policy()
    {
        using var response = await Client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // …and a route that previously relied solely on its permission filter
    // (tenant settings carry no RequireAuthorization of their own) is refused
    // at the authorization middleware under the fallback policy.
    [Fact]
    public async Task Tenant_settings_route_without_a_token_is_401()
    {
        using var response = await Client.GetAsync($"/tenants/{Guid.NewGuid()}/settings/");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // A-08 (D-132): the bulk availability route exists and refuses
    // anonymous callers at the authorization middleware (a missing route
    // would answer 404 instead).
    [Fact]
    public async Task Catalog_bulk_availability_route_rejects_anonymous_with_401()
    {
        using var content = new StringContent(
            "{\"menuId\":\"00000000-0000-0000-0000-000000000001\",\"menuItemIds\":[],\"target\":0,\"isAvailable\":false}",
            Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync("/catalog/bulk/availability", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // A-08 (D-132): the bulk prices route, same discipline.
    [Fact]
    public async Task Catalog_bulk_prices_route_rejects_anonymous_with_401()
    {
        using var content = new StringContent(
            "{\"menuId\":\"00000000-0000-0000-0000-000000000001\",\"menuItemIds\":[],\"target\":0,\"mode\":2,\"value\":100}",
            Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync("/catalog/bulk/prices", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // P4/QA-04: the atomic reorder route exists and refuses anonymous
    // callers (a missing route would answer 404 instead of 401).
    [Fact]
    public async Task Catalog_menu_reorder_route_rejects_anonymous_with_401()
    {
        using var content = new StringContent(
            "{\"sectionIds\":[],\"itemsBySection\":[]}",
            Encoding.UTF8, "application/json");
        using var response = await Client.PutAsync(
            $"/catalog/menus/{Guid.NewGuid()}/reorder", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Coverage item 2: the public profile of an Active, public store answers
    // 200 with the sanitized §D.10 projection — and nothing internal leaks:
    // neither the store's nor the tenant's Guid appears anywhere in the body,
    // and no id-shaped property exists at any depth.
    [Fact]
    public async Task Public_profile_is_200_and_carries_no_internal_ids()
    {
        using var response = await Client.GetAsync($"/s/{WebHttpSeed.PublicSlug}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(WebHttpSeed.PublicSlug, doc.RootElement.GetProperty("slug").GetString());
        Assert.Equal(WebHttpSeed.TenantABusinessName, doc.RootElement.GetProperty("name").GetString());

        Assert.DoesNotContain(_fx.PublicStoreId.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_fx.PublicTenantId.ToString(), body, StringComparison.OrdinalIgnoreCase);
        AssertNoIdProperties(doc.RootElement);
    }

    // Coverage item 3: a hidden store (tenant B's, still in Draft) and a slug
    // that was never registered are indistinguishable on the public surface
    // (STR-FR-027: no existence oracle). The bodies are byte-identical in
    // every field except the canonical envelope's traceId (D-059), which is
    // the ambient per-request Activity id BY DESIGN — two requests for the
    // SAME unknown slug also differ there, so it cannot leak existence. The
    // assertion therefore normalizes exactly that one value and compares the
    // remaining bytes strictly; the finding is recorded in D-061.
    [Fact]
    public async Task Hidden_store_and_unknown_slug_return_byte_identical_404()
    {
        using var hidden = await Client.GetAsync($"/s/{WebHttpSeed.DraftSlug}");
        using var unknown = await Client.GetAsync($"/s/{WebHttpSeed.UnknownSlug}");

        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var hiddenBody = await hidden.Content.ReadAsStringAsync();
        var unknownBody = await unknown.Content.ReadAsStringAsync();
        Assert.Equal(NormalizeTraceId(hiddenBody), NormalizeTraceId(unknownBody));
    }

    private static string NormalizeTraceId(string problemJson)
        => Regex.Replace(problemJson, "\"traceId\":\"[^\"]*\"", "\"traceId\":\"<per-request>\"");

    // Coverage item 4: QR validation with an unknown token returns the route's
    // ONE generic failure — a 404 canonical problem carrying store.qr_invalid —
    // never a framework 400/500 shape (ST-08, OD-10 ruling (a)).
    [Fact]
    public async Task Qr_validate_with_an_unknown_token_is_the_generic_404()
    {
        using var response = await PostQrValidate("{\"token\":\"webhttp-unknown-token-0123456789abcdef\"}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("store.qr_invalid", doc.RootElement.GetProperty("errorCode").GetString());
    }

    // Coverage item 4 (second case): a malformed body reaches the SAME generic
    // failure, field for field — the handler parses the body by hand precisely
    // so model binding cannot split the failure shape with a framework 400
    // (ST-08 P2-1).
    [Fact]
    public async Task Qr_validate_with_a_malformed_body_is_the_same_generic_404()
    {
        using var unknownToken = await PostQrValidate("{\"token\":\"webhttp-unknown-token-0123456789abcdef\"}");
        using var malformed = await PostQrValidate("{ this is not json");

        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        var unknownProblem = await ReadProblemAsync(unknownToken);
        var malformedProblem = await ReadProblemAsync(malformed);
        Assert.Equal(unknownProblem, malformedProblem);
    }

    // Table/QR terms consent: POST /qr/table/policy is anonymous on the
    // real pipeline and every failure — bad token, bad kind, malformed
    // body — is validate's ONE identical store.qr_invalid, no-store.
    // (The published happy path executes in Integration.Tests'
    // TableQrPolicyEndpointTests; this harness cannot seed a table QR.)
    [Fact]
    public async Task Qr_policy_failures_are_the_same_generic_404_as_validate()
    {
        using var validate = await PostQrValidate(
            "{\"token\":\"webhttp-unknown-token-0123456789abcdef\"}");
        var expected = NormalizeTraceId(await validate.Content.ReadAsStringAsync());

        foreach (var json in new[]
                 {
                     "{\"token\":\"webhttp-unknown-token-0123456789abcdef\",\"kind\":\"terms\"}",
                     "{\"token\":\"webhttp-unknown-token-0123456789abcdef\",\"kind\":\"refund\"}",
                     "{ this is not json",
                 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/qr/table/policy");
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal(expected, NormalizeTraceId(await response.Content.ReadAsStringAsync()));
        }
    }

    // Coverage item 5: the tenant-plane happy path — a real JWT from the real
    // login endpoint reads the tenant's own store back over HTTP.
    [Fact]
    public async Task Tenant_login_token_reads_the_tenant_store()
    {
        var token = await _fx.LoginAsync(WebHttpSeed.TenantAEmail, WebHttpSeed.TenantAPassword);

        var (status, body) = await _fx.SendAsync(HttpMethod.Get, "/store/", token);

        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(WebHttpSeed.PublicSlug, doc.RootElement.GetProperty("slug").GetString());
        Assert.Equal(_fx.PublicStoreId, doc.RootElement.GetProperty("id").GetGuid());
    }

    // Coverage item 6: the platform-plane happy path, in full — the seeded
    // platform admin enrolls TOTP through the real endpoint (the secret comes
    // out of the returned otpauth URI), confirms with the current step's code,
    // logs in with the NEXT step's code (the consumed step is replay-proof),
    // and the issued platform token answers on a platform route. The platform
    // routes answer only on the Development default host "localhost", which is
    // the host this suite's client addresses.
    [Fact]
    public async Task Platform_admin_enrolls_totp_logs_in_and_reaches_a_platform_route()
    {
        // Audit A-04: enrollment setup requires an authenticated platform
        // session for the same admin (password alone is refused); MFA is
        // optional in Development (D-145), so login first, then setup.
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            PlatformCredentials());
        Assert.Equal(HttpStatusCode.OK, status);
        string sessionToken;
        using (var doc = JsonDocument.Parse(body))
            sessionToken = doc.RootElement.GetProperty("accessToken").GetString()!;

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/setup", sessionToken,
            PlatformCredentials());
        Assert.Equal(HttpStatusCode.OK, status);
        string enrollmentUri;
        using (var doc = JsonDocument.Parse(body))
            enrollmentUri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
        var secret = Regex.Match(enrollmentUri, "[?&]secret=([^&]+)").Groups[1].Value;
        Assert.False(string.IsNullOrWhiteSpace(secret), $"Enrollment URI carried no secret: {enrollmentUri}");

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/confirm", null,
            PlatformCredentials(Totp.ComputeCode(secret, stepOffset: 0)));
        Assert.Equal(HttpStatusCode.OK, status);

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            PlatformCredentials(Totp.ComputeCode(secret, stepOffset: 1)));
        Assert.Equal(HttpStatusCode.OK, status);
        string platformToken;
        using (var doc = JsonDocument.Parse(body))
            platformToken = doc.RootElement.GetProperty("accessToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(platformToken), $"Platform login returned no token: {body}");

        // The platform token answers on a real platform route: the tenant
        // list, which additionally demands the tenants.platform permission —
        // held by the seeded initial platform administrator.
        (status, body) = await _fx.SendAsync(HttpMethod.Get, "/platform/tenants/", platformToken);
        Assert.Equal(HttpStatusCode.OK, status);
    }

    // SEC-04 (D-102): the enrollment-token routes answer on the platform
    // surface. setup-with-token reaches the service and fails with the ONE
    // generic credential error — an unknown account with a bogus token
    // reveals nothing about either — and the admin issuance route exists
    // behind authorization (anonymous is refused, not 404).
    [Fact]
    public async Task Enrollment_token_routes_answer_on_the_platform_surface()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/setup-with-token", null,
            new { auth = new { email = "nobody@example.com", password = "Whatever123!" }, enrollmentToken = "bogus-token" });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal("auth.invalid_credentials", doc.RootElement.GetProperty("errorCode").GetString());

        using var response = await Client.PostAsync($"/platform/users/{Guid.NewGuid()}/mfa/enrollment-token", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Coverage item 6 (guard case): the platform plane refuses anonymous calls
    // on the platform host — host gating passes (localhost), authorization does not.
    [Fact]
    public async Task Platform_route_without_a_token_is_401()
    {
        using var response = await Client.GetAsync("/platform/tenants/");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>The platform-auth request body: email + password, plus the
    /// TOTP code once enrollment has issued a secret.</summary>
    private static object PlatformCredentials(string? code = null)
    {
        var credential = WebHttpSeed.PlatformAdminPassword;
        return code is null
            ? new { email = WebHttpSeed.PlatformAdminEmail, password = credential }
            : new { email = WebHttpSeed.PlatformAdminEmail, password = credential, code };
    }

    private async Task<HttpResponseMessage> PostQrValidate(string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/qr/table/validate");
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await Client.SendAsync(request);
    }

    private static async Task<(string? Type, string? Title, string? Detail, string? ErrorCode, int Status)> ReadProblemAsync(
        HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        return (
            root.GetProperty("type").GetString(),
            root.GetProperty("title").GetString(),
            root.GetProperty("detail").GetString(),
            root.GetProperty("errorCode").GetString(),
            root.GetProperty("status").GetInt32());
    }

    private static void AssertNoIdProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Assert.False(
                        property.Name.Equals("id", StringComparison.OrdinalIgnoreCase) ||
                        property.Name.Equals("tenantId", StringComparison.OrdinalIgnoreCase) ||
                        property.Name.Equals("storeId", StringComparison.OrdinalIgnoreCase) ||
                        property.Name.Equals("branchId", StringComparison.OrdinalIgnoreCase),
                        $"The public profile leaked an internal-id property: {property.Name}");
                    AssertNoIdProperties(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    AssertNoIdProperties(item);
                break;
        }
    }
}
