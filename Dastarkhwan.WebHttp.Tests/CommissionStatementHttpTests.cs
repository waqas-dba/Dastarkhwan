using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// BILL-06 commission statement reads + preview over real HTTP
/// (endpoints #13/#14/#22, D-174), born dark: a fresh host has
/// no statements, the list reads honestly empty, unknown
/// statement/tenant are 404 with stable codes, preview answers
/// Shadow and Live honestly for a never-enabled tenant (null
/// period bounds, zero totals — never invented bounds), invalid
/// mode is 400, and anonymous/tenant callers are refused.
/// BILL-07 registers generate-due (#15) and credit conversion
/// (#23): born dark, generate-due refuses 409
/// commission_disabled (never an empty success), conversion
/// with no stranded credit refuses 409 insufficient, unknown
/// tenants 404, anonymous callers are refused. Claim/period/
/// credit money behaviour is proven at service level in
/// CommissionStatementTests/CommissionIssuanceTests and on
/// PostgreSQL (CommissionIssuancePgTests).
/// </summary>
public sealed class CommissionStatementHttpTests : IAsyncLifetime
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
    public async Task StatementListEmpty_DetailUnknown404_PreviewHonestEmpty()
    {
        var tenantId = _fx.PublicTenantId;

        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/subscriptions/commission/statements", _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"list: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/commission/statements?tenantId={tenantId}",
            _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"tenant list: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/commission/statements/{Guid.NewGuid()}",
            _platformToken);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.commission_statement_not_found", body);

        foreach (var mode in new[] { "Shadow", "Live" })
        {
            (status, body) = await _fx.SendAsync(HttpMethod.Get,
                $"/platform/subscriptions/{tenantId}/commission/preview?mode={mode}",
                _platformToken);
            Assert.True(status == HttpStatusCode.OK,
                $"preview {mode}: {(int)status} {body}");
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            Assert.Equal(mode, root.GetProperty("mode").GetString());
            Assert.Equal(0m, root.GetProperty("preCreditNetAmount").GetDecimal());
            Assert.Equal(0, root.GetProperty("accrualCount").GetInt32());
            Assert.False(root.GetProperty("flagOn").GetBoolean());
        }

        // Default mode is Live.
        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{tenantId}/commission/preview", _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"preview default: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal("Live", doc.RootElement.GetProperty("mode").GetString());

        (status, _) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{tenantId}/commission/preview?mode=live",
            _platformToken);
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task UnknownTenant404_AnonymousAndTenantRefused_Bill07RoutesDarkPosture()
    {
        var unknownTenant = Guid.NewGuid();

        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{unknownTenant}/commission/preview?mode=Live",
            _platformToken);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.tenant_not_found", body);

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/commission/statements?tenantId={unknownTenant}",
            _platformToken);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.tenant_not_found", body);

        (status, _) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/subscriptions/commission/statements", null);
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"anonymous list: {(int)status}");

        (status, _) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/subscriptions/{_fx.PublicTenantId}/commission/preview?mode=Shadow",
            _fx.TenantAToken);
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"tenant preview: {(int)status}");

        // BILL-07 #15 born dark: flag off refuses 409, never an
        // empty success that reads as "nothing due".
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{_fx.PublicTenantId}/commission/statements/generate-due",
            _platformToken,
            new { final = false, idempotencyKey = "http-generate-due" });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("subscription.commission_disabled", body);

        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{unknownTenant}/commission/statements/generate-due",
            _platformToken,
            new { final = false, idempotencyKey = "http-generate-unknown" });
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("subscription.tenant_not_found", body);

        (status, _) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{_fx.PublicTenantId}/commission/statements/generate-due",
            null,
            new { final = false, idempotencyKey = "http-generate-anon" });
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"anonymous generate-due: {(int)status}");

        // BILL-07 #23: no stranded credit -> 409 insufficient
        // (both platform keys held by the platform admin).
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{_fx.PublicTenantId}/commission-credit/convert-to-refund",
            _platformToken,
            new { amount = 10m, reason = "convert", idempotencyKey = "http-convert" });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("subscription.commission_credit_insufficient", body);

        (status, _) = await _fx.SendAsync(HttpMethod.Post,
            $"/platform/subscriptions/{_fx.PublicTenantId}/commission-credit/convert-to-refund",
            _fx.TenantAToken,
            new { amount = 10m, reason = "convert", idempotencyKey = "http-convert-tenant" });
        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"tenant conversion: {(int)status}");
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
