using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// BILL-11 P1-1 least-privilege permission shaping over real
/// HTTP (closes the reviewer-noted HTTP either-key gap):
/// overview/attention are platform.subscriptions.manage only —
/// a commission-only platform operator is 403 on both and never
/// reads subscription aggregates — while the commission queue
/// counts read with EITHER money key from
/// GET /platform/subscriptions/commission/queue-counts
/// ({ openExceptions, pendingFinalStatements }). Single-key
/// staff are created through the real platform staff journey
/// (role with one key → staff → verify → change password →
/// platform login, the PlatformStaffHttpTests precedent); the
/// platform administrator holds both keys. Count VALUES on a
/// seeded queue (incl. BILL-11 P2-1 true counts for
/// subscriptions-only) are proven at service level in
/// CommissionTenantTests; here the endpoint
/// filters, the wire shape, and cross-surface equality for the
/// both-keys admin are the HTTP facts.
/// </summary>
public sealed class CommissionQueueCountsHttpTests : IAsyncLifetime
{
    private readonly WebHttpFixture _fx = new();
    private string _adminToken = string.Empty;

    public async Task InitializeAsync()
    {
        await _fx.InitializeAsync();
        _adminToken = await LoginPlatformAdminAsync();
    }

    public async Task DisposeAsync() => await _fx.DisposeAsync();

    [Fact]
    public async Task OverviewAttention_SubsOnly_QueueCountsEitherKey()
    {
        var commissionOnly = await CreateSingleKeyStaffTokenAsync(
            "Commission Operator", "platform.commission.manage",
            "webhttp.commission.only@example.com", "03002221001");
        var subsOnly = await CreateSingleKeyStaffTokenAsync(
            "Subscriptions Operator", "platform.subscriptions.manage",
            "webhttp.subs.only@example.com", "03002221002");

        // Commission-only: no subscription aggregates, queue
        // counts readable.
        foreach (var url in new[]
        {
            "/platform/subscriptions/overview",
            "/platform/subscriptions/attention",
        })
        {
            var (status, body) = await _fx.SendAsync(
                HttpMethod.Get, url, commissionOnly);
            Assert.True(status == HttpStatusCode.Forbidden,
                $"{url} answered {(int)status} to commission-only: {body}");
        }
        var commissionCounts = await QueueCountsAsync(commissionOnly);

        // Subscriptions-only: aggregates readable with TRUE
        // commission count fields (P2-1; this seed's queue is
        // empty, so the true values are 0 and must equal the
        // queue-counts read below), queue counts readable.
        var (overviewStatus, overviewBody) = await _fx.SendAsync(
            HttpMethod.Get, "/platform/subscriptions/overview", subsOnly);
        Assert.True(overviewStatus == HttpStatusCode.OK,
            $"subs-only overview: {(int)overviewStatus} {overviewBody}");
        using (var doc = JsonDocument.Parse(overviewBody))
        {
            Assert.Equal(0, doc.RootElement
                .GetProperty("openCommissionExceptions").GetInt32());
            Assert.Equal(0, doc.RootElement
                .GetProperty("pendingCommissionFinalStatements").GetInt32());
        }
        var (attentionStatus, attentionBody) = await _fx.SendAsync(
            HttpMethod.Get, "/platform/subscriptions/attention", subsOnly);
        Assert.True(attentionStatus == HttpStatusCode.OK,
            $"subs-only attention: {(int)attentionStatus} {attentionBody}");
        using (var doc = JsonDocument.Parse(attentionBody))
        {
            Assert.Equal(0, doc.RootElement
                .GetProperty("openCommissionExceptions").GetInt32());
            Assert.Equal(0, doc.RootElement
                .GetProperty("pendingCommissionFinalStatements").GetInt32());
            Assert.Equal(0, doc.RootElement
                .GetProperty("overdueCommissionDues").GetInt32());
        }
        var subsCounts = await QueueCountsAsync(subsOnly);

        // Both keys (platform admin): queue-counts equals the
        // overview count fields on the same seed, and each
        // single-key read agrees with it.
        var (adminStatus, adminBody) = await _fx.SendAsync(
            HttpMethod.Get, "/platform/subscriptions/overview", _adminToken);
        Assert.True(adminStatus == HttpStatusCode.OK,
            $"admin overview: {(int)adminStatus} {adminBody}");
        var adminCounts = await QueueCountsAsync(_adminToken);
        using (var doc = JsonDocument.Parse(adminBody))
        {
            Assert.Equal(adminCounts.OpenExceptions, doc.RootElement
                .GetProperty("openCommissionExceptions").GetInt32());
            Assert.Equal(adminCounts.PendingFinalStatements,
                doc.RootElement
                    .GetProperty("pendingCommissionFinalStatements")
                    .GetInt32());
        }
        Assert.Equal(adminCounts, commissionCounts);
        Assert.Equal(adminCounts, subsCounts);

        // Neither surface opens to a tenant token or anonymous.
        foreach (var token in new string?[] { _fx.TenantAToken, null })
        {
            var (status, _) = await _fx.SendAsync(HttpMethod.Get,
                "/platform/subscriptions/commission/queue-counts", token);
            Assert.True(status is HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden,
                $"queue-counts answered {(int)status} to a non-platform token");
        }
    }

