using System.Text.Json;
using CoreKit.Identity.Settings;
using Dastarkhwan.Web.Composition;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// AUTH-PL-03: the startup posture guard, exercised as the pure function
/// StartupComposition calls — no host boot needed. Outside Development,
/// RequireMfa and cookie RequireSecure are mandatory unless the owner
/// acknowledgement flag is set; Development is never blocked.
/// </summary>
public sealed class PlatformSecurityPostureTests
{
    [Fact]
    public void Production_strong_posture_passes_and_logs_posture()
    {
        var lines = PlatformSecurityPosture.Validate(
            isDevelopment: false, requireMfa: true,
            requireSecureCookie: true, ownerAcknowledgedInsecurePosture: false);

        Assert.Contains(lines, l => l.Contains("RequireMfa=True"));
        Assert.Contains(lines, l => l.Contains("CookieRequireSecure=True"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Production_weakened_posture_without_acknowledgement_refuses_startup(
        bool requireMfa, bool requireSecureCookie)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            PlatformSecurityPosture.Validate(
                isDevelopment: false, requireMfa, requireSecureCookie,
                ownerAcknowledgedInsecurePosture: false));

        Assert.Contains("OwnerAcknowledgedInsecurePosture", ex.Message);
    }

    [Fact]
    public void Production_weakened_posture_with_acknowledgement_starts_with_warning()
    {
        var lines = PlatformSecurityPosture.Validate(
            isDevelopment: false, requireMfa: false,
            requireSecureCookie: false, ownerAcknowledgedInsecurePosture: true);

        Assert.Contains(lines, l => l.StartsWith("WARNING", StringComparison.Ordinal));
    }

    [Fact]
    public void Production_acknowledgement_with_strong_posture_still_warns_loudly()
    {
        // REV-C-04: a leftover ack must never sit silently in config.
        var lines = PlatformSecurityPosture.Validate(
            isDevelopment: false, requireMfa: true,
            requireSecureCookie: true, ownerAcknowledgedInsecurePosture: true);

        Assert.Contains(lines, l => l.StartsWith("WARNING", StringComparison.Ordinal)
            && l.Contains("OwnerAcknowledgedInsecurePosture", StringComparison.Ordinal));
    }

    [Fact]
    public void Production_seed_must_change_password_false_is_a_shortfall()
    {
        // REV-C-06: seeding a bootstrap admin that need not rotate its
        // password is a weakened posture outside Development.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            PlatformSecurityPosture.Validate(
                isDevelopment: false, requireMfa: true,
                requireSecureCookie: true, ownerAcknowledgedInsecurePosture: false,
                seedEnabled: true, seedMustChangePassword: false));
        Assert.Contains("MustChangePassword", ex.Message);

        // Seeding disabled: the flag is inert, no shortfall.
        var lines = PlatformSecurityPosture.Validate(
            isDevelopment: false, requireMfa: true,
            requireSecureCookie: true, ownerAcknowledgedInsecurePosture: false,
            seedEnabled: false, seedMustChangePassword: false);
        Assert.DoesNotContain(lines, l => l.StartsWith("WARNING", StringComparison.Ordinal));
    }

    [Fact]
    public void Production_cross_site_cookie_is_a_shortfall()
    {
        // B-5: CrossSite=true (SameSite=None refresh cookies, the
        // split-origin dev shape) copied into production must refuse
        // startup unless the owner acknowledgement covers it.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            PlatformSecurityPosture.Validate(
                isDevelopment: false, requireMfa: true,
                requireSecureCookie: true, ownerAcknowledgedInsecurePosture: false,
                crossSiteCookie: true));
        Assert.Contains("CrossSite", ex.Message);

        var lines = PlatformSecurityPosture.Validate(
            isDevelopment: false, requireMfa: true,
            requireSecureCookie: true, ownerAcknowledgedInsecurePosture: true,
            crossSiteCookie: true);
        Assert.Contains(lines, l => l.StartsWith("WARNING", StringComparison.Ordinal)
            && l.Contains("CrossSite", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("CookieCrossSite=True"));

        // Development split-origin work is never blocked.
        var dev = PlatformSecurityPosture.Validate(
            isDevelopment: true, requireMfa: false,
            requireSecureCookie: false, ownerAcknowledgedInsecurePosture: false,
            crossSiteCookie: true);
        Assert.NotEmpty(dev);
    }

    [Fact]
    public void Shipped_config_pins_refresh_lifetime_and_rate_limits()
    {
        // REV-E-03 / REV-A-01: the shipped values — 14d sliding refresh
        // (AUTH-BE-06), strict credential limit 10, higher refresh limit
        // 60 (AUTH-BE-04) — in appsettings.json, with the code default
        // agreeing so a deployment
        // missing the config section is not silently looser.
        var webDir = FindWebProjectDirectory();
        using var doc = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(webDir, "appsettings.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var identity = doc.RootElement.GetProperty("Identity");
        Assert.Equal(14, identity.GetProperty("Jwt").GetProperty("RefreshTokenDays").GetInt32());
        // B-2: shipped access lifetimes match the code defaults
        // (tenant 15m / platform 10m), never the old 120/30.
        Assert.Equal(15, identity.GetProperty("Jwt").GetProperty("AccessTokenMinutes").GetInt32());
        Assert.Equal(10, identity.GetProperty("Jwt").GetProperty("PlatformAccessTokenMinutes").GetInt32());
        Assert.Equal(15, new JwtOptions().AccessTokenMinutes);
        Assert.Equal(10, new JwtOptions().PlatformAccessTokenMinutes);
        // B-6: 30s reuse grace in shipped config and code default.
        Assert.Equal(30, identity.GetProperty("Jwt").GetProperty("RefreshReuseGraceSeconds").GetInt32());
        Assert.Equal(30, new JwtOptions().RefreshReuseGraceSeconds);
        Assert.Equal(10, identity.GetProperty("RateLimit").GetProperty("PermitLimit").GetInt32());
        Assert.Equal(60, identity.GetProperty("RateLimit").GetProperty("RefreshPermitLimit").GetInt32());
        Assert.Equal(10, new IdentityRateLimitOptions().PermitLimit);
        Assert.Equal(60, new IdentityRateLimitOptions().RefreshPermitLimit);

        // The colon-form .env.example duplicates were removed in the
        // centralized configuration program; appsettings.json (asserted
        // above) is the one shipped source for these values.
    }

    private static string FindWebProjectDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Web", "Dastarkhwan.Web.csproj")))
            dir = dir.Parent;
        Assert.False(dir is null, "Could not locate the repository root above the test output.");
        return Path.Combine(dir!.FullName, "Dastarkhwan.Web");
    }

    [Fact]
    public void Development_weakened_posture_is_never_blocked()
    {
        var lines = PlatformSecurityPosture.Validate(
            isDevelopment: true, requireMfa: false,
            requireSecureCookie: false, ownerAcknowledgedInsecurePosture: false);

        Assert.NotEmpty(lines);
    }
}
