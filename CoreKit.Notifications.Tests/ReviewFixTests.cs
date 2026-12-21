using CoreKit.Access.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Domain;
using CoreKit.Notifications.Push;
using CoreKit.Notifications.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Notifications.Tests;

/// <summary>
/// Independent-review fix cycle regressions: suspended-tenant
/// billing/security path, CodFailed cross-scope union, per-delivery
/// deep links, test-alert retry, dedupe-key scope contract, cursor
/// ordering, and shared-device deregister semantics. The harness
/// fakes model the real legs distinctly (ordinary membership/access
/// reads are Active-only; allowing-suspended reads answer for a
/// Suspended tenant), so calling the wrong leg fails here; the real
/// readers themselves are covered in their own suites.
/// </summary>
public sealed class ReviewFixTests
{
    private static PushSourceEventDto OrderEvent(NotificationsHarness h, string kind,
        DateTime? created = null, Guid? sourceId = null)
        => new("orders", sourceId ?? Guid.NewGuid(), h.TenantId,
            h.BranchId, "Main Branch", kind,
            Guid.NewGuid(), "A-101", created ?? h.Time.Now.UtcDateTime);

    private static PushSourceEventDto BillingEvent(NotificationsHarness h, string kind)
        => new("subscription", Guid.NewGuid(), h.TenantId, null, null, kind,
            null, null, h.Time.Now.UtcDateTime);

    private static async Task SeedCursorAsync(NotificationsHarness h)
    {
        foreach (var source in new[] { "orders", "subscription" })
            h.Db.Cursors.Add(new PushSourceCursor
            {
                Source = source,
                LastCreatedAtUtc = h.Time.Now.UtcDateTime.AddDays(-1),
                LastId = Guid.Empty,
                UpdatedAtUtc = h.Time.Now.UtcDateTime,
            });
        await h.Db.SaveChangesAsync();
    }

    private static async Task<List<PushDelivery>> DeliveriesAsync(NotificationsHarness h)
        => await h.Db.Deliveries.IgnoreQueryFilters().AsNoTracking().ToListAsync();

    // -----------------------------------------------------------------
    // P1-2: suspended tenant
    // -----------------------------------------------------------------

    [Fact]
    public async Task Suspended_tenant_billing_and_security_send_orders_do_not()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        await h.RegisterAsync(h.CashierId, "fid-cashier");
        h.SetTenantStatus("Suspended");

        h.Sources.Add(BillingEvent(h, "SubscriptionSuspended"));
        h.Sources.Add(OrderEvent(h, "NewOrder"));
        var service = h.Service();
        await service.FanOutScanAsync();
        await service.RaiseAsync("tenant", h.TenantId, "PasswordResetCompleted",
            h.OwnerId, $"sec:{h.TenantId:N}:{h.OwnerId:N}:suspended");
        await service.DispatchPendingAsync();