    private async Task<(int OpenExceptions, int PendingFinalStatements)>
        QueueCountsAsync(string token)
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/subscriptions/commission/queue-counts", token);
        Assert.True(status == HttpStatusCode.OK,
            $"queue-counts: {(int)status} {body}");
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.GetProperty("openExceptions").GetInt32(),
            doc.RootElement.GetProperty("pendingFinalStatements").GetInt32());
    }

    /// <summary>Real staff journey with a one-permission role:
    /// create role + staff as admin, verify the emailed token,
    /// change the one-time password, platform-login.</summary>
    private async Task<string> CreateSingleKeyStaffTokenAsync(
        string roleName, string permission, string email, string mobile)
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Post,
            "/platform/access/roles", _adminToken,
            new { name = roleName, description = (string?)null,
                permissions = new[] { permission } });
        Assert.True(status == HttpStatusCode.Created,
            $"create role {roleName}: {(int)status} {body}");
        Guid roleId;
        using (var doc = JsonDocument.Parse(body))
            roleId = doc.RootElement.GetProperty("id").GetGuid();

        const string initialPassword = "WebHttp!Queue-2026";
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            "/platform/staff", _adminToken, new
            {
                email, mobile, displayName = roleName,
                password = initialPassword, roleIds = new[] { roleId }
            });
        Assert.True(status == HttpStatusCode.Created,
            $"create staff {email}: {(int)status} {body}");

        var inbox = _fx.Host.Services.GetRequiredService<DevEmailInbox>();
        string? verifyToken = null;
        for (var attempt = 0; attempt < 300 && verifyToken is null; attempt++)
        {
            verifyToken = inbox.Get(email);
            if (verifyToken is null) await Task.Delay(100);
        }
        Assert.False(string.IsNullOrWhiteSpace(verifyToken),
            $"No verification token reached the DevEmailInbox for {email}.");
        (status, _) = await _fx.SendAsync(HttpMethod.Post,
            "/identity/auth/verify-email", null,
            new { token = verifyToken });
        Assert.Equal(HttpStatusCode.NoContent, status);

        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            "/identity/auth/login", null,
            new { email, password = initialPassword });
        Assert.Equal(HttpStatusCode.OK, status);
        string restrictedToken;
        using (var doc = JsonDocument.Parse(body))
            restrictedToken = doc.RootElement
                .GetProperty("accessToken").GetString()!;
        const string newPassword = "WebHttp!Queue-New-2026";
        (status, _) = await _fx.SendAsync(HttpMethod.Post,
            "/identity/auth/change-password", restrictedToken,
            new { currentPassword = initialPassword, newPassword });
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.NoContent,
            $"change-password answered {(int)status}");

        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            "/platform/auth/login", null,
            new { email, password = newPassword });
        Assert.True(status == HttpStatusCode.OK,
            $"platform login {email}: {(int)status} {body}");
        using var login = JsonDocument.Parse(body);
        return login.RootElement.GetProperty("accessToken").GetString()!;
    }

    private async Task<string> LoginPlatformAdminAsync()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Post,
            "/platform/auth/login", null, Credentials());
        if (status != HttpStatusCode.OK)
        {
            (status, body) = await _fx.SendAsync(HttpMethod.Post,
                "/platform/auth/mfa/setup", null, Credentials());
            Assert.True(status == HttpStatusCode.OK,
                $"mfa setup: {(int)status} {body}");
            string enrollmentUri;
            using (var doc = JsonDocument.Parse(body))
                enrollmentUri = doc.RootElement
                    .GetProperty("enrollmentUri").GetString()!;
            var secret = Regex.Match(enrollmentUri, "[?&]secret=([^&]+)")
                .Groups[1].Value;
            (status, body) = await _fx.SendAsync(HttpMethod.Post,
                "/platform/auth/mfa/confirm", null,
                Credentials(Totp.ComputeCode(secret, stepOffset: 0)));
            Assert.True(status == HttpStatusCode.OK,
                $"mfa confirm: {(int)status} {body}");
            (status, body) = await _fx.SendAsync(HttpMethod.Post,
                "/platform/auth/login", null,
                Credentials(Totp.ComputeCode(secret, stepOffset: 1)));
        }
        Assert.True(status == HttpStatusCode.OK,
            $"platform login: {(int)status} {body}");
        using var login = JsonDocument.Parse(body);
        return login.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static object Credentials(string? code = null) => code is null
        ? new { email = WebHttpSeed.PlatformAdminEmail,
            password = WebHttpSeed.PlatformAdminPassword }
        : new { email = WebHttpSeed.PlatformAdminEmail,
            password = WebHttpSeed.PlatformAdminPassword, code };
}
