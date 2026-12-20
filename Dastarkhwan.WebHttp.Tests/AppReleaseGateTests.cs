using System.Text.Json;
using Dastarkhwan.Web.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>VER-04 follow-up: X-App-Release minimum-release gate.
/// Unset minimum never blocks; a configured minimum refuses only
/// mutating requests from a below-minimum (or unidentifiable)
/// client with 409 client_too_old; reads always pass.</summary>
public sealed class AppReleaseGateTests
{
    private static async Task<(int Status, string Body, bool NextCalled)> RunAsync(
        string? minimumRelease, string method, string? clientRelease)
    {
        var nextCalled = false;
        var middleware = new AppReleaseMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            minimumRelease,
            NullLogger<AppReleaseMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = "/orders";
        if (clientRelease is not null)
            context.Request.Headers[AppReleaseMiddleware.HeaderName] = clientRelease;
        context.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, body, nextCalled);
    }

    [Fact]
    public async Task Unset_or_invalid_minimum_never_blocks()
    {
        foreach (var minimum in new string?[] { null, "", "  ", "not-a-release", "2026.13.x" })
        {
            var (status, _, nextCalled) = await RunAsync(minimum, "POST", null);
            Assert.True(nextCalled, minimum ?? "(null)");
            Assert.Equal(200, status);
        }
    }

    [Fact]
    public async Task Mutating_below_minimum_is_409_client_too_old()
    {
        foreach (var method in new[] { "POST", "PUT", "PATCH", "DELETE" })
        {
            var (status, body, nextCalled) =
                await RunAsync("2026.12.20.1", method, "2026.12.19.9");
            Assert.False(nextCalled, method);
            Assert.Equal(409, status);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("client_too_old", doc.RootElement.GetProperty("code").GetString());
            Assert.Equal("2026.12.20.1",
                doc.RootElement.GetProperty("minRelease").GetString());
        }
        // Missing / unstamped / unparseable client release is below
        // any configured minimum for writes.
        foreach (var client in new string?[] { null, "unknown", "abc1234", "" })
        {
            var (status, _, nextCalled) = await RunAsync("2026.12.20.1", "POST", client);
            Assert.False(nextCalled, client ?? "(absent)");
            Assert.Equal(409, status);
        }
    }

    [Fact]
    public async Task At_or_above_minimum_and_all_reads_pass()
    {
        foreach (var client in new[] { "2026.12.20.1", "2026.12.20.2", "2026.12.21", "2027.1.1.1" })
        {
            var (_, _, nextCalled) = await RunAsync("2026.12.20.1", "POST", client);
            Assert.True(nextCalled, client);
        }
        // Reads are never blocked, however old the tab.
        foreach (var method in new[] { "GET", "HEAD", "OPTIONS" })
        {
            var (_, _, nextCalled) = await RunAsync("2026.12.20.1", method, "2020.1.1.1");
            Assert.True(nextCalled, method);
        }
    }

    /// <summary>Host-level regression (final testing D1): the shipped
    /// appsettings.json carries Compatibility:MinimumAppRelease = null
    /// (gate off). Passing that null through UseMiddleware crashed
    /// startup before any request ran — the direct-construction tests
    /// above cannot see it. Boot the real pipeline with the minimum
    /// explicitly null and prove the host starts and a mutating
    /// request is not refused by the (off) gate.</summary>
    [Fact]
    public async Task Host_starts_with_null_minimum_release_and_gate_off()
    {
        await using var host = await WebHttpHost.StartAsync(
            new Dictionary<string, string?>
            {
                [AppReleaseMiddleware.MinimumReleaseConfigKey] = null,
            });
        using var live = await host.Client.GetAsync("/health/live");
        Assert.Equal(200, (int)live.StatusCode);
        using var post = await host.Client.PostAsync(
            "/health/live", new StringContent(""));
        Assert.NotEqual(409, (int)post.StatusCode);
    }

    [Fact]
    public void Release_comparison_is_numeric_per_segment()
    {
        Assert.True(AppRelease.TryParse("2026.12.20.1", out var minimum));
        Assert.True(AppRelease.IsBelowMinimum("2026.12.20", minimum));
        Assert.False(AppRelease.IsBelowMinimum("2026.12.20.0",
            new long[] { 2026, 12, 20 }));
        Assert.True(AppRelease.IsBelowMinimum("2026.9.30.99", minimum));
        Assert.False(AppRelease.IsBelowMinimum("2026.12.20.10", minimum));
        Assert.False(AppRelease.TryParse("unknown", out _));
        Assert.False(AppRelease.TryParse("2026", out _));
        Assert.False(AppRelease.TryParse("2026.12.20.1.2.3.4", out _));
        Assert.Null(AppRelease.SanitizeForLog("2026.12.20\nInjected: x"));
        Assert.Equal("2026.12.20.1", AppRelease.SanitizeForLog(" 2026.12.20.1 "));
    }
}
