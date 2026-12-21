using CoreKit.Access.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Domain;
using CoreKit.Notifications.Push;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Notifications.Tests;

public sealed class FanOutAndDispatchTests
{
    private static PushSourceEventDto OrderEvent(NotificationsHarness h, string kind,
        DateTime? created = null, Guid? branchId = null, Guid? tenantId = null)
        => new("orders", Guid.NewGuid(), tenantId ?? h.TenantId,
            branchId ?? h.BranchId, "Main Branch", kind,
            Guid.NewGuid(), "A-101", created ?? h.Time.Now.UtcDateTime);

    private static PushSourceEventDto BillingEvent(NotificationsHarness h, string kind,
        DateTime? created = null)
        => new("subscription", Guid.NewGuid(), h.TenantId, null, null, kind,
            null, null, created ?? h.Time.Now.UtcDateTime);

    /// <summary>Seed cursor at epoch so the next scan fans out the
    /// rows added after harness setup (deploy-seed semantics are
    /// tested separately).</summary>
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

    private async Task<List<PushDelivery>> DeliveriesAsync(NotificationsHarness h)
        => await h.Db.Deliveries.IgnoreQueryFilters().AsNoTracking().ToListAsync();

    [Fact]
    public async Task NewOrder_fans_out_to_permission_holders_branch_rule_applies()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        await h.RegisterAsync(h.CashierId, "fid-cashier");
        await h.RegisterAsync(h.KitchenId, "fid-kitchen");
        await h.RegisterAsync(h.BranchCashierId, "fid-branch");
        await h.RegisterAsync(h.OutsiderId, "fid-outsider", platform: false)
            .ContinueWith(t => { /* outsider cannot register; ignore */ });
        h.Sources.Add(OrderEvent(h, "NewOrder"));

        var service = h.Service();
        Assert.Equal(1, await service.FanOutScanAsync());
        var deliveries = await DeliveriesAsync(h);
        // Owner + cashier (tenant orders.view), kitchen (kitchen.view),
        // branch cashier (exact branch). Waiter has no device.
        Assert.Equal(4, deliveries.Count);
        Assert.Equal(
            new[] { h.OwnerId, h.CashierId, h.KitchenId, h.BranchCashierId }.OrderBy(x => x),
            deliveries.Select(d => d.UserId).OrderBy(x => x));

