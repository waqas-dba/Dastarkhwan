using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Security;
using Dastarkhwan.Web.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Auth mission 2026-12-13 over real HTTP, each class on its OWN host
/// (enrollment/password state must not leak between facts):
/// AUTH-PL-01 tenant-audience token cannot begin platform MFA enrollment,
/// AUTH-BE-02 confirm honours rememberMe, AUTH-PL-10 pre-enrollment
/// platform cookie dies at confirm, AUTH-BE-05 definitive refresh refusal /
/// change-password / reset-password / logout clear the refresh cookie.
/// </summary>
public sealed class AuthMissionPlatformHttpTests : IAsyncLifetime
{
    private WebHttpHost _host = null!;
    private HttpClient _raw = null!;

    public async Task InitializeAsync()
    {
        _host = await WebHttpHost.StartAsync();
        _raw = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = _host.Client.BaseAddress,
        };
    }

    public async Task DisposeAsync()
    {
        _raw.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Tenant_token_cannot_begin_mfa_setup_platform_token_can_and_confirm_revokes_old_cookie()
    {
        // Remembered platform family under password-only trust (pre-enrollment).
        using var platformLogin = await PostJsonAsync("/platform/auth/login",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, rememberMe = true });
        Assert.Equal(HttpStatusCode.OK, platformLogin.StatusCode);
        var platformToken = await AccessTokenAsync(platformLogin);
        var preEnrollmentCookie = CookieValue(SingleSetCookie(platformLogin, "dk_platform_refresh"), "dk_platform_refresh");

        // AUTH-PL-01: a TENANT-audience token for the same platform admin,
        // presented with the correct platform credentials, is refused.
        using var tenantLogin = await PostJsonAsync("/identity/auth/login",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword });
        Assert.Equal(HttpStatusCode.OK, tenantLogin.StatusCode);
        var tenantToken = await AccessTokenAsync(tenantLogin);

        using var refused = await PostJsonAsync("/platform/auth/mfa/setup",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword },
            bearer: tenantToken);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        // The legitimate platform-audience session begins enrollment.
        using var setup = await PostJsonAsync("/platform/auth/mfa/setup",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword },
            bearer: platformToken);
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        string secret;
        using (var doc = JsonDocument.Parse(await setup.Content.ReadAsStringAsync()))
        {
            var uri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
            secret = Regex.Match(uri, "[?&]secret=([^&]+)").Groups[1].Value;
        }
        Assert.False(string.IsNullOrWhiteSpace(secret));

        // AUTH-BE-02: confirm with rememberMe=false issues a session cookie.
        using var confirm = await PostJsonAsync("/platform/auth/mfa/confirm",
            new
            {
                email = WebHttpSeed.PlatformAdminEmail,
                password = WebHttpSeed.PlatformAdminPassword,
                code = Totp.ComputeCode(secret, stepOffset: 0),
                rememberMe = false,
            });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var confirmCookie = SingleSetCookie(confirm, "dk_platform_refresh");
        Assert.DoesNotContain("max-age=", confirmCookie, StringComparison.OrdinalIgnoreCase);
        var newCookie = CookieValue(confirmCookie, "dk_platform_refresh");

        // AUTH-PL-10 + AUTH-BE-05: the pre-enrollment cookie is refused AND cleared.
        using var oldRefresh = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: preEnrollmentCookie, csrf: true, cookieName: "dk_platform_refresh");
        Assert.Equal(HttpStatusCode.Unauthorized, oldRefresh.StatusCode);
        AssertClearing(SingleSetCookie(oldRefresh, "dk_platform_refresh"), "dk_platform_refresh");

        // The post-enrollment family refreshes.
        using var newRefresh = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: newCookie, csrf: true, cookieName: "dk_platform_refresh");
        Assert.Equal(HttpStatusCode.OK, newRefresh.StatusCode);

        // REV-C-02: confirm bumped SecurityVersion — the pre-enrollment
        // platform access token no longer validates, the confirmed one does.
        var confirmedToken = await AccessTokenAsync(confirm);
        using var oldTokenRequest = new HttpRequestMessage(HttpMethod.Get, "/platform/users/");
        oldTokenRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", platformToken);
        using var oldTokenResponse = await _raw.SendAsync(oldTokenRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, oldTokenResponse.StatusCode);

        using var newTokenRequest = new HttpRequestMessage(HttpMethod.Get, "/platform/users/");
        newTokenRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", confirmedToken);
        using var newTokenResponse = await _raw.SendAsync(newTokenRequest);
        Assert.NotEqual(HttpStatusCode.Unauthorized, newTokenResponse.StatusCode);
    }

    [Fact]
    public async Task Platform_login_on_127_0_0_1_host_routes_in_development()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/platform/auth/login")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    email = WebHttpSeed.PlatformAdminEmail,
                    password = WebHttpSeed.PlatformAdminPassword,
                    rememberMe = false,
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Host = "127.0.0.1";

        using var response = await _raw.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<HttpResponseMessage> PostJsonAsync(
        string url, object body, string? cookie = null, bool csrf = false,
        string? bearer = null, string cookieName = "dk_refresh")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        if (cookie is not null)
            request.Headers.Add("Cookie", $"{cookieName}={cookie}");
        if (csrf)
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        return await _raw.SendAsync(request);
    }

    private static async Task<string> AccessTokenAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static string SingleSetCookie(HttpResponseMessage response, string name)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var values),
            "Response carried no Set-Cookie header.");
        var cookie = values!.SingleOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal));
        Assert.False(cookie is null, $"No {name} Set-Cookie among: {string.Join(" | ", values!)}");
        return cookie!;
    }

    private static string CookieValue(string setCookie, string name)
    {
        var first = setCookie.Split(';')[0];
        Assert.StartsWith(name + "=", first);
        return first[(name.Length + 1)..];
    }

    private static void AssertClearing(string setCookie, string name)
    {
        Assert.Equal(string.Empty, CookieValue(setCookie, name));
        Assert.True(
            setCookie.Contains("max-age=0", StringComparison.OrdinalIgnoreCase)
            || setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase),
            $"Set-Cookie did not expire the cookie: {setCookie}");
    }
}

