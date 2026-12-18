using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Persistence;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// D-127 (B-17/B-19/B-20) over real HTTP: the platform support surface.
/// This class boots its OWN host (its own WebHttpFixture instance), so its
/// platform administrator enrolls TOTP exactly once, here — the shared
/// collection fixture's admin enrollment belongs to WebHttpSurfaceTests.
///
/// Pins: the platform token reads the composed tenant detail, the store
/// and the orders list; operations health counts seeded stuck outbox rows
/// (and leaks no payload); tenant tokens are refused on every support
/// route; NO mutation route exists on the support surface (POST/PUT/
/// DELETE answer 404/405); anonymous is refused; the tenant orders export
/// answers CSV under the tenant token only; and the B-18 tenant
/// subscription audit/history routes answer under the tenant token.
/// </summary>
public sealed class PlatformSupportHttpTests : IAsyncLifetime
{
    private readonly WebHttpFixture _fx = new();
    private string _platformToken = string.Empty;

    public async Task InitializeAsync()
    {
        await _fx.InitializeAsync();
        _platformToken = await EnrollAndLoginPlatformAdminAsync();
    }

    public async Task DisposeAsync() => await _fx.DisposeAsync();

    [Fact]
    public async Task Platform_token_reads_the_composed_tenant_detail()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/tenants/{_fx.PublicTenantId}", _platformToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(_fx.PublicTenantId, doc.RootElement.GetProperty("tenant").GetProperty("id").GetGuid());
        Assert.Equal(WebHttpSeed.PublicSlug,
            doc.RootElement.GetProperty("store").GetProperty("slug").GetString());
    }

    [Fact]
    public async Task Platform_token_reads_the_tenant_store_and_orders()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/tenants/{_fx.PublicTenantId}/store", _platformToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(_fx.PublicStoreId, doc.RootElement.GetProperty("storeId").GetGuid());

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/platform/tenants/{_fx.PublicTenantId}/orders", _platformToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Operations_health_counts_stuck_outbox_rows_without_payloads()
    {
        const string payloadMarker = "bfix-r5-secret-payload-marker";
        // NextAttemptAt is a day out: the rows are genuinely stuck (pending /
        // dead-lettered) but the host's own publisher loops cannot claim and
        // deliver them between the seed and the read, which would race the
        // counts.
        var nextAttempt = DateTime.UtcNow.AddDays(1);
        using (var scope = _fx.Host.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            identity.OutboxMessages.Add(new IdentityOutboxMessage
            {
                EventId = Guid.NewGuid(), EventType = "test.stuck", SchemaVersion = 1,
                PayloadJson = payloadMarker, OccurredAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
                Status = IdentityOutboxStatus.Pending, NextAttemptAt = nextAttempt
            });
            identity.OutboxMessages.Add(new IdentityOutboxMessage
            {
                EventId = Guid.NewGuid(), EventType = "test.dead", SchemaVersion = 1,
                PayloadJson = payloadMarker, OccurredAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
                Status = IdentityOutboxStatus.DeadLettered, NextAttemptAt = nextAttempt
            });
            await identity.SaveChangesAsync();

            var tenant = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
            tenant.OutboxMessages.Add(new TenantOutboxMessage
            {
                EventId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Sequence = 1,
                EventType = "test.stuck", SchemaVersion = 1,
                PayloadJson = payloadMarker, OccurredAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
                Status = TenantOutboxStatus.Pending, NextAttemptAt = nextAttempt
            });
            await tenant.SaveChangesAsync();
        }

        var (status, body) = await _fx.SendAsync(HttpMethod.Get, "/platform/operations/health", _platformToken);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(payloadMarker, body);
        using var doc = JsonDocument.Parse(body);
        var outboxes = doc.RootElement.GetProperty("outboxes");
        var identityBox = outboxes.EnumerateArray().Single(x => x.GetProperty("module").GetString() == "identity");
        Assert.True(identityBox.GetProperty("pendingCount").GetInt32() >= 1);
        Assert.True(identityBox.GetProperty("failedCount").GetInt32() >= 1);
        var tenantBox = outboxes.EnumerateArray().Single(x => x.GetProperty("module").GetString() == "tenant");
        Assert.True(tenantBox.GetProperty("pendingCount").GetInt32() >= 1);
        // CTO-06: the durable identity email queue reports depth/dead-letter
        // counts on the same surface (counts only, never recipient/content).
        var emailBox = outboxes.EnumerateArray().Single(x => x.GetProperty("module").GetString() == "identity-email");
        Assert.True(emailBox.GetProperty("pendingCount").GetInt32() >= 0);
        Assert.True(emailBox.GetProperty("failedCount").GetInt32() >= 0);
        // The lifecycle leg is present (values may be null until the first
        // sweep completes in this process — the shape is the pin).
        Assert.True(doc.RootElement.TryGetProperty("subscriptionLifecycle", out _));
    }

    [Fact]
    public async Task Tenant_tokens_are_refused_on_every_support_route()
    {
        foreach (var url in new[]
        {
            $"/platform/tenants/{_fx.PublicTenantId}",
            $"/platform/tenants/{_fx.PublicTenantId}/store",
            $"/platform/tenants/{_fx.PublicTenantId}/orders",
            "/platform/operations/health"
        })
        {
            var (status, _) = await _fx.SendAsync(HttpMethod.Get, url, _fx.TenantAToken);
            Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                $"{url} answered {(int)status} to a tenant token");
        }
    }

    [Fact]
    public async Task Support_surface_has_no_mutation_routes()
    {
        foreach (var (method, url) in new[]
        {
            (HttpMethod.Post, $"/platform/tenants/{_fx.PublicTenantId}/orders"),
            (HttpMethod.Put, $"/platform/tenants/{_fx.PublicTenantId}/store"),
            (HttpMethod.Delete, $"/platform/tenants/{_fx.PublicTenantId}/orders/{Guid.NewGuid()}"),
            (HttpMethod.Post, "/platform/operations/health")
        })
        {
            var (status, _) = await _fx.SendAsync(method, url, _platformToken, new { });
            Assert.True(status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
                $"{method} {url} answered {(int)status} — a mutation route exists on the read-only support surface");
        }
    }

    [Fact]
    public async Task Anonymous_is_refused_on_the_support_surface()
    {
        var (status, _) = await _fx.SendAsync(HttpMethod.Get, $"/platform/tenants/{_fx.PublicTenantId}", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        (status, _) = await _fx.SendAsync(HttpMethod.Get, "/platform/operations/health", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Tenant_orders_export_answers_csv_under_the_tenant_token_only()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Get, "/orders/export.csv", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("OrderNumber", body);

        (status, _) = await _fx.SendAsync(HttpMethod.Get, "/orders/export.csv", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Tenant_subscription_audit_and_history_answer_under_the_tenant_token()
    {
        foreach (var url in new[] { "/subscription/audit", "/subscription/history" })
        {
            var (status, body) = await _fx.SendAsync(HttpMethod.Get, url, _fx.TenantAToken);
            Assert.Equal(HttpStatusCode.OK, status);
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.TryGetProperty("items", out _), $"{url} did not answer a page: {body}");

            (status, _) = await _fx.SendAsync(HttpMethod.Get, url, null);
            Assert.Equal(HttpStatusCode.Unauthorized, status);
        }
    }

    // -----------------------------------------------------------------------

    private async Task<string> EnrollAndLoginPlatformAdminAsync()
    {
        // Audit A-04: password alone no longer begins MFA enrollment — setup
        // requires an authenticated platform session for the same admin.
        // MFA is optional in Development posture (D-145), so email+password
        // login first, then setup carrying that platform token.
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            PlatformCredentials());
        Assert.Equal(HttpStatusCode.OK, status);
        string sessionToken;
        using (var doc = JsonDocument.Parse(body))
            sessionToken = doc.RootElement.GetProperty("accessToken").GetString()!;

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/setup", sessionToken,
            PlatformCredentials());
        Assert.Equal(HttpStatusCode.OK, status);
        string enrollmentUri;
        using (var doc = JsonDocument.Parse(body))
            enrollmentUri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
        var secret = Regex.Match(enrollmentUri, "[?&]secret=([^&]+)").Groups[1].Value;
        Assert.False(string.IsNullOrWhiteSpace(secret), $"Enrollment URI carried no secret: {enrollmentUri}");

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/confirm", null,
            PlatformCredentials(Totp.ComputeCode(secret, stepOffset: 0)));
        Assert.Equal(HttpStatusCode.OK, status);

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            PlatformCredentials(Totp.ComputeCode(secret, stepOffset: 1)));
        Assert.Equal(HttpStatusCode.OK, status);
        using var login = JsonDocument.Parse(body);
        var token = login.RootElement.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token), $"Platform login returned no token: {body}");
        return token!;
    }

    private static object PlatformCredentials(string? code = null)
    {
        var credential = WebHttpSeed.PlatformAdminPassword;
        return code is null
            ? new { email = WebHttpSeed.PlatformAdminEmail, password = credential }
            : new { email = WebHttpSeed.PlatformAdminEmail, password = credential, code };
    }
}