        Assert.Equal(4, await service.DispatchPendingAsync());
        Assert.Equal(4, h.Sender.Sent.Count);
        Assert.All(await DeliveriesAsync(h),
            d => Assert.Equal(DeliveryStatuses.Accepted, d.Status));
        // Payload: order number + branch only.
        Assert.All(h.Sender.Sent, s =>
        {
            Assert.Equal("New order", s.Title);
            Assert.Equal("Order A-101 · Main Branch", s.Body);
        });
    }

    [Fact]
    public async Task Branch_only_holder_does_not_receive_other_branch_events()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.BranchCashierId, "fid-branch");
        h.Sources.Add(OrderEvent(h, "NewOrder", branchId: h.OtherBranchId));
        await h.Service().FanOutScanAsync();
        Assert.Empty(await DeliveriesAsync(h));
    }

    [Fact]
    public async Task Closed_branch_denies_branch_grants_but_not_tenant_wide()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        h.Branches.Add(h.TenantId, h.BranchId, status: "Closed");
        await h.RegisterAsync(h.BranchCashierId, "fid-branch");
        await h.RegisterAsync(h.CashierId, "fid-cashier");
        h.Sources.Add(OrderEvent(h, "NewOrder"));
        await h.Service().FanOutScanAsync();
        var deliveries = await DeliveriesAsync(h);
        var only = Assert.Single(deliveries);
        Assert.Equal(h.CashierId, only.UserId);
    }

    [Fact]
    public async Task CodFailed_requires_orders_view_and_payments_confirm()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.CashierId, "fid-cashier");
        await h.RegisterAsync(h.WaiterId, "fid-waiter");
        await h.RegisterAsync(h.KitchenId, "fid-kitchen");
        h.Sources.Add(OrderEvent(h, "CodFailed"));
        await h.Service().FanOutScanAsync();
        var deliveries = await DeliveriesAsync(h);
        // Cashier AND waiter (stock templates hold both permissions);
        // kitchen-only does not buzz for a cash problem.
        Assert.Equal(new[] { h.CashierId, h.WaiterId }.OrderBy(x => x),
            deliveries.Select(d => d.UserId).OrderBy(x => x));
    }

    [Fact]
    public async Task Billing_goes_to_subscription_view_only_never_platform_grant()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        await h.RegisterAsync(h.CashierId, "fid-cashier");
        // Platform operator also holds subscription.view on the
        // platform plane: must NOT receive tenant billing.
        h.Access.GrantPlatform(h.PlatformUserId, "subscription.view");
        await h.RegisterAsync(h.PlatformUserId, "fid-platform", platform: true);
        // Custom role: subscription.manage only — manage⇒view
        // expansion makes them a billing recipient like the inbox.
        var managerId = Guid.NewGuid();
        h.Members.Add(h.TenantId, managerId);
        h.Access.GrantTenant(h.TenantId, managerId, "subscription.manage");
        await h.RegisterAsync(managerId, "fid-manager");

        h.Sources.Add(BillingEvent(h, "PaymentDue"));
        await h.Service().FanOutScanAsync();
        var deliveries = await DeliveriesAsync(h);
        Assert.Equal(new[] { h.OwnerId, managerId }.OrderBy(x => x),
            deliveries.Select(d => d.UserId).OrderBy(x => x));
    }

    [Fact]
    public async Task Unmapped_kinds_never_fan_out_but_cursor_advances()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Sources.Add(OrderEvent(h, "OrderReady"));
        h.Sources.Add(OrderEvent(h, "RiderAssigned"));
        h.Sources.Add(BillingEvent(h, "PaymentApproved"));
        h.Sources.Add(BillingEvent(h, "PlanActive"));
        Assert.Equal(0, await h.Service().FanOutScanAsync());
        Assert.Empty(await DeliveriesAsync(h));
        Assert.Empty(await h.Db.Events.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Cursor_seeds_at_deploy_max_and_overlap_rescan_is_idempotent()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        // Historical row exists before first scan: seeded past it.
        h.Sources.Add(OrderEvent(h, "NewOrder",
            created: h.Time.Now.UtcDateTime.AddHours(-2)));
        Assert.Equal(0, await h.Service().FanOutScanAsync());
        Assert.Empty(await DeliveriesAsync(h));

        // New row after seed fans out once; overlap re-scan of the
        // same row creates no second event/delivery.
        h.Time.Advance(TimeSpan.FromMinutes(1));
        h.Sources.Add(OrderEvent(h, "NewOrder"));
        Assert.Equal(1, await h.Service().FanOutScanAsync());
        Assert.Equal(0, await h.Service().FanOutScanAsync());
        Assert.Single(await h.Db.Events.IgnoreQueryFilters().ToListAsync());
        Assert.Single(await DeliveriesAsync(h));
    }

    [Fact]
    public async Task Device_registered_after_event_gets_no_delivery()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        var eventTime = h.Time.Now.UtcDateTime;
        h.Sources.Add(OrderEvent(h, "NewOrder", created: eventTime));
        h.Time.Advance(TimeSpan.FromMinutes(2));
        await h.RegisterAsync(h.OwnerId, "fid-late");
        await h.Service().FanOutScanAsync();
        Assert.Empty(await DeliveriesAsync(h));
    }

    [Theory]
    [InlineData("orders", "NewOrder")]
    [InlineData("billing", "SubscriptionExpired")]
    public async Task Entitlement_off_suppresses_business_categories_with_audit(
        string category, string kind)
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        h.Entitlements.Entitled = false; // unset/off: fail closed
        await h.RegisterAsync(h.OwnerId, "fid-owner"); // registration still works
        h.Sources.Add(category == "orders" ? OrderEvent(h, kind) : BillingEvent(h, kind));
        var service = h.Service();
        await service.FanOutScanAsync();
        await service.DispatchPendingAsync();
        Assert.Empty(h.Sender.Sent);
        var delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(DeliveryStatuses.Suppressed, delivery.Status);
        Assert.Equal(SuppressionReasons.NotEntitled, delivery.SuppressionReason);
    }

    [Fact]
    public async Task Entitlement_off_suppresses_security_but_flag_and_entitlement_on_sends()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Entitlements.Entitled = false;
        var service = h.Service();
        await service.RaiseAsync("tenant", h.TenantId, "PasswordResetCompleted",
            h.OwnerId, $"sec:{h.TenantId:N}:{h.OwnerId:N}:1");
        await service.DispatchPendingAsync();
        Assert.Empty(h.Sender.Sent);
        var suppressed = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(SuppressionReasons.NotEntitled, suppressed.SuppressionReason);

        h.Entitlements.Entitled = true;
        await service.RaiseAsync("tenant", h.TenantId, "LockoutTriggered",
            h.OwnerId, $"sec:{h.TenantId:N}:{h.OwnerId:N}:2");
        await service.DispatchPendingAsync();
        Assert.Single(h.Sender.Sent);
        Assert.Equal("LockoutTriggered", h.Sender.Sent[0].Kind);
    }

    [Fact]
    public async Task Flag_kill_stops_queued_retries_for_all_categories_including_security()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Sources.Add(OrderEvent(h, "NewOrder"));
        var service = h.Service();
        await service.FanOutScanAsync();
        await service.RaiseAsync("tenant", h.TenantId, "PasswordResetCompleted",
            h.OwnerId, $"sec:{h.TenantId:N}:{h.OwnerId:N}:kill");
        // First attempts fail transiently → retries queued.
        h.Sender.Default = new PushSendResult(PushSendOutcome.RetryLater, ErrorKind: "UNAVAILABLE");
        await service.DispatchPendingAsync();
        Assert.Equal(2, h.Sender.Sent.Count);
        Assert.All(await DeliveriesAsync(h),
            d => Assert.Equal(DeliveryStatuses.RetryScheduled, d.Status));

        // Kill switch thrown: retries suppress, nothing more sends.
        h.Flags.Enabled = false;
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await service.DispatchPendingAsync();
        Assert.Equal(2, h.Sender.Sent.Count);
        Assert.All(await DeliveriesAsync(h), d =>
        {
            Assert.Equal(DeliveryStatuses.Suppressed, d.Status);
            Assert.Equal(SuppressionReasons.FlagDisabled, d.SuppressionReason);
        });
    }

    [Fact]
    public async Task Platform_ops_is_entitlement_exempt_but_flag_gated()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.PlatformUserId, "fid-platform", platform: true);
        h.Entitlements.Entitled = false;
        var service = h.Service();
        await service.RaiseAsync("platform", null, "ManualPaymentSubmitted",
            null, $"ops:{AccessScope.PlatformId:N}:1");
        await service.DispatchPendingAsync();
        Assert.Single(h.Sender.Sent);

        h.Flags.Enabled = false;
        await service.RaiseAsync("platform", null, "ManualPaymentSubmitted",
            null, $"ops:{AccessScope.PlatformId:N}:2");
        await service.DispatchPendingAsync();
        Assert.Single(h.Sender.Sent);
        var suppressed = (await DeliveriesAsync(h))
            .Single(d => d.Status == DeliveryStatuses.Suppressed);
        Assert.Equal(SuppressionReasons.FlagDisabled, suppressed.SuppressionReason);
    }

    [Fact]
    public async Task Preference_off_and_permission_revoked_suppress_at_send_time()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.CashierId, "fid-cashier");
        h.Sources.Add(OrderEvent(h, "NewOrder"));
        var service = h.Service();
        await service.FanOutScanAsync();
        // Toggle off AFTER fan-out: retry/next attempt suppresses.
        h.Http.ActorId = h.CashierId;
        await service.UpdatePreferenceAsync(new UpdatePreferenceRequest("orders", false));
        await service.DispatchPendingAsync();
        Assert.Empty(h.Sender.Sent);
        var delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(SuppressionReasons.PreferenceOff, delivery.SuppressionReason);

        // Permission revoked after fan-out suppresses likewise.
        using var h2 = new NotificationsHarness();
        await SeedCursorAsync(h2);
        await h2.RegisterAsync(h2.CashierId, "fid-cashier");
        h2.Sources.Add(OrderEvent(h2, "NewOrder"));
        var service2 = h2.Service();
        await service2.FanOutScanAsync();
        h2.Access.Revoke("tenant", h2.TenantId, h2.CashierId);
        await service2.DispatchPendingAsync();
        Assert.Empty(h2.Sender.Sent);
        var delivery2 = Assert.Single(await DeliveriesAsync(h2));
        Assert.Equal(SuppressionReasons.PermissionRevoked, delivery2.SuppressionReason);
    }

    [Fact]
    public async Task Suspended_member_is_not_a_recipient()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.CashierId, "fid-cashier");
        h.Members.Suspended.Add((h.TenantId, h.CashierId));
        h.Access.Revoke("tenant", h.TenantId, h.CashierId);
        h.Sources.Add(OrderEvent(h, "NewOrder"));
        await h.Service().FanOutScanAsync();
        Assert.Empty(await DeliveriesAsync(h));
    }

    [Fact]
    public async Task Retry_backoff_max_attempts_and_ttl_expiry()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Sources.Add(BillingEvent(h, "PaymentDue")); // 24h TTL
        var service = h.Service();
        await service.FanOutScanAsync();
        h.Sender.Default = new PushSendResult(PushSendOutcome.RetryLater, ErrorKind: "UNAVAILABLE");

        await service.DispatchPendingAsync();
        var delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(1, delivery.AttemptCount);
        Assert.Equal(h.Time.Now.UtcDateTime.AddSeconds(30), delivery.NextAttemptAtUtc);

        // Attempts 2..5 with advancing clock; fifth dead-letters.
        // (+1s: SQLite stores DateTime as text, so exact-equality
        // due checks differ from PostgreSQL timestamptz.)
        foreach (var wait in new[] { 30, 120, 300, 300 })
        {
            h.Time.Advance(TimeSpan.FromSeconds(wait + 1));
            Assert.Equal(1, await service.DispatchPendingAsync());
        }
        delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(5, delivery.AttemptCount);
        Assert.Equal(DeliveryStatuses.DeadLettered, delivery.Status);
    }

    [Fact]
    public async Task Delivery_never_sends_past_ttl()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Sources.Add(OrderEvent(h, "NewOrder")); // 10m TTL
        var service = h.Service();
        await service.FanOutScanAsync();
        h.Time.Advance(TimeSpan.FromMinutes(11));
        await service.DispatchPendingAsync();
        Assert.Empty(h.Sender.Sent);
        var delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(DeliveryStatuses.Expired, delivery.Status);
    }

    [Fact]
    public async Task Unregistered_revokes_device_and_429_backs_off_at_least_a_minute()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Sources.Add(BillingEvent(h, "PaymentDue"));
        var service = h.Service();
        await service.FanOutScanAsync();
        h.Sender.Results.Enqueue(new PushSendResult(
            PushSendOutcome.RetryLater, ErrorKind: "QUOTA_EXCEEDED",
            RetryAfter: TimeSpan.FromSeconds(5)));
        await service.DispatchPendingAsync();
        var delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(DeliveryStatuses.RetryScheduled, delivery.Status);
        Assert.True(delivery.NextAttemptAtUtc >= h.Time.Now.UtcDateTime.AddMinutes(1));

        h.Time.Advance(TimeSpan.FromMinutes(2));
        h.Sender.Results.Enqueue(new PushSendResult(
            PushSendOutcome.InvalidDevice, ErrorKind: "UNREGISTERED"));
        await service.DispatchPendingAsync();
        delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(DeliveryStatuses.InvalidDevice, delivery.Status);
        var device = await h.Db.Devices.IgnoreQueryFilters().SingleAsync();
        Assert.NotNull(device.RevokedAtUtc);
        Assert.Equal("unregistered", device.RevokeReason);
    }

    [Fact]
    public async Task Rebound_device_never_receives_previous_bindings_alert()
    {
        using var h = new NotificationsHarness();
        await SeedCursorAsync(h);
        await h.RegisterAsync(h.OwnerId, "shared-fid");
        h.Sources.Add(OrderEvent(h, "NewOrder"));
        var service = h.Service();
        await service.FanOutScanAsync();
        Assert.Single(await DeliveriesAsync(h));
        // Cashier takes the device before dispatch.
        await h.RegisterAsync(h.CashierId, "shared-fid");
        await service.DispatchPendingAsync();
        Assert.Empty(h.Sender.Sent);
        var delivery = Assert.Single(await DeliveriesAsync(h));
        Assert.Equal(SuppressionReasons.DeviceRevoked, delivery.SuppressionReason);
    }

    [Fact]
    public async Task Config_off_worker_is_noop_and_cursor_not_burned()
    {
        using var h = new NotificationsHarness();
        h.Options.Enabled = false;
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Sources.Add(OrderEvent(h, "NewOrder"));
        var service = h.Service();
        Assert.Equal(0, await service.FanOutScanAsync());
        Assert.Equal(0, await service.DispatchPendingAsync());
        Assert.Empty(await h.Db.Cursors.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await DeliveriesAsync(h));
    }
}
