using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Opt-in end-to-end check of the Development Mailpit sink: boots the full
/// composed host (SQLite contexts) with <c>Email:Provider=Smtp</c> pointed at
/// Mailpit, registers a user, and completes email verification AND password
/// reset using only the links delivered to the Mailpit inbox. Run with
/// <c>$env:MAILPIT_INTEGRATION=1</c> while <c>dastarkhwan-mailpit</c> is up;
/// without the variable it is a no-op, so the normal test run has no
/// external dependency.
/// </summary>
public sealed class MailpitEmailWorkflowTests
{
    private const string Password = "MailpitOwner!2026";
    private const string ResetPassword = "MailpitOwner!2027";

    [Fact]
    [Trait("Category", "MailpitIntegration")]
    public async Task Register_verify_and_reset_round_trip_through_mailpit()
    {
        if (Environment.GetEnvironmentVariable("MAILPIT_INTEGRATION") != "1")
            return;

        await using var host = await WebHttpHost.StartAsync(new Dictionary<string, string?>
        {
            ["Email:Provider"] = "Smtp",
            ["Email:BaseUrl"] = "http://localhost:5173",
            ["Email:Smtp:Host"] = "127.0.0.1",
            ["Email:Smtp:Port"] = "1025",
            ["Email:Smtp:EnableSsl"] = "false",
            ["Email:Smtp:FromEmail"] = "noreply@dastarkhwan.local",
        });

        var email = $"mailpit-flow-{Guid.NewGuid():N}@example.com";
        var mobile = "0300" + Random.Shared.Next(1000000, 9999999).ToString();

        using var register = await PostJsonAsync(host, "/identity/auth/register",
            new { email, password = Password, displayName = "Mailpit Flow", mobile });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        var verificationToken = await WaitForTokenAsync(email, "verify-email");
        using var verify = await PostJsonAsync(host, "/identity/auth/verify-email",
            new { token = verificationToken });
        Assert.Equal(HttpStatusCode.NoContent, verify.StatusCode);

        // The used verification link is dead.
        using var verifyAgain = await PostJsonAsync(host, "/identity/auth/verify-email",
            new { token = verificationToken });
        Assert.NotEqual(HttpStatusCode.NoContent, verifyAgain.StatusCode);

        using var forgot = await PostJsonAsync(host, "/identity/auth/forgot-password",
            new { email });
        Assert.Equal(HttpStatusCode.NoContent, forgot.StatusCode);

        var resetToken = await WaitForTokenAsync(email, "reset-password");
        using var reset = await PostJsonAsync(host, "/identity/auth/reset-password",
            new { token = resetToken, newPassword = ResetPassword });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);

        // The used reset link is dead too.
        using var resetAgain = await PostJsonAsync(host, "/identity/auth/reset-password",
            new { token = resetToken, newPassword = "MailpitOwner!2028" });
        Assert.NotEqual(HttpStatusCode.NoContent, resetAgain.StatusCode);

        // The reset password works; the old one no longer does.
        using var loginNew = await PostJsonAsync(host, "/identity/auth/login",
            new { email, password = ResetPassword });
        Assert.Equal(HttpStatusCode.OK, loginNew.StatusCode);
        using var loginOld = await PostJsonAsync(host, "/identity/auth/login",
            new { email, password = Password });
        Assert.NotEqual(HttpStatusCode.OK, loginOld.StatusCode);
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(
        WebHttpHost host, string url, object body) =>
        await host.Client.PostAsync(url,
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    /// <summary>
    /// Polls the real Mailpit API for a message to <paramref name="email"/>
    /// and returns the token from its <paramref name="route"/> link. The
    /// to: filter is only a prefilter; recipients are matched exactly.
    /// </summary>
    private static async Task<string> WaitForTokenAsync(string email, string route)
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:8025") };
        var query = Uri.EscapeDataString($"to:{email}");

        for (var attempt = 0; attempt < 120; attempt++)
        {
            using var list = JsonDocument.Parse(
                await http.GetStringAsync($"/api/v1/messages?query={query}"));
            foreach (var message in list.RootElement.GetProperty("messages").EnumerateArray())
            {
                if (!message.GetProperty("To").EnumerateArray()
                        .Any(t => t.GetProperty("Address").GetString() == email))
                    continue;

                var id = message.GetProperty("ID").GetString();
                using var detail = JsonDocument.Parse(
                    await http.GetStringAsync($"/api/v1/message/{id}"));
                var body = (detail.RootElement.GetProperty("Text").GetString() ?? string.Empty)
                    + (detail.RootElement.GetProperty("HTML").GetString() ?? string.Empty);

                var match = Regex.Match(body, $"{Regex.Escape(route)}\\?token=([^\"&<\\s]+)");
                if (match.Success)
                    return Uri.UnescapeDataString(match.Groups[1].Value);
            }
            await Task.Delay(500);
        }

        throw new InvalidOperationException($"No {route} mail reached Mailpit for {email}.");
    }
}
