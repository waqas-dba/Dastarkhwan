using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// The HttpOnly refresh-cookie session (frontend planning package §17.1
/// Option A, completion-program decision D-1xx) over real HTTP. Audit
/// A-01: the refresh token travels ONLY in the HttpOnly cookie — never in
/// a JSON body any script can read; the body-token refresh/logout legs
/// remain as endpoint back-compat for a token presented in the body.
///
/// This suite gets its OWN host, like the rate-limit suites: it needs full
/// control of Cookie headers, so every request goes through a raw
/// HttpClient with UseCookies = false — the shared fixture's client would
/// otherwise merge its own cookie container into the requests and the
/// presented cookie would no longer be the one under test. The harness
/// pins Identity:CookieSession CrossSite/RequireSecure OFF (WebHttpHost
/// TestConfiguration): a local Development file may enable CrossSite
/// (SameSite=None + Secure) for opt-in split-origin dev, and inheriting
/// it made these production-contract (SameSite=Lax) assertions
/// fail in CI #521/#527. CrossSite mode is pinned separately by
/// CrossSiteCookieSessionHttpTests below; the production default
/// (RequireSecure = true, Lax) is the options class default and the
/// value in appsettings.json.
///
/// Seeding registers + verifies one tenant user through the real HTTP
/// surface, reading the verification token from the host's Development
/// inbox — the same seam WebHttpFixture uses.
/// </summary>
public sealed class CookieSessionHttpTests : IAsyncLifetime
{
    private const string Email = "webhttp.cookie@example.com";
    private const string Password = "WebHttp!Cookie-2026";
    private const string Mobile = "03002220001";
    private const string CsrfHeader = "X-Requested-With";
    private const string CsrfValue = "XMLHttpRequest";

    private WebHttpHost _host = null!;
    private HttpClient _raw = null!;

