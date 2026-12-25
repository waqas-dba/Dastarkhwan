using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// BILL-05 commission adjustment endpoints (#19/#20 + detail) over
/// real HTTP, born dark: a fresh host's tenant has never been Live,
/// so manual adjustment creation refuses 409
/// subscription.commission_not_live, the list reads honestly empty,
/// unknown tenant/adjustment are 404, and anonymous/tenant callers
/// are refused — platform routes only, no tenant surface. Money
/// behaviour (reversal formula, manual idempotency, audit) is
/// proven at service level in CommissionAdjustmentTests and on
/// PostgreSQL; this class pins the HTTP surface and dark posture.
/// </summary>
public sealed class CommissionAdjustmentHttpTests : IAsyncLifetime
{
    private readonly WebHttpFixture _fx = new();
    private string _platformToken = string.Empty;

    public async Task InitializeAsync()
    {
        await _fx.InitializeAsync();
        _platformToken = await LoginPlatformAdminAsync();
    }

    public async Task DisposeAsync() => await _fx.DisposeAsync();

    [Fact]
    public async Task ManualCreate_NeverLiveTenant_Refused409_ListEmpty_DetailUnknown404()
    {
        var tenantId = _fx.PublicTenantId;

        var (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{tenantId}/commission-adjustments", _platformToken,
            new
            {
                kind = "ManualCredit",
                amount = 10m,
                reason = "correction",
                idempotencyKey = "http-never-live",
            });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("subscription.commission_not_live", body);

        // RefundReversal is a system fact, never a payload kind.
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{tenantId}/commission-adjustments", _platformToken,
            new
            {
                kind = "RefundReversal",
                amount = 10m,
                reason = "forged reversal",
                idempotencyKey = "http-forged",
            });
        Assert.Equal(HttpStatusCode.BadRequest, status);

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{tenantId}/commission-adjustments", _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"list: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{tenantId}/commission-adjustments?pending=true&kind=ManualCredit",
            _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"filtered list: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        (status, _) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{tenantId}/commission-adjustments/{Guid.NewGuid()}",
            _platformToken);
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task UnknownTenant404_AnonymousAndTenantRefused()
    {
        var unknownTenant = Guid.NewGuid();

        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{unknownTenant}/commission-adjustments", _platformToken);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.tenant_not_found", body);

        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{unknownTenant}/commission-adjustments", _platformToken,
            new
            {
                kind = "ManualDebit",
                amount = 5m,
                reason = "orphan",
                idempotencyKey = "http-orphan",
            });
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.tenant_not_found", body);

        (status, _) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{_fx.PublicTenantId}/commission-adjustments", null);
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"anonymous list: {(int)status}");

        (status, _) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{_fx.PublicTenantId}/commission-adjustments",
            _fx.TenantAToken,
            new
            {
                kind = "ManualCredit",
                amount = 10m,
                reason = "tenant trying",
                idempotencyKey = "http-tenant",
            });
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"tenant create: {(int)status}");
    }

    private async Task<string> LoginPlatformAdminAsync()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            Credentials());
        if (status != HttpStatusCode.OK)
        {
            (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/setup", null,
                Credentials());
            Assert.True(status == HttpStatusCode.OK, $"mfa setup: {(int)status} {body}");
            string enrollmentUri;
            using (var doc = JsonDocument.Parse(body))
                enrollmentUri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
            var secret = Regex.Match(enrollmentUri, "[?&]secret=([^&]+)").Groups[1].Value;
            (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/confirm", null,
                Credentials(Totp.ComputeCode(secret, stepOffset: 0)));
            Assert.True(status == HttpStatusCode.OK, $"mfa confirm: {(int)status} {body}");
            (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
                Credentials(Totp.ComputeCode(secret, stepOffset: 1)));
        }
        Assert.True(status == HttpStatusCode.OK, $"platform login: {(int)status} {body}");
        using var login = JsonDocument.Parse(body);
        return login.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static object Credentials(string? code = null) => code is null
        ? new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword }
        : new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, code };
}