/// <summary>AUTH-BE-05 tenant cookie clearing, own host.</summary>
public sealed class AuthMissionTenantCookieHttpTests : IAsyncLifetime
{
    private const string Password = "AuthMission!2026";
    private WebHttpHost _host = null!;
    private HttpClient _raw = null!;
    private int _userSeq;

    public async Task InitializeAsync()
    {
        _host = await WebHttpHost.StartAsync();
        _raw = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = _host.Client.BaseAddress,
        };
    }

    public async Task DisposeAsync()
    {
        _raw.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Definitive_refresh_refusal_clears_the_cookie()
    {
        using var refused = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: "not-a-real-refresh-token", csrf: true);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        AssertClearing(SingleSetCookie(refused));
    }

    [Fact]
    public async Task Logout_without_csrf_neither_clears_cookie_nor_revokes_family()
    {
        // REV-D-01: clearing on CSRF failure was a cross-site
        // forced-logout vector — no Set-Cookie clearing may be emitted.
        var (email, _) = await RegisterAndVerifyAsync();
        var cookie = await LoginForCookieAsync(email);

        using var logout = await PostJsonAsync("/identity/auth/logout", new { }, cookie: cookie);
        Assert.Equal(HttpStatusCode.Forbidden, logout.StatusCode);
        AssertNoClearing(logout, "dk_refresh");

        // The revocation leg stayed CSRF-guarded: the family still refreshes.
        using var refreshed = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: cookie, csrf: true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
    }

    [Fact]
    public async Task Logout_with_garbage_body_token_and_cookie_without_csrf_neither_clears_nor_revokes()
    {
        // REV-D-01 residual: a garbage body token previously skipped
        // the CSRF check (only the cookie-sourced leg required the
        // header) while the endpoint still cleared the cookie
        // unconditionally — a same-site forced logout of the
        // remembered session. Cookie present = header required,
        // whatever the body carries.
        var (email, _) = await RegisterAndVerifyAsync();
        var cookie = await LoginForCookieAsync(email);

        using var logout = await PostJsonAsync("/identity/auth/logout",
            new { refreshToken = "not-a-real-refresh-token" }, cookie: cookie);
        Assert.Equal(HttpStatusCode.Forbidden, logout.StatusCode);
        AssertNoClearing(logout, "dk_refresh");

        // The cookie's family is untouched: it still refreshes.
        using var refreshed = await PostJsonAsync("/identity/auth/refresh", new { },
            cookie: cookie, csrf: true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = CookieValue(SingleSetCookie(refreshed));

        // The legitimate body-token leg still works: the current
        // token presented in the body, with no cookie and no CSRF
        // header (possession authorizes revoking its own family),
        // logs out, clears, and the family is dead afterwards.
        using var bodyLogout = await PostJsonAsync("/identity/auth/logout",
            new { refreshToken = rotated });
        Assert.Equal(HttpStatusCode.NoContent, bodyLogout.StatusCode);
        AssertClearing(SingleSetCookie(bodyLogout));

        using var after = await PostJsonAsync("/identity/auth/refresh",
            new { refreshToken = rotated });
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Change_password_success_clears_the_cookie()
    {
        var (email, _) = await RegisterAndVerifyAsync();
        using var login = await PostJsonAsync("/identity/auth/login",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string accessToken;
        using (var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync()))
            accessToken = doc.RootElement.GetProperty("accessToken").GetString()!;

        using var changed = await PostJsonAsync("/identity/auth/change-password",
            new { currentPassword = Password, newPassword = "AuthMission!2027" },
            bearer: accessToken);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        AssertClearing(SingleSetCookie(changed));
        AssertClearing(SingleSetCookieNamed(changed, "dk_platform_refresh"), "dk_platform_refresh");
    }

    [Fact]
    public async Task Reset_password_success_clears_the_cookie()
    {
        var (email, _) = await RegisterAndVerifyAsync();

        using var forgot = await PostJsonAsync("/identity/auth/forgot-password", new { email });
        Assert.Equal(HttpStatusCode.NoContent, forgot.StatusCode);

        var inbox = _host.Services.GetRequiredService<DevEmailInbox>();
        string? resetToken = null;
        for (var attempt = 0; attempt < 300 && resetToken is null; attempt++)
        {
            resetToken = inbox.GetReset(email);
            if (resetToken is null)
                await Task.Delay(100);
        }
        Assert.False(resetToken is null, "No reset token reached the DevEmailInbox.");

        using var reset = await PostJsonAsync("/identity/auth/reset-password",
            new { token = resetToken, newPassword = "AuthMission!2028" });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        AssertClearing(SingleSetCookie(reset));
        AssertClearing(SingleSetCookieNamed(reset, "dk_platform_refresh"), "dk_platform_refresh");
    }

    private async Task<(string Email, string Mobile)> RegisterAndVerifyAsync()
    {
        var seq = ++_userSeq;
        var email = $"authmission{seq}@example.com";
        var mobile = $"0300555{seq:D4}";
        using var register = await PostJsonAsync("/identity/auth/register",
            new { email, password = Password, displayName = "Auth Mission", mobile });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        var inbox = _host.Services.GetRequiredService<DevEmailInbox>();
        string? token = null;
        for (var attempt = 0; attempt < 300 && token is null; attempt++)
        {
            token = inbox.Get(email);
            if (token is null)
                await Task.Delay(100);
        }
        Assert.False(token is null, "No verification token reached the DevEmailInbox.");

        using var verify = await PostJsonAsync("/identity/auth/verify-email", new { token });
        Assert.Equal(HttpStatusCode.NoContent, verify.StatusCode);
        return (email, mobile);
    }

    private async Task<string> LoginForCookieAsync(string email)
    {
        using var login = await PostJsonAsync("/identity/auth/login",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return CookieValue(SingleSetCookie(login));
    }

    private async Task<HttpResponseMessage> PostJsonAsync(
        string url, object body, string? cookie = null, bool csrf = false, string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        if (cookie is not null)
            request.Headers.Add("Cookie", $"dk_refresh={cookie}");
        if (csrf)
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        return await _raw.SendAsync(request);
    }

    private static string SingleSetCookie(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var values),
            "Response carried no Set-Cookie header.");
        var cookie = values!.SingleOrDefault(v => v.StartsWith("dk_refresh=", StringComparison.Ordinal));
        Assert.False(cookie is null, $"No dk_refresh Set-Cookie among: {string.Join(" | ", values!)}");
        return cookie!;
    }

    private static string CookieValue(string setCookie)
    {
        var first = setCookie.Split(';')[0];
        Assert.StartsWith("dk_refresh=", first);
        return first["dk_refresh=".Length..];
    }

    private static void AssertClearing(string setCookie)
    {
        Assert.Equal(string.Empty, CookieValue(setCookie));
        Assert.True(
            setCookie.Contains("max-age=0", StringComparison.OrdinalIgnoreCase)
            || setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase),
            $"Set-Cookie did not expire the cookie: {setCookie}");
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/identity/auth", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    private static string SingleSetCookieNamed(HttpResponseMessage response, string name)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var values),
            "Response carried no Set-Cookie header.");
        var cookie = values!.SingleOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal));
        Assert.False(cookie is null, $"No {name} Set-Cookie among: {string.Join(" | ", values!)}");
        return cookie!;
    }

    private static void AssertClearing(string setCookie, string name)
    {
        var first = setCookie.Split(';')[0];
        Assert.Equal(name + "=", first);
        Assert.True(
            setCookie.Contains("max-age=0", StringComparison.OrdinalIgnoreCase)
            || setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase),
            $"Set-Cookie did not expire the cookie: {setCookie}");
    }

    private static void AssertNoClearing(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            return;
        Assert.DoesNotContain(values!,
            v => v.StartsWith(name + "=", StringComparison.Ordinal));
    }
}

