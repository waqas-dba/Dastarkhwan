using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Feature Flags + first consumer (printing.enabled) over real
/// HTTP, own host/fixture instance so the flag row this class
/// creates cannot leak into the shared collection. Pins the wire
/// contract the frontend builds to:
///   * GET /platform/feature-flags/registry lists printing.enabled
///     (platform-only; a tenant token is refused);
///   * the compat create is born dark (Proposed, default off);
///   * PUT /platform/feature-flags/printing.enabled with
///     environments OMITTED preserves the stored allowlist — for a
///     release, for emergency-stop engage, and for release;
///   * GET /feature-flags/evaluated answers the caller's own
///     tenant verdict;
///   * while the stop is engaged, PUT print settings answers 403
///     printing.feature_disabled in the canonical problem envelope,
///     GET print settings still answers 200, and an unknown order
///     document still answers the service 404 (permission/existence
///     legs run before the flag leg);
///   * releasing the stop restores the settings write in the same
///     process, no restart.
/// Sandbox evidence only: one process, SQLite contexts, no live or
/// multi-instance timing claim.
/// </summary>
public sealed class FeatureFlagPrintingHttpTests : IAsyncLifetime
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
    public async Task Printing_flag_lifecycle_and_gate_over_http()
    {
        // Registry read is platform-only.
        var (tenantStatus, _) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/feature-flags/registry", _fx.TenantAToken);
        Assert.True(tenantStatus is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"tenant token on platform registry: {(int)tenantStatus}");

        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/feature-flags/registry", _platformToken);
        Assert.True(status == HttpStatusCode.OK, $"registry: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            var entry = doc.RootElement.EnumerateArray()
                .Single(x => x.GetProperty("key").GetString() == "printing.enabled");
            Assert.Equal("Receipt and kitchen printing", entry.GetProperty("name").GetString());
            Assert.Equal("Printing", entry.GetProperty("owningModule").GetString());
            Assert.Equal(JsonValueKind.Null,
                entry.GetProperty("entitlementKeyDependency").ValueKind);
            // The harness replaces the startup sync gate with
            // EnsureCreated, so no row exists until this test
            // creates the configuration through the compat POST.
            Assert.False(entry.GetProperty("isConfigured").GetBoolean());
        }

        // Born dark: even asking for Released/default-on creates
        // Proposed/default-off.
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            "/platform/feature-flags/", _platformToken, new
            {
                key = "printing.enabled",
                name = "Receipt and kitchen printing",
                description = "Controls generating customer receipt and kitchen ticket print documents and changing printer settings. Viewing printer settings and test print stay available when this is off.",
                owningModule = "Printing",
                lifecycle = 3,
                defaultEnabled = true,
                environments = new[] { "Development", "Staging", "Production" },
                introducedInRelease = "2026.12.20.1",
            });
        Assert.True(status == HttpStatusCode.OK, $"create: {(int)status} {body}");
        string stamp;
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("lifecycle").GetInt32());
            Assert.False(doc.RootElement.GetProperty("defaultEnabled").GetBoolean());
            stamp = doc.RootElement.GetProperty("concurrencyStamp").GetString()!;
        }

        var branchId = await MainBranchIdAsync();

        // Nobody: evaluated off for the tenant, settings write
        // refused by the flag, settings read still answers.
        Assert.False(await EvaluatedPrintingAsync());
        var (writeStatus, writeBody) = await PutSettingsAsync(branchId);
        Assert.Equal(HttpStatusCode.Forbidden, writeStatus);
        Assert.Contains("printing.feature_disabled", writeBody, StringComparison.Ordinal);
        Assert.Contains("turned off", writeBody, StringComparison.Ordinal);
        var (readStatus, _) = await _fx.SendAsync(HttpMethod.Get,
            $"/printing/branches/{branchId}/settings", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, readStatus);

        // Release to everyone with environments OMITTED: the stored
        // allowlist is preserved exactly.
        stamp = await PutFlagAsync(stamp, lifecycle: 3, defaultEnabled: true,
            killSwitch: false, reason: "printing for everyone");
        Assert.True(await EvaluatedPrintingAsync());
        (writeStatus, writeBody) = await PutSettingsAsync(branchId);
        Assert.True(writeStatus == HttpStatusCode.OK,
            $"settings write after release: {(int)writeStatus} {writeBody}");

        // Emergency stop engage, environments omitted.
        stamp = await PutFlagAsync(stamp, lifecycle: 3, defaultEnabled: true,
            killSwitch: true, reason: "receipts garbled");
        Assert.False(await EvaluatedPrintingAsync());
        (writeStatus, writeBody) = await PutSettingsAsync(branchId);
        Assert.Equal(HttpStatusCode.Forbidden, writeStatus);
        Assert.Contains("printing.feature_disabled", writeBody, StringComparison.Ordinal);
        (readStatus, _) = await _fx.SendAsync(HttpMethod.Get,
            $"/printing/branches/{branchId}/settings", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, readStatus);
        // Unknown order still answers the service not-found, not the
        // flag refusal (existence/permission legs run first).
        var (docStatus, docBody) = await _fx.SendAsync(HttpMethod.Get,
            $"/printing/orders/{Guid.NewGuid()}/receipt-document", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.NotFound, docStatus);
        Assert.Contains("printing.not_found", docBody, StringComparison.Ordinal);

        // Release the stop, environments omitted: prior audience and
        // the settings write return in the same process.
        await PutFlagAsync(stamp, lifecycle: 3, defaultEnabled: true,
            killSwitch: false, reason: "printer fixed");
        Assert.True(await EvaluatedPrintingAsync());
        (writeStatus, writeBody) = await PutSettingsAsync(branchId);
        Assert.True(writeStatus == HttpStatusCode.OK,
            $"settings write after stop release: {(int)writeStatus} {writeBody}");

        // The stored allowlist survived every omitted-environments
        // update exactly.
        var (getStatus, getBody) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/feature-flags/printing.enabled", _platformToken);
        Assert.True(getStatus == HttpStatusCode.OK, $"get flag: {(int)getStatus} {getBody}");
        using var flag = JsonDocument.Parse(getBody);
        Assert.Equal(
            new[] { "Development", "Staging", "Production" },
            flag.RootElement.GetProperty("environments").EnumerateArray()
                .Select(x => x.GetString()).ToArray());
        Assert.False(flag.RootElement.GetProperty("killSwitch").GetBoolean());
    }

    private async Task<string> PutFlagAsync(string stamp, int lifecycle,
        bool defaultEnabled, bool killSwitch, string reason)
    {
        // No environments field at all: preserve the stored list.
        var (status, body) = await _fx.SendAsync(HttpMethod.Put,
            "/platform/feature-flags/printing.enabled", _platformToken, new
            {
                lifecycle,
                defaultEnabled,
                killSwitch,
                reason,
                concurrencyStamp = stamp,
            });
        Assert.True(status == HttpStatusCode.OK,
            $"PUT flag (killSwitch={killSwitch}): {(int)status} {body}");
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(
            new[] { "Development", "Staging", "Production" },
            doc.RootElement.GetProperty("environments").EnumerateArray()
                .Select(x => x.GetString()).ToArray());
        return doc.RootElement.GetProperty("concurrencyStamp").GetString()!;
    }

    private async Task<bool> EvaluatedPrintingAsync()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/feature-flags/evaluated", _fx.TenantAToken);
        Assert.True(status == HttpStatusCode.OK, $"evaluated: {(int)status} {body}");
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(_fx.PublicTenantId, doc.RootElement.GetProperty("tenantId").GetGuid());
        var flags = doc.RootElement.GetProperty("flags");
        return flags.TryGetProperty("printing.enabled", out var value)
            && value.ValueKind == JsonValueKind.True;
    }

    private Task<(HttpStatusCode Status, string Body)> PutSettingsAsync(Guid branchId)
        => _fx.SendAsync(HttpMethod.Put, $"/printing/branches/{branchId}/settings",
            _fx.TenantAToken, new
            {
                receiptPrintingEnabled = true,
                kitchenPrintingEnabled = true,
                showLogoOnReceipt = true,
                receiptFooterText = "Visit again soon!",
            });

    private async Task<Guid> MainBranchIdAsync()
    {
        using var scope = _fx.Host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
        return await store.Branches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == _fx.PublicTenantId)
            .Select(x => x.Id)
            .SingleAsync();
    }

    private async Task<string> LoginPlatformAdminAsync()
    {
        // MFA is optional in Development posture (D-145): email +
        // password alone signs in. If the host requires enrollment,
        // enroll first (the PlanLifecycleHttpTests pattern).
        var (status, body) = await _fx.SendAsync(HttpMethod.Post,
            "/platform/auth/login", null, Credentials());
        if (status != HttpStatusCode.OK)
        {
            (status, body) = await _fx.SendAsync(HttpMethod.Post,
                "/platform/auth/mfa/setup", null, Credentials());
            Assert.True(status == HttpStatusCode.OK, $"mfa setup: {(int)status} {body}");
            string enrollmentUri;
            using (var doc = JsonDocument.Parse(body))
                enrollmentUri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
            var secret = Regex.Match(enrollmentUri, "[?&]secret=([^&]+)").Groups[1].Value;
            (status, body) = await _fx.SendAsync(HttpMethod.Post,
                "/platform/auth/mfa/confirm", null,
                Credentials(Totp.ComputeCode(secret, stepOffset: 0)));
            Assert.True(status == HttpStatusCode.OK, $"mfa confirm: {(int)status} {body}");
            (status, body) = await _fx.SendAsync(HttpMethod.Post,
                "/platform/auth/login", null,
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