        // Billing (owner, subscription.view) + security (owner) sent;
        // no order delivery was even created while suspended.
        Assert.Equal(2, h.Sender.Sent.Count);
        Assert.Contains(h.Sender.Sent, s => s.Kind == "SubscriptionSuspended");
        Assert.Contains(h.Sender.Sent, s => s.Kind == "PasswordResetCompleted");
        Assert.DoesNotContain(await DeliveriesAsync(h),
            d => d.UserId == h.CashierId);
    }

    [Fact]
    public async Task Order_delivery_queued_before_suspension_suppresses_permission_revoked()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.CashierId, "fid-cashier");
        h.Sources.Add(OrderEvent(h, "NewOrder"));
        var service = h.Service();
        await service.FanOutScanAsync();
        Assert.Single(await DeliveriesAsync(h));

        h.SetTenantStatus("Suspended");
        await service.DispatchPendingAsync();
        Assert.Empty(h.Sender.Sent);
        var delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(DeliveryStatuses.Suppressed, delivery.Status);
        Assert.Equal(SuppressionReasons.PermissionRevoked, delivery.SuppressionReason);
    }

    [Fact]
    public async Task Suspended_tenant_member_registers_status_preferences_and_tests()
    {
        using var h = new NotificationsHarness();
        h.SetTenantStatus("Suspended");

        // Register + status while suspended.
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Http.ActorId = h.OwnerId;
        var status = await h.Service().GetPushStatusAsync(new PushStatusRequest("fid-owner"));
        Assert.True(status.IsSuccess, status.Failure?.Message);
        Assert.True(status.Value!.ThisDeviceRegistered);
        // Billing + security toggles only; orders returns on reactivation.
        Assert.Equal(new[] { "billing", "security" }, status.Value.EligibleCategories);

        // Preferences: billing settable, orders not eligible now.
        var billingOff = await h.Service().UpdatePreferenceAsync(
            new UpdatePreferenceRequest("billing", false));
        Assert.True(billingOff.IsSuccess, billingOff.Failure?.Message);
        var ordersOff = await h.Service().UpdatePreferenceAsync(
            new UpdatePreferenceRequest("orders", false));
        Assert.False(ordersOff.IsSuccess);

        // Test alert sends (entitlement leg answers for the lapsed
        // episode; preference-off above does not suppress the test).
        var test = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
        Assert.Equal("accepted", test.Value!.Status);
        Assert.Single(h.Sender.Sent);
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Archived")]
    public async Task Pending_and_archived_tenants_deny_everything(string tenantStatus)
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.SetTenantStatus(tenantStatus);

        h.Http.ActorId = h.OwnerId;
        var register = await h.Service().RegisterDeviceAsync(
            new RegisterDeviceRequest("fid-new", "fid"));
        Assert.False(register.IsSuccess);
        var status = await h.Service().GetPushStatusAsync(new PushStatusRequest());
        Assert.False(status.IsSuccess);

        h.Sources.Add(BillingEvent(h, "PaymentDue"));
        var service = h.Service();
        await service.FanOutScanAsync();
        await service.RaiseAsync("tenant", h.TenantId, "PasswordResetCompleted",
            h.OwnerId, $"sec:{h.TenantId:N}:{h.OwnerId:N}:closed");
        await service.DispatchPendingAsync();
        Assert.Empty(h.Sender.Sent);
        Assert.Empty(await DeliveriesAsync(h));
    }

    // -----------------------------------------------------------------
    // P2: CodFailed union across scopes
    // -----------------------------------------------------------------

    [Theory]
    [InlineData(true)]   // orders.view tenant-wide, payments.confirm branch-only
    [InlineData(false)]  // payments.confirm tenant-wide, orders.view branch-only
    public async Task CodFailed_matches_on_union_of_tenant_and_branch_permissions(
        bool ordersTenantWide)
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        var userId = Guid.NewGuid();
        h.Members.Add(h.TenantId, userId);
        h.Access.GrantTenant(h.TenantId, userId,
            ordersTenantWide ? "orders.view" : "payments.confirm");
        h.Access.GrantBranch(h.BranchId, userId,
            ordersTenantWide ? "payments.confirm" : "orders.view");
        await h.RegisterAsync(userId, "fid-union");

        h.Sources.Add(OrderEvent(h, "CodFailed"));
        var service = h.Service();
        await service.FanOutScanAsync();
        var delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(userId, delivery.UserId);

        // The send-time recheck agrees (no permission_revoked).
        await service.DispatchPendingAsync();
        Assert.Single(h.Sender.Sent);
        Assert.Equal(DeliveryStatuses.Accepted,
            (await DeliveriesAsync(h)).Single().Status);
    }

    // -----------------------------------------------------------------
    // P2: per-delivery deep links
    // -----------------------------------------------------------------

    [Fact]
    public async Task Kitchen_only_recipient_gets_kitchen_deep_link_others_order_page()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.KitchenId, "fid-kitchen");
        await h.RegisterAsync(h.CashierId, "fid-cashier");
        var orderEvent = OrderEvent(h, "NewOrder");
        h.Sources.Add(orderEvent);
        var service = h.Service();
        await service.FanOutScanAsync();
        await service.DispatchPendingAsync();

        Assert.Equal(2, h.Sender.Sent.Count);
        Assert.Contains(h.Sender.Sent, s => s.DeepLinkPath == "/app/kitchen");
        Assert.Contains(h.Sender.Sent,
            s => s.DeepLinkPath == $"/app/orders/{orderEvent.OrderId}");
    }

    [Fact]
    public async Task Platform_test_and_platform_security_link_to_platform_route()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.PlatformUserId, "fid-platform", platform: true);
        h.Http.ActorId = h.PlatformUserId;
        var test = await h.Service().SendPlatformTestAsync(
            new TestDeviceRequest("fid-platform"));
        Assert.Equal("accepted", test.Value!.Status);
        Assert.Equal("/platform", h.Sender.Sent.Single().DeepLinkPath);

        // Tenant security kind raised for a platform account holder:
        // the binding is platform, so the link is the platform route,
        // never /app/settings.
        var service = h.Service();
        await service.RaiseAsync("platform", null, "PasswordResetCompleted",
            h.PlatformUserId,
            $"sec:{AccessScope.PlatformId:N}:{h.PlatformUserId:N}:platform");
        await service.DispatchPendingAsync();
        Assert.Equal(2, h.Sender.Sent.Count);
        Assert.All(h.Sender.Sent, s => Assert.Equal("/platform", s.DeepLinkPath));
    }

    // -----------------------------------------------------------------
    // P2: test-alert retry is not preference-suppressed
    // -----------------------------------------------------------------

    [Fact]
    public async Task Test_alert_retry_ignores_preference_off()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Http.ActorId = h.OwnerId;
        await h.Service().UpdatePreferenceAsync(
            new UpdatePreferenceRequest("orders", false));

        h.Sender.Results.Enqueue(new PushSendResult(
            PushSendOutcome.RetryLater, ErrorKind: "UNAVAILABLE"));
        var test = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
        Assert.Equal("suppressed", test.Value!.Status);
        Assert.Equal("provider_unavailable", test.Value.Reason);
        var delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(DeliveryStatuses.RetryScheduled, delivery.Status);

        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.Service().DispatchPendingAsync();
        Assert.Equal(2, h.Sender.Sent.Count);
        delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(DeliveryStatuses.Accepted, delivery.Status);
    }

    // -----------------------------------------------------------------
    // P2: dedupe key must name tenant/subject
    // -----------------------------------------------------------------

    [Fact]
    public async Task Raise_with_unscoped_dedupe_key_is_refused()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        var service = h.Service();

        // No tenant/subject in key: refused, nothing stored.
        await service.RaiseAsync("tenant", h.TenantId, "PasswordResetCompleted",
            h.OwnerId, "sec-1");
        // Tenant named, subject missing: refused.
        await service.RaiseAsync("tenant", h.TenantId, "PasswordResetCompleted",
            h.OwnerId, $"sec:{h.TenantId:N}:1");
        // Another tenant's id does not name this scope: refused.
        await service.RaiseAsync("tenant", h.TenantId, "PasswordResetCompleted",
            h.OwnerId, $"sec:{h.OtherTenantId:N}:{h.OwnerId:N}:1");
        Assert.Empty(await h.Db.Events.IgnoreQueryFilters().ToListAsync());

        // Properly scoped key raises once; repeat dedupes.
        var key = $"sec:{h.TenantId:N}:{h.OwnerId:N}:1";
        await service.RaiseAsync("tenant", h.TenantId, "PasswordResetCompleted",
            h.OwnerId, key);
        await service.RaiseAsync("tenant", h.TenantId, "PasswordResetCompleted",
            h.OwnerId, key);
        Assert.Single(await h.Db.Events.IgnoreQueryFilters().ToListAsync());
        Assert.Single(await DeliveriesAsync(h));
    }

    // -----------------------------------------------------------------
    // P1-3: cursor ordering inside a same-timestamp cluster
    // -----------------------------------------------------------------

    [Fact]
    public async Task Same_timestamp_cluster_fans_out_every_row_exactly_once()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");

        // Same-timestamp cluster spanning the sign boundary of the
        // first Guid field: uuid ("N" ordinal) order puts
        // 0x80000000… AFTER 0x00000001…; the cursor must follow
        // that order exactly, once per row.
        var low = Guid.Parse("00000001-0000-0000-0000-000000000000");
        var high = Guid.Parse("80000000-0000-0000-0000-000000000000");
        // .NET 10 Guid.CompareTo happens to agree with N-ordinal
        // (unsigned field order); the cursor contract is pinned to
        // N-ordinal explicitly so it matches PostgreSQL uuid memcmp
        // by construction, not by runtime coincidence.
        Assert.True(string.CompareOrdinal(high.ToString("N"), low.ToString("N")) > 0);

        var at = h.Time.Now.UtcDateTime;
        // Seed the cursor at the low id, with the low row's ledger
        // event already present (the production state when a cursor
        // sits there — the overlap re-read absorbs it). The high row
        // is strictly after the cursor in uuid order and must fan
        // out exactly once.
        var cursor = await h.Db.Cursors.IgnoreQueryFilters()
            .SingleAsync(c => c.Source == "orders");
        cursor.LastCreatedAtUtc = at;
        cursor.LastId = low;
        h.Db.Events.Add(new NotificationEvent
        {
            Id = Guid.NewGuid(),
            Scope = NotificationScopes.Tenant,
            TenantId = h.TenantId,
            Source = "orders",
            SourceEventId = low,
            Kind = "NewOrder",
            Category = NotificationCategories.Orders,
            CreatedAtUtc = at,
            ExpiresAtUtc = at.AddHours(1),
        });
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();

        h.Sources.Add(OrderEvent(h, "NewOrder", created: at, sourceId: low));
        h.Sources.Add(OrderEvent(h, "NewOrder", created: at, sourceId: high));

        var service = h.Service();
        Assert.Equal(1, await service.FanOutScanAsync());
        var events = await h.Db.Events.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.Contains(events, e => e.SourceEventId == high);
        // Cursor advanced to the high id; a re-scan is a no-op.
        Assert.Equal(0, await service.FanOutScanAsync());
        Assert.Single(await DeliveriesAsync(h));
    }

    // -----------------------------------------------------------------
    // P1-1 wiring: eligibility reads the notifications leg
    // -----------------------------------------------------------------

    [Fact]
    public async Task Eligibility_uses_notifications_entitlement_leg()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Http.ActorId = h.OwnerId;
        var before = h.Entitlements.NotificationsLegCalls;
        var status = await h.Service().GetPushStatusAsync(new PushStatusRequest());
        Assert.True(status.Value!.Entitled);
        Assert.True(h.Entitlements.NotificationsLegCalls > before);
    }

    // -----------------------------------------------------------------
    // Shared-device deregister semantics (FE contract confirmation)
    // -----------------------------------------------------------------

    [Fact]
    public async Task Deregister_by_identifier_revokes_across_users_and_planes()
    {
        using var h = new NotificationsHarness();
        // A binds on the platform plane; B (tenant member, different
        // user) deregisters via the TENANT endpoint: succeeds and
        // revokes A's platform binding (shared-device F-02).
        await h.RegisterAsync(h.PlatformUserId, "shared-fid", platform: true);
        h.Http.ActorId = h.CashierId;
        var byTenantMember = await h.Service().DeregisterDeviceAsync(
            new DeregisterDeviceRequest("shared-fid"));
        Assert.True(byTenantMember.IsSuccess);
        var row = await h.Db.Devices.IgnoreQueryFilters().SingleAsync();
        Assert.NotNull(row.RevokedAtUtc);
        Assert.Equal("user_change", row.RevokeReason);

        // Reverse: A binds tenant plane; platform member deregisters
        // via the PLATFORM endpoint.
        await h.RegisterAsync(h.OwnerId, "shared-fid-2");
        h.Http.ActorId = h.PlatformUserId;
        var byPlatformMember = await h.Service().DeregisterPlatformDeviceAsync(
            new DeregisterDeviceRequest("shared-fid-2"));
        Assert.True(byPlatformMember.IsSuccess);
        row = await h.Db.Devices.IgnoreQueryFilters()
            .SingleAsync(x => x.Identifier == "shared-fid-2");
        Assert.NotNull(row.RevokedAtUtc);

        // The only constraint: the caller must be a member of the
        // plane whose endpoint they call. A non-member is refused
        // and the binding survives.
        await h.RegisterAsync(h.OwnerId, "shared-fid-3");
        h.Http.ActorId = h.OutsiderId;
        var byOutsider = await h.Service().DeregisterDeviceAsync(
            new DeregisterDeviceRequest("shared-fid-3"));
        Assert.False(byOutsider.IsSuccess);
        row = await h.Db.Devices.IgnoreQueryFilters()
            .SingleAsync(x => x.Identifier == "shared-fid-3");
        Assert.Null(row.RevokedAtUtc);
    }

}