    public async Task InitializeAsync()
    {
        _host = await WebHttpHost.StartAsync();
        _raw = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = _host.Client.BaseAddress,
        };
        await RegisterAndVerifyAsync();
    }

    public async Task DisposeAsync()
    {
        _raw.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Login_sets_the_cookie_with_the_contract_attributes_and_keeps_it_out_of_the_body()
    {
        using var response = await PostJsonAsync("/identity/auth/login",
            new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        // A-01: no refresh token in the body — the cookie is its only carrier.
        Assert.False(doc.RootElement.TryGetProperty("refreshToken", out _),
            $"Login body leaked the refresh token: {body}");
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("accessToken").GetString()));

        var setCookie = SingleSetCookie(response);
        // The cookie carries the session's refresh token, with the contract
        // flags: HttpOnly, SameSite=Lax, Path=/identity/auth, positive Max-Age.
        Assert.False(string.IsNullOrWhiteSpace(CookieValue(setCookie)));
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/identity/auth", setCookie, StringComparison.OrdinalIgnoreCase);
        var maxAge = Regex.Match(setCookie, @"max-age=(\d+)", RegexOptions.IgnoreCase);
        Assert.True(maxAge.Success && long.Parse(maxAge.Groups[1].Value) > 0,
            $"Set-Cookie carried no positive max-age: {setCookie}");
        // The harness pins RequireSecure off for plain-http loopback;
        // production keeps it on (appsettings.json).
        Assert.DoesNotContain("secure", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Refresh_via_cookie_rotates_and_the_old_cookie_token_is_rejected()
    {
        var first = await LoginForCookieAsync();

        using var refreshed = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: first, csrf: true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var second = CookieValue(SingleSetCookie(refreshed));
        Assert.NotEqual(first, second);
        var refreshedBody = await refreshed.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(refreshedBody))
            Assert.False(doc.RootElement.TryGetProperty("refreshToken", out _),
                $"Refresh body leaked the refresh token: {refreshedBody}");

        // Replaying the rotated-out token inside the reuse-grace window is
        // refused as 409 auth.refresh_concurrent (AUTH-BE-01: concurrent
        // rotation, retry with the rotated cookie — not a definitive 401),
        // and the family stays alive — proven by the current cookie still
        // refreshing afterwards.
        using var replay = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: first, csrf: true);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);

        using var stillAlive = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: second, csrf: true);
        Assert.Equal(HttpStatusCode.OK, stillAlive.StatusCode);
    }

    [Fact]
    public async Task Refresh_via_cookie_with_no_body_at_all_works()
    {
        var cookie = await LoginForCookieAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/identity/auth/refresh");
        request.Headers.Add("Cookie", $"dk_refresh={cookie}");
        request.Headers.Add(CsrfHeader, CsrfValue);
        using var response = await _raw.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Refresh_via_body_still_works_with_no_cookie_and_no_csrf_header()
    {
        // A-01: issuance is cookie-only; the body leg is endpoint back-compat
        // for a token presented in the body (here the cookie's own value,
        // sent without the Cookie header).
        var bodyToken = await LoginForCookieAsync();

        using var refreshed = await PostJsonAsync("/identity/auth/refresh",
            new { refreshToken = bodyToken });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.NotEqual(bodyToken, CookieValue(SingleSetCookie(refreshed)));
    }

    [Fact]
    public async Task Cookie_refresh_without_the_csrf_header_is_rejected_and_does_not_rotate()
    {
        var cookie = await LoginForCookieAsync();

        using var rejected = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: cookie, csrf: false);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        var problem = await rejected.Content.ReadAsStringAsync();
        Assert.Contains("auth.csrf_check_failed", problem);

        // The rejection happened before the service ran: the same cookie
        // still refreshes once the header is presented.
        using var accepted = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: cookie, csrf: true);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task Logout_via_cookie_clears_the_cookie_and_revokes_the_session()
    {
        var cookie = await LoginForCookieAsync();

        using var logout = await PostJsonAsync("/identity/auth/logout", new { },
            cookie: cookie, csrf: true);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        var clearing = SingleSetCookie(logout);
        Assert.Equal(string.Empty, CookieValue(clearing));
        Assert.True(
            clearing.Contains("max-age=0", StringComparison.OrdinalIgnoreCase)
            || clearing.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase),
            $"Logout Set-Cookie did not expire the cookie: {clearing}");
        Assert.Contains("httponly", clearing, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/identity/auth", clearing, StringComparison.OrdinalIgnoreCase);

        // The revoked family refuses the logged-out token afterwards.
        using var after = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: cookie, csrf: true);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Logout_via_body_still_works_and_clears_the_cookie()
    {
        var bodyToken = await LoginForCookieAsync();

        using var logout = await PostJsonAsync("/identity/auth/logout",
            new { refreshToken = bodyToken });
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(string.Empty, CookieValue(SingleSetCookie(logout)));

        using var after = await PostJsonAsync("/identity/auth/refresh",
            new { refreshToken = bodyToken });
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Platform_login_sets_no_refresh_cookie()
    {
        // The platform scheme (PlatformBearer + TOTP) is a separate flow and
        // must NOT gain the tenant cookie. Full enrolment mirrors
        // WebHttpSurfaceTests: login (D-145 optional MFA in Development) →
        // setup with that session (audit A-04) → confirm → login.
        var (status, body) = await SendFormAsync("/platform/auth/login", PlatformCredentials());
        Assert.Equal(HttpStatusCode.OK, status);
        string sessionToken;
        using (var doc = JsonDocument.Parse(body))
            sessionToken = doc.RootElement.GetProperty("accessToken").GetString()!;

        (status, body) = await SendFormAsync("/platform/auth/mfa/setup", PlatformCredentials(), sessionToken);
        Assert.Equal(HttpStatusCode.OK, status);
        string secret;
        using (var doc = JsonDocument.Parse(body))
        {
            var enrollmentUri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
            secret = Regex.Match(enrollmentUri, "[?&]secret=([^&]+)").Groups[1].Value;
        }
        Assert.False(string.IsNullOrWhiteSpace(secret));

        (status, _) = await SendFormAsync("/platform/auth/mfa/confirm",
            PlatformCredentials(Totp.ComputeCode(secret, stepOffset: 0)));
        Assert.Equal(HttpStatusCode.OK, status);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/platform/auth/login")
        {
            Content = JsonContent.Create(PlatformCredentials(Totp.ComputeCode(secret, stepOffset: 1))),
        };
        using var login = await _raw.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var setCookies = login.Headers.TryGetValues("Set-Cookie", out var values)
            ? string.Join("\n", values)
            : string.Empty;
        Assert.DoesNotContain("dk_refresh", setCookies);
        // T5: absent rememberMe keeps platform login cookie-free entirely.
        Assert.DoesNotContain("dk_platform_refresh", setCookies);
    }

    // ---- T5 remember-me (2026-12-13) ----

    [Fact]
    public async Task Tenant_login_remember_me_false_sets_a_session_cookie_and_rotation_preserves_it()
    {
        using var login = await PostJsonAsync("/identity/auth/login",
            new { email = Email, password = Password, rememberMe = false });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var setCookie = SingleSetCookie(login);
        AssertSessionCookie(setCookie, "/identity/auth");
        var cookie = CookieValue(setCookie);

        // Session-mode refresh works within the session and the rotated
        // cookie stays session-only.
        using var refreshed = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: cookie, csrf: true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = SingleSetCookie(refreshed);
        AssertSessionCookie(rotated, "/identity/auth");
        var rotatedValue = CookieValue(rotated);
        Assert.NotEqual(cookie, rotatedValue);

        // Logout revokes + clears in session mode too.
        using var logout = await PostJsonAsync("/identity/auth/logout", new { },
            cookie: rotatedValue, csrf: true);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(string.Empty, CookieValue(SingleSetCookie(logout)));
        using var after = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: rotatedValue, csrf: true);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Tenant_login_remember_me_true_sets_a_persistent_cookie_and_rotation_preserves_it()
    {
        using var login = await PostJsonAsync("/identity/auth/login",
            new { email = Email, password = Password, rememberMe = true });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var setCookie = SingleSetCookie(login);
        AssertPersistentCookie(setCookie, "/identity/auth");

        using var refreshed = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: CookieValue(setCookie), csrf: true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        AssertPersistentCookie(SingleSetCookie(refreshed), "/identity/auth");
    }

    [Fact]
    public async Task Platform_login_remember_me_true_sets_persistent_platform_cookie_refresh_rotates_logout_revokes()
    {
        // MFA is optional in Development (D-145) and this host is fresh,
        // so password-only platform login succeeds unenrolled.
        using var login = await PostJsonAsync("/platform/auth/login",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, rememberMe = true });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = await login.Content.ReadAsStringAsync();
        string accessToken;
        using (var doc = JsonDocument.Parse(body))
        {
            // A-01: the platform refresh token is cookie-only, never in the body.
            Assert.False(doc.RootElement.TryGetProperty("refreshToken", out _),
                $"Platform login body leaked the refresh token: {body}");
            accessToken = doc.RootElement.GetProperty("accessToken").GetString()!;
        }
        var setCookie = SingleSetCookie(login, "dk_platform_refresh");
        AssertPersistentCookie(setCookie, "/platform/auth");
        var cookie = CookieValue(setCookie, "dk_platform_refresh");
        Assert.False(string.IsNullOrWhiteSpace(cookie));
        // The tenant cookie is not set by platform login.
        Assert.DoesNotContain("dk_refresh=",
            string.Join("\n", login.Headers.GetValues("Set-Cookie")));

        // Cookie refresh without the CSRF header is refused and does not rotate.
        using var noCsrf = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: cookie, cookieName: "dk_platform_refresh", csrf: false);
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);

        // A body token alone never refreshes the platform surface.
        using var bodyOnly = await PostJsonAsync("/platform/auth/refresh",
            new { refreshToken = cookie }, csrf: true);
        Assert.Equal(HttpStatusCode.Unauthorized, bodyOnly.StatusCode);

        using var refreshed = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: cookie, cookieName: "dk_platform_refresh", csrf: true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = SingleSetCookie(refreshed, "dk_platform_refresh");
        AssertPersistentCookie(rotated, "/platform/auth");
        var rotatedValue = CookieValue(rotated, "dk_platform_refresh");
        Assert.NotEqual(cookie, rotatedValue);
        using (var doc = JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.TryGetProperty("refreshToken", out _));
            accessToken = doc.RootElement.GetProperty("accessToken").GetString()!;
        }

        // Logout (bearer + cookie + CSRF) revokes the family and clears the cookie.
        using var logout = await PostJsonAsync("/platform/auth/logout", new { },
            cookie: rotatedValue, cookieName: "dk_platform_refresh", csrf: true, bearer: accessToken);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        var clearing = SingleSetCookie(logout, "dk_platform_refresh");
        Assert.Equal(string.Empty, CookieValue(clearing, "dk_platform_refresh"));
        Assert.Contains("path=/platform/auth", clearing, StringComparison.OrdinalIgnoreCase);

        using var after = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: rotatedValue, cookieName: "dk_platform_refresh", csrf: true);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Platform_login_remember_me_false_sets_a_session_cookie_and_refresh_preserves_it()
    {
        using var login = await PostJsonAsync("/platform/auth/login",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, rememberMe = false });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var setCookie = SingleSetCookie(login, "dk_platform_refresh");
        AssertSessionCookie(setCookie, "/platform/auth");
        var cookie = CookieValue(setCookie, "dk_platform_refresh");

        using var refreshed = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: cookie, cookieName: "dk_platform_refresh", csrf: true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        AssertSessionCookie(SingleSetCookie(refreshed, "dk_platform_refresh"), "/platform/auth");
    }

    [Fact]
    public async Task Cross_purpose_cookies_are_refused_on_the_other_surface_and_families_stay_alive()
    {
        var tenantCookie = await LoginForCookieAsync();
        using var platformLogin = await PostJsonAsync("/platform/auth/login",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, rememberMe = true });
        Assert.Equal(HttpStatusCode.OK, platformLogin.StatusCode);
        var platformCookie = CookieValue(
            SingleSetCookie(platformLogin, "dk_platform_refresh"), "dk_platform_refresh");

        // Tenant token presented to platform refresh: refused.
        using var tenantAtPlatform = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: tenantCookie, cookieName: "dk_platform_refresh", csrf: true);
        Assert.Equal(HttpStatusCode.Unauthorized, tenantAtPlatform.StatusCode);

        // Platform token presented to tenant refresh: refused.
        using var platformAtTenant = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: platformCookie, csrf: true);
        Assert.Equal(HttpStatusCode.Unauthorized, platformAtTenant.StatusCode);

        // Neither refusal revoked the other surface's family.
        using var tenantAlive = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: tenantCookie, csrf: true);
        Assert.Equal(HttpStatusCode.OK, tenantAlive.StatusCode);
        using var platformAlive = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: platformCookie, cookieName: "dk_platform_refresh", csrf: true);
        Assert.Equal(HttpStatusCode.OK, platformAlive.StatusCode);
    }

    // -----------------------------------------------------------------------

    private async Task RegisterAndVerifyAsync()
    {
        using var register = await PostJsonAsync("/identity/auth/register",
            new { email = Email, password = Password, displayName = "Cookie Owner", mobile = Mobile });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        var inbox = _host.Services.GetRequiredService<DevEmailInbox>();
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
    }

    /// <summary>Logs in and returns the dk_refresh cookie value the login set.</summary>
    private async Task<string> LoginForCookieAsync()
    {
        using var login = await PostJsonAsync("/identity/auth/login",
            new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return CookieValue(SingleSetCookie(login));
    }

    private async Task<HttpResponseMessage> PostJsonAsync(
        string url, object body, string? cookie = null, bool csrf = false, string? bearer = null,
        string cookieName = "dk_refresh")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        if (cookie is not null)
            request.Headers.Add("Cookie", $"{cookieName}={cookie}");
        if (csrf)
            request.Headers.Add(CsrfHeader, CsrfValue);
        return await _raw.SendAsync(request);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendFormAsync(
        string url, object body, string? bearer = null)
    {
        using var response = await PostJsonAsync(url, body, bearer: bearer);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static object PlatformCredentials(string? code = null)
        => code is null
            ? new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword }
            : new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, code };

    private static string SingleSetCookie(HttpResponseMessage response, string name = "dk_refresh")
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var values),
            "Response carried no Set-Cookie header.");
        var cookie = values!.SingleOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal));
        Assert.False(cookie is null, $"No {name} Set-Cookie among: {string.Join(" | ", values!)}");
        return cookie!;
    }

    private static string CookieValue(string setCookie, string name = "dk_refresh")
    {
        var first = setCookie.Split(';')[0];
        Assert.StartsWith(name + "=", first);
        return first[(name.Length + 1)..];
    }

    /// <summary>T5 persistent mode: Expires + positive Max-Age, contract flags.</summary>
    private static void AssertPersistentCookie(string setCookie, string path)
    {
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"path={path}", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("expires=", setCookie, StringComparison.OrdinalIgnoreCase);
        var maxAge = Regex.Match(setCookie, @"max-age=(\d+)", RegexOptions.IgnoreCase);
        Assert.True(maxAge.Success && long.Parse(maxAge.Groups[1].Value) > 0,
            $"Persistent Set-Cookie carried no positive max-age: {setCookie}");
    }

    /// <summary>T5 session mode: NO Expires, NO Max-Age — the absence is
    /// what makes the browser discard the cookie on close.</summary>
    private static void AssertSessionCookie(string setCookie, string path)
    {
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"path={path}", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires=", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("max-age=", setCookie, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// CrossSite cookie mode (e2b65d8, owner live failure 2026-12-15):
/// split-origin development (SPA http://localhost:5173 calling the API
/// cross-site) needs SameSite=None + Secure or the browser withholds the
/// refresh cookie on the refresh POST and remember-me dies with 401.
/// It is opt-in via a local Development file (the shipped example now
/// defaults CrossSite false for the normal Vite-proxy setup); the harness
/// pins it OFF by default (see WebHttpHost.TestConfiguration), so this
/// suite sets the split-origin values on its OWN host and pins the
/// resulting cookie shape — the exact posture whose silent inheritance
/// broke the Lax contract tests in CI #521/#527.
/// </summary>
public sealed class CrossSiteCookieSessionHttpTests : IAsyncLifetime
{
    private const string Email = "webhttp.cookie.crosssite@example.com";
    private const string Password = "WebHttp!CookieCross-2026";
    private const string Mobile = "03002220002";

    private WebHttpHost _host = null!;
    private HttpClient _raw = null!;

    public async Task InitializeAsync()
    {
        _host = await WebHttpHost.StartAsync(new Dictionary<string, string?>
        {
            ["Identity:CookieSession:CrossSite"] = "true",
            ["Identity:CookieSession:RequireSecure"] = "true",
        });
        _raw = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = _host.Client.BaseAddress,
        };

        using var register = await PostJsonAsync("/identity/auth/register",
            new { email = Email, password = Password, displayName = "CrossSite Owner", mobile = Mobile });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        var inbox = _host.Services.GetRequiredService<DevEmailInbox>();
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
    }

    public async Task DisposeAsync()
    {
        _raw.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Login_cookie_is_samesite_none_and_secure_in_crosssite_mode()
    {
        using var login = await PostJsonAsync("/identity/auth/login",
            new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        Assert.True(login.Headers.TryGetValues("Set-Cookie", out var values),
            "Login carried no Set-Cookie header.");
        var setCookie = values!.SingleOrDefault(
            v => v.StartsWith("dk_refresh=", StringComparison.Ordinal));
        Assert.False(setCookie is null,
            $"No dk_refresh Set-Cookie among: {string.Join(" | ", values!)}");
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=none", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/identity/auth", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> PostJsonAsync(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        return await _raw.SendAsync(request);
    }
}
