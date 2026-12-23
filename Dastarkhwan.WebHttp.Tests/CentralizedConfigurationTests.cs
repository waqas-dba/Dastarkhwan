using Dastarkhwan.Web.Configuration;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>Centralized configuration guards (owner-approved
/// 2026-12-21): environment allowlist, placeholder rejection,
/// Development defence, seed blanking, partial integrations, email
/// provider-conditional fail-fast, registry classification.</summary>
public sealed class CentralizedConfigurationTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => p.Value))
            .Build();

    [Theory]
    [InlineData("Development")]
    [InlineData("Staging")]
    [InlineData("Production")]
    public void Supported_environments_pass(string env) =>
        CentralizedConfiguration.ValidateEnvironmentName(env);

    [Theory]
    [InlineData("SaaS")]
    [InlineData("Prod")]
    [InlineData("Testing")]
    [InlineData("")]
    public void Unknown_environments_refuse(string env) =>
        Assert.Throws<InvalidOperationException>(() =>
            CentralizedConfiguration.ValidateEnvironmentName(env));

    [Fact]
    public void Testing_passes_only_with_explicit_opt_in()
    {
        // No test host in this repo runs as Testing; the deployed
        // binary refuses it (it would skip Production-only posture
        // legs) unless a test host explicitly opts in.
        CentralizedConfiguration.ValidateEnvironmentName("Testing", allowTesting: true);
        Assert.Throws<InvalidOperationException>(() =>
            CentralizedConfiguration.ValidateEnvironmentName("SaaS", allowTesting: true));
    }

    [Fact]
    public void Placeholder_values_refuse_naming_the_key_not_the_value()
    {
        var config = Config(("Identity:Jwt:SigningKey", "${JWT_SIGNING_KEY}"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            CentralizedConfiguration.RejectPlaceholders(config));
        Assert.Contains("Identity:Jwt:SigningKey", ex.Message);
        Assert.DoesNotContain("${JWT_SIGNING_KEY}", ex.Message);
    }

    [Fact]
    public void Tile_template_braces_are_not_placeholders()
    {
        var config = Config(("Map:TileUrl", "https://tile.openstreetmap.org/{z}/{x}/{y}.png"));
        CentralizedConfiguration.RejectPlaceholders(config);
    }

    [Fact]
    public void Development_refuses_non_local_database()
    {
        var config = Config(
            ("ConnectionStrings:Default", "Host=db.example.com;Database=x;Username=u;Password=p"),
            ("Email:BaseUrl", "http://localhost:5000"));
        Assert.Throws<InvalidOperationException>(() =>
            CentralizedConfiguration.Validate(config, isDevelopment: true));
    }

    [Fact]
    public void Development_refuses_non_local_email_base()
    {
        var config = Config(
            ("ConnectionStrings:Default", "Host=127.0.0.1;Database=x;Username=u;Password=p"),
            ("Email:BaseUrl", "https://app.dastarkhwan.pk"));
        Assert.Throws<InvalidOperationException>(() =>
            CentralizedConfiguration.Validate(config, isDevelopment: true));
    }

    [Fact]
    public void Development_local_config_passes()
    {
        var config = Config(
            ("ConnectionStrings:Default", "Host=127.0.0.1;Database=x;Username=u;Password=p"),
            ("Email:BaseUrl", "http://localhost:5000"));
        CentralizedConfiguration.Validate(config, isDevelopment: true);
    }

    [Fact]
    public void Seed_secrets_left_configured_outside_development_refuse()
    {
        var config = Config(
            ("Identity:Seed:Enabled", "false"),
            ("Identity:Seed:AdminPassword", "left-behind"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            CentralizedConfiguration.Validate(config, isDevelopment: false));
        Assert.Contains("Identity:Seed:AdminPassword", ex.Message);
        Assert.DoesNotContain("left-behind", ex.Message);
    }

    [Fact]
    public void Partial_monitoring_refuses()
    {
        var config = Config(("Monitoring:IngestUrl", "https://monitoring.example.com"));
        Assert.Throws<InvalidOperationException>(() =>
            CentralizedConfiguration.Validate(config, isDevelopment: false));
    }

    [Fact]
    public void Registry_classifies_crown_jewels_secret_and_public_config_public()
    {
        Assert.True(ConfigRegistry.IsSecretKey("Identity:Jwt:SigningKey"));
        Assert.True(ConfigRegistry.IsSecretKey("Notifications:Push:ServiceAccountPath"));
        Assert.False(ConfigRegistry.IsSecretKey("Notifications:Push:ApiKey"));
        Assert.False(ConfigRegistry.IsSecretKey("Map:TileUrl"));
        Assert.DoesNotContain(ConfigRegistry.Entries,
            e => e.Key.Contains("ServiceAccountJson"));
    }

    [Fact]
    public void Every_secret_file_key_has_a_forwarded_companion_row()
    {
        // Review P2-5: 6 of 10 SecretFileKeys had code support but no
        // compose/env channel. Every entry must have a "<Key>File"
        // registry row with operator + container names (the parity
        // script then proves compose/env-example forwarding).
        Assert.NotEmpty(ConfigRegistry.SecretFileKeys);
        foreach (var key in ConfigRegistry.SecretFileKeys)
        {
            var companion = Assert.Single(ConfigRegistry.Entries,
                e => e.Key == key + "File");
            Assert.False(string.IsNullOrWhiteSpace(companion.OperatorName), key);
            Assert.False(string.IsNullOrWhiteSpace(companion.ContainerName), key);
            Assert.Equal(ConfigClass.Secret, companion.Class);
        }
    }

    private static void ValidateEmail(bool isDevelopment, params (string, string?)[] pairs)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Config(pairs));
        services.AddEmailSender(isDevelopment);
        using var provider = services.BuildServiceProvider();
        foreach (var validator in provider.GetServices<IStartupValidator>())
            validator.Validate();
    }

    [Fact]
    public void Email_console_outside_development_refuses()
    {
        Assert.Throws<OptionsValidationException>(() => ValidateEmail(false,
            ("Email:Provider", "Console"),
            ("Email:BaseUrl", "https://app.dastarkhwan.pk")));
    }

    [Fact]
    public void Email_smtp_without_credentials_refuses_outside_development()
    {
        Assert.Throws<OptionsValidationException>(() => ValidateEmail(false,
            ("Email:Provider", "Smtp"),
            ("Email:BaseUrl", "https://app.dastarkhwan.pk"),
            ("Email:Smtp:Host", "smtp.dastarkhwan.pk")));
    }

    [Fact]
    public void Email_sendgrid_without_smtp_values_passes()
    {
        // Provider-conditional: API provider needs no SMTP values.
        ValidateEmail(false,
            ("Email:Provider", "SendGrid"),
            ("Email:BaseUrl", "https://app.dastarkhwan.pk"),
            ("Email:SendGrid:ApiKey", "real-key-value"),
            ("Email:SendGrid:FromEmail", "noreply@dastarkhwan.pk"));
    }

    [Fact]
    public void Email_console_in_development_passes()
    {
        ValidateEmail(true,
            ("Email:Provider", "Console"),
            ("Email:BaseUrl", "http://localhost:5000"));
    }

    [Fact]
    public void Email_mailpit_values_pass_in_development_but_never_outside_development()
    {
        // The Mailpit sink is credential-less and TLS-less. Development
        // accepts it; the very same values must never satisfy the
        // production SMTP posture (provider-conditional credentials).
        ValidateEmail(true,
            ("Email:Provider", "Smtp"),
            ("Email:BaseUrl", "http://localhost:5173"),
            ("Email:Smtp:Host", "127.0.0.1"),
            ("Email:Smtp:Port", "1025"),
            ("Email:Smtp:EnableSsl", "false"),
            ("Email:Smtp:FromEmail", "noreply@dastarkhwan.local"));

        Assert.Throws<OptionsValidationException>(() => ValidateEmail(false,
            ("Email:Provider", "Smtp"),
            ("Email:BaseUrl", "https://app.dastarkhwan.pk"),
            ("Email:Smtp:Host", "127.0.0.1"),
            ("Email:Smtp:Port", "1025"),
            ("Email:Smtp:EnableSsl", "false"),
            ("Email:Smtp:FromEmail", "noreply@dastarkhwan.local")));
    }
}
