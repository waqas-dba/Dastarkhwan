using System.Net;
using System.Text.Json;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Captcha config on BOTH planes (01 §4.9): platform login accepts a
/// captcha token, so GET /platform/auth/captcha-config must answer the
/// same public-safe payload as GET /identity/auth/captcha-config —
/// the platform sign-in page no longer fetches cross-plane. This
/// harness runs captcha Off, so both answers advertise no provider/key.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class CaptchaConfigHttpTests
{
    private readonly WebHttpFixture _fixture;

    public CaptchaConfigHttpTests(WebHttpFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData("/identity/auth/captcha-config")]
    [InlineData("/platform/auth/captcha-config")]
    public async Task Captcha_config_answers_anonymously_on_both_planes(string path)
    {
        var (status, body) = await _fixture.SendAsync(HttpMethod.Get, path, null);

        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("off", doc.RootElement.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("provider").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("siteKey").ValueKind);
    }
}