/// <summary>
/// REV-D-01/D-04/A-05 over HTTP, own host: platform logout cookie
/// behaviour (CSRF failure neither clears nor revokes; processed logout
/// clears + revokes) and platform refresh rate limiting (the
/// identity-refresh 60/min governs, platform.write 20/min must not stack,
/// trailing slash included).
/// </summary>
public sealed class AuthMissionPlatformLogoutAndRateHttpTests : IAsyncLifetime
{
    private WebHttpHost _host = null!;
    private HttpClient _raw = null!;

    public async Task InitializeAsync()
    {
        _host = await WebHttpHost.StartAsync();
        _raw = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = _host.Client.BaseAddress,
        };
    }

    public async Task DisposeAsync()
    {
        _raw.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Platform_logout_without_csrf_neither_clears_nor_revokes_with_csrf_does_both()
    {
        var cookie = await PlatformLoginForCookieAsync();

        using var refused = await PostJsonAsync("/platform/auth/logout", new { }, cookie: cookie);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        AssertNoClearing(refused, "dk_platform_refresh");

        // Family still alive after the CSRF refusal.
        using var refreshed = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: cookie, csrf: true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = CookieValue(SingleSetCookie(refreshed, "dk_platform_refresh"), "dk_platform_refresh");

        using var logout = await PostJsonAsync("/platform/auth/logout", new { },
            cookie: rotated, csrf: true);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        AssertClearing(SingleSetCookie(logout, "dk_platform_refresh"), "dk_platform_refresh");

        using var afterLogout = await PostJsonAsync("/platform/auth/refresh", new { },
            cookie: rotated, csrf: true);
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }

    [Fact]
    public async Task Platform_refresh_trailing_slash_over_20_no_429_until_60()
    {
        // REV-A-05/D-04: >20 refreshes must not trip platform.write
        // (20/min); the identity-refresh ceiling (60/min) is the one
        // that answers 429 — on the trailing-slash form too.
        var cookie = await PlatformLoginForCookieAsync();
        for (var i = 1; i <= 60; i++)
        {
            using var response = await PostJsonAsync("/platform/auth/refresh/", new { },
                cookie: cookie, csrf: true);
            Assert.True(response.StatusCode == HttpStatusCode.OK,
                $"Refresh #{i} answered {(int)response.StatusCode}, expected 200.");
            cookie = CookieValue(SingleSetCookie(response, "dk_platform_refresh"), "dk_platform_refresh");
        }

        using var sixtyFirst = await PostJsonAsync("/platform/auth/refresh/", new { },
            cookie: cookie, csrf: true);
        Assert.Equal(HttpStatusCode.TooManyRequests, sixtyFirst.StatusCode);
    }

    private async Task<string> PlatformLoginForCookieAsync()
    {
        using var login = await PostJsonAsync("/platform/auth/login",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, rememberMe = true });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return CookieValue(SingleSetCookie(login, "dk_platform_refresh"), "dk_platform_refresh");
    }

    private async Task<HttpResponseMessage> PostJsonAsync(
        string url, object body, string? cookie = null, bool csrf = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (cookie is not null)
            request.Headers.Add("Cookie", $"dk_platform_refresh={cookie}");
        if (csrf)
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        return await _raw.SendAsync(request);
    }

    private static string SingleSetCookie(HttpResponseMessage response, string name)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var values),
            "Response carried no Set-Cookie header.");
        var cookie = values!.SingleOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal));
        Assert.False(cookie is null, $"No {name} Set-Cookie among: {string.Join(" | ", values!)}");
        return cookie!;
    }

    private static string CookieValue(string setCookie, string name)
    {
        var first = setCookie.Split(';')[0];
        Assert.StartsWith(name + "=", first);
        return first[(name.Length + 1)..];
    }

    private static void AssertClearing(string setCookie, string name)
    {
        Assert.Equal(name + "=", setCookie.Split(';')[0]);
        Assert.True(
            setCookie.Contains("max-age=0", StringComparison.OrdinalIgnoreCase)
            || setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase),
            $"Set-Cookie did not expire the cookie: {setCookie}");
        Assert.Contains("path=/platform/auth", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertNoClearing(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            return;
        Assert.DoesNotContain(values!,
            v => v.StartsWith(name + "=", StringComparison.Ordinal));
    }
}

