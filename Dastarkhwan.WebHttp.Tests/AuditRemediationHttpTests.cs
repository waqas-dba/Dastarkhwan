using System.Net;
using System.Text.Json;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>Audit remediation 2026-12-12: E-05 framework errors (401/404/
/// 405) carry the canonical problem envelope, oracle-free.</summary>
[Collection(WebHttpCollection.Name)]
public sealed class AuditRemediationHttpTests
{
    private readonly WebHttpFixture _fx;
    public AuditRemediationHttpTests(WebHttpFixture fx) => _fx = fx;

    private static void AssertEnvelope(string body, int status, string errorCode)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal(status, root.GetProperty("status").GetInt32());
        Assert.Equal(errorCode, root.GetProperty("errorCode").GetString());
        Assert.True(root.TryGetProperty("traceId", out _));
        Assert.True(root.TryGetProperty("type", out _));
    }

    [Fact]
    public async Task Unknown_route_is_a_canonical_404()
    {
        var (status, body) = await _fx.SendAsync(
            HttpMethod.Get, "/no-such-route-audit-probe", null);
        Assert.Equal(HttpStatusCode.NotFound, status);
        AssertEnvelope(body, 404, "not_found");
    }

    [Fact]
    public async Task Unauthenticated_protected_route_is_a_canonical_401()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Get, "/store/", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        AssertEnvelope(body, 401, "auth.not_authenticated");
    }

    [Fact]
    public async Task Wrong_method_is_a_canonical_405()
    {
        var (status, body) = await _fx.SendAsync(
            HttpMethod.Delete, "/identity/auth/login", null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, status);
        AssertEnvelope(body, 405, "method_not_allowed");
    }
}
