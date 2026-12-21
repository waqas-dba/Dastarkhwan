using System.Security.Cryptography;
using System.Text.Json;
using CoreKit.Notifications.Push;
using Xunit;

namespace CoreKit.Notifications.Tests;

/// <summary>FCM fail-fast validation: disabled is cleanly off, enabled
/// must be fully configured with a project-matching, token_uri-pinned
/// service-account file.</summary>
public sealed class PushOptionsValidatorTests
{
    private static PushOptions Enabled(string? serviceAccountPath) => new()
    {
        Enabled = true,
        ApiKey = "public-api-key",
        AuthDomain = "test.firebaseapp.com",
        ProjectId = "test-project",
        MessagingSenderId = "1234567890",
        AppId = "1:123:web:abc",
        VapidKey = "public-vapid",
        ServiceAccountPath = serviceAccountPath,
    };

    // Throwaway key generated per run (never a real credential): the
    // validator now parses the PEM at startup, so the fixture must be
    // a genuinely parseable RSA private key.
    private static readonly string TestPrivateKeyPem = CreateTestPem();

    private static string CreateTestPem()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    private static string WriteServiceAccount(
        string projectId = "test-project",
        string tokenUri = "https://oauth2.googleapis.com/token",
        string? type = "service_account",
        string? privateKey = null)
    {
        var path = Path.Combine(Path.GetTempPath(),
            "dk-sa-" + Guid.NewGuid().ToString("N") + ".json");
        var fields = new Dictionary<string, string>
        {
            ["project_id"] = projectId,
            ["client_email"] = "fcm@test.iam.gserviceaccount.com",
            ["private_key"] = privateKey ?? TestPrivateKeyPem,
            ["token_uri"] = tokenUri,
        };
        if (type is not null) fields["type"] = type;
        File.WriteAllText(path, JsonSerializer.Serialize(fields));
        return path;
    }

    [Fact]
    public void Disabled_is_cleanly_off_even_when_partial()
    {
        Assert.Null(PushOptionsValidator.Validate(new PushOptions { Enabled = false }));
        Assert.Null(PushOptionsValidator.Validate(
            new PushOptions { Enabled = false, ProjectId = "x" }));
    }

    [Fact]
    public void Enabled_partial_names_missing_keys()
    {
        var error = PushOptionsValidator.Validate(new PushOptions { Enabled = true });
        Assert.NotNull(error);
        Assert.Contains("Notifications:Push:ApiKey", error);
        Assert.Contains("Notifications:Push:ServiceAccountPath", error);
    }

    [Fact]
    public void Enabled_unreadable_file_refuses()
    {
        var error = PushOptionsValidator.Validate(
            Enabled("/nonexistent/service-account.json"));
        Assert.NotNull(error);
        Assert.Contains("cannot be read", error);
    }

    [Fact]
    public void Enabled_project_mismatch_refuses()
    {
        var error = PushOptionsValidator.Validate(
            Enabled(WriteServiceAccount(projectId: "other-project")));
        Assert.NotNull(error);
        Assert.Contains("does not match", error);
    }

    [Fact]
    public void Enabled_unpinned_token_uri_refuses()
    {
        var error = PushOptionsValidator.Validate(
            Enabled(WriteServiceAccount(tokenUri: "https://evil.example.com/token")));
        Assert.NotNull(error);
        Assert.Contains("token_uri", error);
    }

    [Fact]
    public void Enabled_fully_configured_passes()
    {
        Assert.Null(PushOptionsValidator.Validate(Enabled(WriteServiceAccount())));
    }

    [Fact]
    public void Enabled_missing_type_refuses()
    {
        var error = PushOptionsValidator.Validate(
            Enabled(WriteServiceAccount(type: null)));
        Assert.NotNull(error);
        Assert.Contains("service_account", error);
    }

    [Fact]
    public void Enabled_garbage_private_key_pem_refuses()
    {
        var error = PushOptionsValidator.Validate(Enabled(WriteServiceAccount(
            privateKey: "-----BEGIN PRIVATE KEY-----\nnot-a-key\n-----END PRIVATE KEY-----\n")));
        Assert.NotNull(error);
        Assert.Contains("private_key", error);
        Assert.DoesNotContain("not-a-key", error);
    }

    [Fact]
    public void Enabled_placeholder_public_config_refuses_naming_key()
    {
        var options = Enabled(WriteServiceAccount());
        options.ApiKey = "your-firebase-api-key";
        var error = PushOptionsValidator.Validate(options);
        Assert.NotNull(error);
        Assert.Contains("Notifications:Push:ApiKey", error);
        Assert.DoesNotContain("your-firebase-api-key", error);
    }

    [Fact]
    public void Enabled_non_https_app_base_url_refuses()
    {
        var options = Enabled(WriteServiceAccount());
        options.AppBaseUrl = "http://app.example.com";
        Assert.NotNull(PushOptionsValidator.Validate(options));
    }
}
