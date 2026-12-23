using Dastarkhwan.Web.Email;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Final auth review 2026-12-23 (AUTH-01): Email:BaseUrl is the frontend
/// origin verification/reset links are built on. A relative value or a
/// copied localhost dev value outside Development previously passed
/// startup and mailed dead links, silently stranding unconfirmed
/// accounts; it must now refuse startup validation instead. The shipped
/// default is the Vite dev origin, not the API origin. Fix cycle M1:
/// https is required outside Development (plain http would mail token
/// links over plaintext); http survives only as a Development loopback
/// origin. Unexecuted in the sandbox (no dotnet) — CI/owner run is the
/// first verdict.
/// </summary>
public sealed class EmailBaseUrlValidationTests
{
    [Theory]
    [InlineData("http://localhost:5173", true)]
    [InlineData("http://127.0.0.1:5173", true)]
    [InlineData("https://localhost:5173", true)]
    [InlineData("http://localhost:5000", true)]
    [InlineData("https://app.dastarkhwan.pk", true)]
    [InlineData("https://app.dastarkhwan.pk", false)]
    [InlineData("https://app.dastarkhwan.pk/portal", false)]
    public void Acceptable_base_urls_pass(string value, bool isDevelopment)
        => Assert.True(EmailOptions.IsAcceptableBaseUrl(value, isDevelopment));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", false)]
    [InlineData("app.dastarkhwan.pk", false)]
    [InlineData("/verify-email", true)]
    [InlineData("ftp://app.dastarkhwan.pk", false)]
    [InlineData("https://user@app.dastarkhwan.pk", false)]
    [InlineData("https://app.dastarkhwan.pk/?next=/x", false)]
    [InlineData("http://localhost:5173", false)]
    [InlineData("http://127.0.0.1:5173", false)]
    [InlineData("https://dev.localhost", false)]
    [InlineData("https://127.0.0.1:5173", false)]
    // M1: plain http to a public host outside Development would mail
    // verification/reset token links over plaintext.
    [InlineData("http://app.dastarkhwan.pk", false)]
    [InlineData("http://app.dastarkhwan.pk/portal", false)]
    [InlineData("http://0.0.0.0:5173", false)]
    // http is Development-loopback only, never a public host anywhere.
    [InlineData("http://app.dastarkhwan.pk", true)]
    [InlineData("http://0.0.0.0:5173", true)]
    public void Dead_link_base_urls_are_refused(string? value, bool isDevelopment)
        => Assert.False(EmailOptions.IsAcceptableBaseUrl(value, isDevelopment));

    [Fact]
    public void Default_base_url_is_the_frontend_dev_origin_not_the_api_origin()
        => Assert.Equal("http://localhost:5173", new EmailOptions().BaseUrl);
}
