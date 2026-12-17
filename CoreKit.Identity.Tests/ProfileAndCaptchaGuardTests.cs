using CoreKit.Identity.Extensions;
using CoreKit.Identity.Models;
using CoreKit.Identity.Settings;
using CoreKit.Identity.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Identity.Tests;

/// <summary>
/// D-146A (contract audit items 10): self-service profile edit (display name
/// only) and the captcha startup guard — enabling captcha without a client
/// widget must fail options validation, because the shipped frontend cannot
/// answer a challenge and every login would lock out.
/// </summary>
public sealed class ProfileAndCaptchaGuardTests
{
    [Fact]
    public async Task UpdateProfile_ChangesDisplayName_AndReturnsUpdatedUser()
    {
        using var env = new TestEnv();
        env.SignInStaff();

        var result = await env.AuthService.UpdateProfileAsync(
            new UpdateProfileRequest { DisplayName = "  Ali Raza  " });

        Assert.True(result.IsSuccess);
        Assert.Equal("Ali Raza", result.Value.DisplayName);
        var me = await env.AuthService.GetCurrentUserAsync();
        Assert.Equal("Ali Raza", me.Value.DisplayName);
    }

    [Fact]
    public async Task UpdateProfile_WritesAuditRow()
    {
        // B9 (UX-033): the platform My-profile save is audited.
        using var env = new TestEnv();
        env.SignInStaff();

        var result = await env.AuthService.UpdateProfileAsync(
            new UpdateProfileRequest { DisplayName = "Ali Raza" });

        Assert.True(result.IsSuccess);
        var rows = await env.Db.IdentityAuditLogs.AsNoTracking().ToListAsync();
        var row = Assert.Single(rows, r => r.EventType == "identity.profile_updated");
        Assert.Equal(env.StaffUserId, row.UserId);
    }

    [Fact]
    public async Task UpdateProfile_EmptyName_ClearsIt()
    {
        using var env = new TestEnv();
        env.SignInStaff();

        var result = await env.AuthService.UpdateProfileAsync(
            new UpdateProfileRequest { DisplayName = "" });

        Assert.True(result.IsSuccess);
        Assert.Null(result.Value.DisplayName);
    }

    [Fact]
    public async Task UpdateProfile_TooLongName_IsRefused()
    {
        using var env = new TestEnv();
        env.SignInStaff();

        var result = await env.AuthService.UpdateProfileAsync(
            new UpdateProfileRequest { DisplayName = new string('x', 201) });

        Assert.True(result.IsFailure);
    }

    [Fact]
    public async Task UpdateProfile_Anonymous_IsRefused()
    {
        using var env = new TestEnv();
        env.SignOut();

        var result = await env.AuthService.UpdateProfileAsync(
            new UpdateProfileRequest { DisplayName = "Nobody" });

        Assert.True(result.IsFailure);
    }

    private static ServiceProvider BuildProvider(IDictionary<string, string?> extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["Identity:Jwt:SigningKey"] = "captcha-guard-test-signing-key-0123456789abcdef",
            ["Identity:Jwt:Issuer"] = "captcha-tests",
            ["Identity:Jwt:Audience"] = "captcha-tests-api",
            ["Identity:Jwt:PlatformAudience"] = "captcha-tests-platform",
        };
        foreach (var (key, value) in extra)
            values[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddIdentity(configuration, options => options.UseSqlite("DataSource=:memory:"));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void CaptchaEnabled_WithoutClientWidget_FailsStartupValidation()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Identity:Captcha:Mode"] = "Always",
            ["Identity:Captcha:SecretKey"] = "test-secret",
        });

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<IdentityCaptchaOptions>>().Value);
        Assert.Contains("ClientWidgetConfigured", ex.Message);
    }

    [Fact]
    public void CaptchaEnabled_WithWidgetAndSecret_IsAccepted()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Identity:Captcha:Mode"] = "OnSuspicious",
            ["Identity:Captcha:SecretKey"] = "test-secret",
            ["Identity:Captcha:SiteKey"] = "test-site-key",
            ["Identity:Captcha:Provider"] = "hcaptcha",
            ["Identity:Captcha:ClientWidgetConfigured"] = "true",
        });

        var options = provider.GetRequiredService<IOptions<IdentityCaptchaOptions>>().Value;
        Assert.Equal(CaptchaMode.OnSuspicious, options.Mode);
        Assert.Equal("test-site-key", options.SiteKey);
        Assert.Equal("hcaptcha", options.Provider);
    }

    [Fact]
    public void CaptchaEnabled_WithoutSiteKey_FailsStartupValidation()
    {
        // B4: no public site key = the widget cannot render = the
        // challenge is unanswerable, so startup must refuse.
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Identity:Captcha:Mode"] = "Always",
            ["Identity:Captcha:SecretKey"] = "test-secret",
            ["Identity:Captcha:ClientWidgetConfigured"] = "true",
        });

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<IdentityCaptchaOptions>>().Value);
        Assert.Contains("SiteKey", ex.Message);
    }

    [Fact]
    public void CaptchaEnabled_WithUnknownProvider_FailsStartupValidation()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Identity:Captcha:Mode"] = "Always",
            ["Identity:Captcha:SecretKey"] = "test-secret",
            ["Identity:Captcha:SiteKey"] = "test-site-key",
            ["Identity:Captcha:Provider"] = "some-paid-provider",
            ["Identity:Captcha:ClientWidgetConfigured"] = "true",
        });

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<IdentityCaptchaOptions>>().Value);
    }

    [Fact]
    public void CaptchaOff_NeedsNoWidgetOrSecret()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>());

        var options = provider.GetRequiredService<IOptions<IdentityCaptchaOptions>>().Value;
        Assert.Equal(CaptchaMode.Off, options.Mode);
    }
}
