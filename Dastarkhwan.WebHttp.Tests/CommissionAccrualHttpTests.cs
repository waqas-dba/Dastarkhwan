using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// BILL-04 commission enablement/accrual/exception endpoints
/// (#10-#12, #16-#18, #21 + detail) over real HTTP, born dark: the
/// subscription.commission flag is Proposed/Nobody in a fresh host,
/// so Live enablement refuses 409 commission_disabled while Shadow
/// enablement succeeds with plain-words warnings, and the preview/
/// queue/drill-down reads answer honestly. Own host/fixture
/// instance, like CommissionRateHttpTests. Accrual money behaviour
/// is proven at service level in CommissionAccrualTests and on
/// PostgreSQL; this class pins the HTTP surface and dark posture.
/// </summary>
public sealed class CommissionAccrualHttpTests : IAsyncLifetime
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
    public async Task LiveEnable_RefusedWhileFlagDark_ShadowEnableWarns_DisableIdempotent()
    {
        var tenantId = _fx.PublicTenantId;

        // Born dark: Live refuses before rate/episode checks.
        var (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{tenantId}/commission/enable", _platformToken,
            new { mode = "Live", reason = "go live" });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("subscription.commission_disabled", body);

        // Shadow has no flag/rate precondition; warnings say why
        // nothing will accrue yet.
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{tenantId}/commission/enable", _platformToken,
            new { mode = "Shadow", reason = "shadow first" });
        Assert.True(status == HttpStatusCode.OK, $"shadow enable: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.True(doc.RootElement.GetProperty("changed").GetBoolean());
            Assert.Equal("Shadow", doc.RootElement.GetProperty("enablement")
                .GetProperty("mode").GetString());
            Assert.Equal("none", doc.RootElement.GetProperty("finalStatement").GetString());
            Assert.True(doc.RootElement.GetProperty("warnings").GetArrayLength() >= 1);
        }

        // Same-mode replay is an idempotent no-op.
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{tenantId}/commission/enable", _platformToken,
            new { mode = "Shadow", reason = "again" });
        Assert.True(status == HttpStatusCode.OK, $"shadow replay: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.False(doc.RootElement.GetProperty("changed").GetBoolean());

        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{tenantId}/commission/disable", _platformToken,
            new { reason = "stop shadow" });
        Assert.True(status == HttpStatusCode.OK, $"disable: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.True(doc.RootElement.GetProperty("changed").GetBoolean());
            Assert.Equal("none", doc.RootElement.GetProperty("finalStatement").GetString());
        }

        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{tenantId}/commission/disable", _platformToken,
            new { reason = "again" });
        Assert.True(status == HttpStatusCode.OK, $"disable again: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.False(doc.RootElement.GetProperty("changed").GetBoolean());
    }

    [Fact]
    public async Task PreviewExceptionsAccruals_Reads_UnknownTenant404_AnonymousRefused()
    {
        var tenantId = _fx.PublicTenantId;

        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/commission/effective-rate?tenantId={tenantId}",
            _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"preview: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(1000m, doc.RootElement.GetProperty("exampleOrderTotal").GetDecimal());
            Assert.True(doc.RootElement.GetProperty("legs").GetArrayLength() >= 3);
            Assert.Equal(0, doc.RootElement.GetProperty("openExceptionCount").GetInt32());
        }

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/subscriptions/commission/exceptions", _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"exceptions: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{tenantId}/commission/accruals", _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"accruals: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        var unknownTenant = Guid.NewGuid();
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{unknownTenant}/commission/enable", _platformToken,
            new { mode = "Shadow", reason = "orphan" });
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.tenant_not_found", body);

        (status, _) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/subscriptions/commission/exceptions", null);
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"anonymous exceptions: {(int)status}");

        (status, _) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{tenantId}/commission/enable", _fx.TenantAToken,
            new { mode = "Shadow", reason = "tenant trying" });
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"tenant enable: {(int)status}");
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