/// <summary>
/// REV-C-01 bootstrap ceremony over HTTP, own host with production
/// posture overrides (RequireMfa on, seeded admin must change password):
/// platform login → auth.must_change_password (no cookie) → tenant login
/// rotates → platform login → auth.mfa_enrollment_required →
/// setup-with-token (the operator-generated bootstrap token supplied
/// via Identity:Seed:MfaEnrollmentToken, Phase 2 Lane C ceremony) →
/// confirm (no rememberMe:
/// stale platform cookie cleared) → platform login with TOTP.
/// </summary>
public sealed class AuthMissionBootstrapCeremonyHttpTests : IAsyncLifetime
{
    private const string NewPassword = "Bootstrap!Rotated-2026";
    // Operator-generated one-time token (openssl rand -base64 32 shape:
    // >= 32 chars), supplied only through seed configuration.
    private const string BootstrapToken = "operator-generated-bootstrap-token-2026";
    private WebHttpHost _host = null!;
    private HttpClient _raw = null!;

    public async Task InitializeAsync()
    {
        _host = await WebHttpHost.StartAsync(new Dictionary<string, string?>
        {
            ["Identity:Seed:MustChangePassword"] = "true",
            ["Identity:Seed:MfaEnrollmentToken"] = BootstrapToken,
            ["Identity:PlatformTotp:RequireMfa"] = "true",
        });
        _raw = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = _host.Client.BaseAddress,
        };
    }

    public async Task DisposeAsync()
    {
        _raw.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Sole_seeded_admin_completes_the_bootstrap_ceremony()
    {
        // 1. Platform login with the seed password: distinct refusal, no cookie.
        using var mustChange = await PostJsonAsync("/platform/auth/login",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, rememberMe = true });
        Assert.Equal(HttpStatusCode.Forbidden, mustChange.StatusCode);
        Assert.Equal("auth.must_change_password", await ErrorCodeAsync(mustChange));
        AssertNoClearing(mustChange, "dk_platform_refresh");

        // 2. Tenant login + rotate.
        using var tenantLogin = await PostJsonAsync("/identity/auth/login",
            new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword });
        Assert.Equal(HttpStatusCode.OK, tenantLogin.StatusCode);
        string tenantToken;
        using (var doc = JsonDocument.Parse(await tenantLogin.Content.ReadAsStringAsync()))
            tenantToken = doc.RootElement.GetProperty("accessToken").GetString()!;

        using var changed = await PostJsonAsync("/identity/auth/change-password",
            new { currentPassword = WebHttpSeed.PlatformAdminPassword, newPassword = NewPassword },
            bearer: tenantToken);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);

        // 3. Platform login with the new password: enrollment required.
        using var enrollmentRequired = await PostJsonAsync("/platform/auth/login",
            new { email = WebHttpSeed.PlatformAdminEmail, password = NewPassword, rememberMe = true });
        Assert.Equal(HttpStatusCode.Forbidden, enrollmentRequired.StatusCode);
        Assert.Equal("auth.mfa_enrollment_required", await ErrorCodeAsync(enrollmentRequired));

        // The seeder stored only the hash of the operator token.
        using (var scope = _host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var admin = await db.Users.SingleAsync(u => u.Email == WebHttpSeed.PlatformAdminEmail);
            Assert.False(admin.MustChangePassword);
            Assert.Equal(OpaqueToken.Hash(BootstrapToken), admin.EnrollmentToken);
            Assert.NotNull(admin.EnrollmentTokenExpiresAt);
        }

        // 4. Setup-with-token stages the secret.
        using var setup = await PostJsonAsync("/platform/auth/mfa/setup-with-token",
            new
            {
                auth = new { email = WebHttpSeed.PlatformAdminEmail, password = NewPassword },
                enrollmentToken = BootstrapToken,
            });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        string secret;
        using (var doc = JsonDocument.Parse(await setup.Content.ReadAsStringAsync()))
        {
            var uri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
            secret = Regex.Match(uri, "[?&]secret=([^&]+)").Groups[1].Value;
        }
        Assert.False(string.IsNullOrWhiteSpace(secret));

        // 5. Confirm without rememberMe: no new family, platform cookie cleared.
        using var confirm = await PostJsonAsync("/platform/auth/mfa/confirm",
            new
            {
                email = WebHttpSeed.PlatformAdminEmail,
                password = NewPassword,
                code = Totp.ComputeCode(secret, stepOffset: 0),
            });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        AssertClearing(SingleSetCookie(confirm, "dk_platform_refresh"), "dk_platform_refresh");

        // 6. Platform login with password + TOTP succeeds.
        using var platformLogin = await PostJsonAsync("/platform/auth/login",
            new
            {
                email = WebHttpSeed.PlatformAdminEmail,
                password = NewPassword,
                code = Totp.ComputeCode(secret, stepOffset: 1),
                rememberMe = true,
            });
        Assert.Equal(HttpStatusCode.OK, platformLogin.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(
            CookieValue(SingleSetCookie(platformLogin, "dk_platform_refresh"), "dk_platform_refresh")));
    }

    private async Task<HttpResponseMessage> PostJsonAsync(string url, object body, string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        return await _raw.SendAsync(request);
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("errorCode").GetString();
    }

    private static string SingleSetCookie(HttpResponseMessage response, string name)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var values),
            "Response carried no Set-Cookie header.");
        var cookie = values!.SingleOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal));
        Assert.False(cookie is null, $"No {name} Set-Cookie among: {string.Join(" | ", values!)}");
        return cookie!;
    }

    private static string CookieValue(string setCookie, string name)
    {
        var first = setCookie.Split(';')[0];
        Assert.StartsWith(name + "=", first);
        return first[(name.Length + 1)..];
    }

    private static void AssertClearing(string setCookie, string name)
    {
        Assert.Equal(name + "=", setCookie.Split(';')[0]);
        Assert.True(
            setCookie.Contains("max-age=0", StringComparison.OrdinalIgnoreCase)
            || setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase),
            $"Set-Cookie did not expire the cookie: {setCookie}");
    }

    private static void AssertNoClearing(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            return;
        Assert.DoesNotContain(values!,
            v => v.StartsWith(name + "=", StringComparison.Ordinal));
    }
}
