using CoreKit.Access.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Notifications.Tests;

public sealed class DeviceAndPreferenceTests
{
    [Fact]
    public async Task Register_binds_from_auth_context_and_status_reports_it()
    {
        using var h = new NotificationsHarness();
        var deviceId = await h.RegisterAsync(h.OwnerId, "fid-owner-1");

        h.Http.ActorId = h.OwnerId;
        var status = await h.Service().GetPushStatusAsync(new PushStatusRequest("fid-owner-1"));
        Assert.True(status.IsSuccess, status.Failure?.Message);
        Assert.True(status.Value!.Configured);
        Assert.True(status.Value.FlagEnabled);
        Assert.True(status.Value.Entitled);
        Assert.True(status.Value.ThisDeviceRegistered);
        Assert.Equal(1, status.Value.DeviceCount);
        Assert.NotNull(status.Value.Firebase);
        Assert.Contains("orders", status.Value.EligibleCategories);
        Assert.Contains("billing", status.Value.EligibleCategories);
        Assert.Contains("security", status.Value.EligibleCategories);
        Assert.DoesNotContain("platform_ops", status.Value.EligibleCategories);
        var row = await h.Db.Devices.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(deviceId, row.Id);
        Assert.Equal(h.TenantId, row.TenantId);
        Assert.Equal("tenant", row.Scope);
    }

    [Fact]
    public async Task Registration_is_never_entitlement_or_flag_gated()
    {
        using var h = new NotificationsHarness();
        h.Entitlements.Entitled = false;
        h.Flags.Enabled = false;
        var deviceId = await h.RegisterAsync(h.CashierId, "fid-cashier-1");
        Assert.NotEqual(Guid.Empty, deviceId);

        h.Http.ActorId = h.CashierId;
        var status = await h.Service().GetPushStatusAsync(new PushStatusRequest("fid-cashier-1"));
        Assert.True(status.Value!.ThisDeviceRegistered);
        Assert.False(status.Value.Entitled);
        Assert.False(status.Value.FlagEnabled);
    }

    [Fact]
    public async Task Non_member_cannot_register_and_closed_tenant_refuses()
    {
        using var h = new NotificationsHarness();
        h.Http.ActorId = h.OutsiderId;
        var denied = await h.Service().RegisterDeviceAsync(
            new RegisterDeviceRequest("fid-x", "fid"));
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);

        h.SetTenantStatus("Archived");
        h.Http.ActorId = h.OwnerId;
        var closed = await h.Service().RegisterDeviceAsync(
            new RegisterDeviceRequest("fid-y", "fid"));
        Assert.False(closed.IsSuccess);
        Assert.Equal(403, closed.Failure!.HttpStatus);
    }

    [Fact]
    public async Task Shared_device_last_registration_wins_across_users_and_scopes()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "shared-fid");
        // Next user on the same counter device registers: owner's
        // binding revokes in the same write.
        await h.RegisterAsync(h.CashierId, "shared-fid");
        var rows = await h.Db.Devices.IgnoreQueryFilters()
            .Where(x => x.Identifier == "shared-fid").ToListAsync();
        Assert.Equal(2, rows.Count);
        var active = Assert.Single(rows, x => x.RevokedAtUtc == null);
        Assert.Equal(h.CashierId, active.UserId);
        Assert.Equal("user_change",
            rows.Single(x => x.UserId == h.OwnerId).RevokeReason);

        // Platform plane takes the same identifier: tenant binding
        // revokes, exactly one active binding remains.
        await h.RegisterAsync(h.PlatformUserId, "shared-fid", platform: true);
        rows = await h.Db.Devices.IgnoreQueryFilters()
            .Where(x => x.Identifier == "shared-fid").ToListAsync();
        active = Assert.Single(rows, x => x.RevokedAtUtc == null);
        Assert.Equal("platform", active.Scope);
        Assert.Equal(AccessScope.PlatformId, active.TenantId);
    }

    [Fact]
    public async Task Differing_user_status_call_revokes_prior_binding_without_naming_it()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "shared-fid");
        // User B logs in, never opts in, but the client reports the
        // stored identifier on status: A's binding must die.
        h.Http.ActorId = h.CashierId;
        var status = await h.Service().GetPushStatusAsync(new PushStatusRequest("shared-fid"));
        Assert.True(status.IsSuccess);
        Assert.False(status.Value!.ThisDeviceRegistered);
        Assert.Equal(0, status.Value.DeviceCount);
        var row = await h.Db.Devices.IgnoreQueryFilters().SingleAsync();
        Assert.NotNull(row.RevokedAtUtc);
        Assert.Equal("user_change", row.RevokeReason);
    }

    [Fact]
    public async Task Deregister_is_idempotent_and_revoke_works_for_differing_user()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-1");
        h.Http.ActorId = h.CashierId;
        var first = await h.Service().DeregisterDeviceAsync(new DeregisterDeviceRequest("fid-1"));
        Assert.True(first.IsSuccess);
        var second = await h.Service().DeregisterDeviceAsync(new DeregisterDeviceRequest("fid-1"));
        Assert.True(second.IsSuccess);
        var unknown = await h.Service().DeregisterDeviceAsync(new DeregisterDeviceRequest("never-seen"));
        Assert.True(unknown.IsSuccess);
        var row = await h.Db.Devices.IgnoreQueryFilters().SingleAsync();
        Assert.NotNull(row.RevokedAtUtc);
    }

    [Fact]
    public async Task Device_cap_revokes_oldest_binding()
    {
        using var h = new NotificationsHarness();
        for (var i = 0; i < NotificationsServiceCap + 2; i++)
        {
            h.Time.Advance(TimeSpan.FromMinutes(1));
            await h.RegisterAsync(h.OwnerId, $"fid-{i}");
        }
        var active = await h.Db.Devices.IgnoreQueryFilters()
            .Where(x => x.UserId == h.OwnerId && x.RevokedAtUtc == null)
            .ToListAsync();
        Assert.Equal(NotificationsServiceCap, active.Count);
        Assert.DoesNotContain(active, x => x.Identifier == "fid-0");
    }

    private const int NotificationsServiceCap = 10;

    [Fact]
    public async Task Preferences_are_permission_derived_and_security_is_mandatory()
    {
        using var h = new NotificationsHarness();
        // Cashier: orders + security, no billing toggle.
        h.Http.ActorId = h.CashierId;
        var status = await h.Service().GetPushStatusAsync(new PushStatusRequest());
        Assert.Equal(new[] { "orders", "security" }, status.Value!.EligibleCategories);
        var security = status.Value.Preferences.Single(p => p.Category == "security");
        Assert.True(security.Enabled);
        Assert.True(security.Mandatory);

        var billing = await h.Service().UpdatePreferenceAsync(
            new UpdatePreferenceRequest("billing", false));
        Assert.False(billing.IsSuccess);
        Assert.Equal(403, billing.Failure!.HttpStatus);

        var securityToggle = await h.Service().UpdatePreferenceAsync(
            new UpdatePreferenceRequest("security", false));
        Assert.False(securityToggle.IsSuccess);
        Assert.Equal(400, securityToggle.Failure!.HttpStatus);
        Assert.Empty(await h.Db.Preferences.IgnoreQueryFilters().ToListAsync());

        var off = await h.Service().UpdatePreferenceAsync(
            new UpdatePreferenceRequest("orders", false));
        Assert.True(off.IsSuccess, off.Failure?.Message);
        Assert.False(off.Value!.Single(p => p.Category == "orders").Enabled);
        var row = await h.Db.Preferences.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("orders", row.Category);
        Assert.False(row.Enabled);
    }

    [Fact]
    public async Task Kitchen_only_and_branch_only_users_see_orders_toggle()
    {
        using var h = new NotificationsHarness();
        h.Http.ActorId = h.KitchenId;
        var kitchen = await h.Service().GetPushStatusAsync(new PushStatusRequest());
        Assert.Contains("orders", kitchen.Value!.EligibleCategories);

        h.Http.ActorId = h.BranchCashierId;
        var branch = await h.Service().GetPushStatusAsync(new PushStatusRequest());
        Assert.Contains("orders", branch.Value!.EligibleCategories);
        Assert.DoesNotContain("billing", branch.Value.EligibleCategories);
    }

    [Fact]
    public async Task Platform_status_entitled_true_and_platform_ops_preference()
    {
        using var h = new NotificationsHarness();
        h.Entitlements.Entitled = false; // no plan on platform plane
        await h.RegisterAsync(h.PlatformUserId, "platform-fid", platform: true);
        h.Http.ActorId = h.PlatformUserId;
        var status = await h.Service().GetPlatformPushStatusAsync(
            new PushStatusRequest("platform-fid"));
        Assert.True(status.IsSuccess, status.Failure?.Message);
        Assert.True(status.Value!.Entitled);
        Assert.True(status.Value.ThisDeviceRegistered);
        Assert.Equal(new[] { "security", "platform_ops" },
            status.Value.EligibleCategories);

        var off = await h.Service().UpdatePlatformPreferenceAsync(
            new UpdatePreferenceRequest("platform_ops", false));
        Assert.True(off.IsSuccess, off.Failure?.Message);
        // Tenant categories are ineligible on the platform plane.
        var orders = await h.Service().UpdatePlatformPreferenceAsync(
            new UpdatePreferenceRequest("orders", false));
        Assert.False(orders.IsSuccess);
    }

    [Fact]
    public async Task Test_alert_own_device_only_and_honest_suppression_reasons()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Http.ActorId = h.OwnerId;
        var accepted = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
        Assert.Equal("accepted", accepted.Value!.Status);
        Assert.Single(h.Sender.Sent);
        Assert.Equal("Test", h.Sender.Sent[0].Kind);

        // Someone else's device: suppressed, nothing sent, not revoked.
        h.Http.ActorId = h.CashierId;
        var foreign = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
        Assert.Equal("suppressed", foreign.Value!.Status);
        Assert.Equal("device_not_registered", foreign.Value.Reason);
        Assert.Single(h.Sender.Sent);
        var row = await h.Db.Devices.IgnoreQueryFilters().SingleAsync();
        Assert.Null(row.RevokedAtUtc);

        // Preference-off does not suppress the test.
        h.Http.ActorId = h.OwnerId;
        await h.Service().UpdatePreferenceAsync(new UpdatePreferenceRequest("orders", false));
        var stillAccepted = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
        Assert.Equal("accepted", stillAccepted.Value!.Status);

        // Entitlement off suppresses with the honest reason.
        h.Entitlements.Entitled = false;
        var notEntitled = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
        Assert.Equal("suppressed", notEntitled.Value!.Status);
        Assert.Equal("not_entitled", notEntitled.Value.Reason);

        // Flag off likewise.
        h.Entitlements.Entitled = true;
        h.Flags.Enabled = false;
        var flagOff = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
        Assert.Equal("flag_disabled", flagOff.Value!.Reason);

        // Config off likewise.
        h.Flags.Enabled = true;
        h.Options.Enabled = false;
        var notConfigured = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
        Assert.Equal("not_configured", notConfigured.Value!.Reason);
    }

    [Fact]
    public async Task Test_alert_rate_limited_per_user()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        h.Http.ActorId = h.OwnerId;
        for (var i = 0; i < 5; i++)
        {
            var ok = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
            Assert.Equal("accepted", ok.Value!.Status);
        }
        var limited = await h.Service().SendTestAsync(new TestDeviceRequest("fid-owner"));
        Assert.Equal("suppressed", limited.Value!.Status);
        Assert.Equal("rate_limited", limited.Value.Reason);
    }

    [Fact]
    public async Task Status_when_not_configured_hides_firebase_config()
    {
        using var h = new NotificationsHarness();
        h.Options.Enabled = false;
        h.Http.ActorId = h.OwnerId;
        var status = await h.Service().GetPushStatusAsync(new PushStatusRequest());
        Assert.False(status.Value!.Configured);
        Assert.Null(status.Value.Firebase);
    }

    [Fact]
    public async Task Purge_deletes_tenant_rows_only()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        await h.RegisterAsync(h.PlatformUserId, "fid-platform", platform: true);
        h.Http.ActorId = h.OwnerId;
        await h.Service().UpdatePreferenceAsync(new UpdatePreferenceRequest("orders", false));

        await h.Service().PurgeTenantDataAsync(h.TenantId);
        var devices = await h.Db.Devices.IgnoreQueryFilters().ToListAsync();
        var remaining = Assert.Single(devices);
        Assert.Equal("platform", remaining.Scope);
        Assert.Empty(await h.Db.Preferences.IgnoreQueryFilters().ToListAsync());
        // Idempotent.
        await h.Service().PurgeTenantDataAsync(h.TenantId);
    }

    [Fact]
    public async Task Query_filter_hides_platform_and_other_tenant_rows()
    {
        using var h = new NotificationsHarness();
        await h.RegisterAsync(h.OwnerId, "fid-owner");
        await h.RegisterAsync(h.PlatformUserId, "fid-platform", platform: true);
        // Ambient tenant = harness tenant: filtered set sees only
        // its own rows; platform sentinel rows never leak in.
        var visible = await h.Db.Devices.ToListAsync();
        var only = Assert.Single(visible);
        Assert.Equal("fid-owner", only.Identifier);
        // No resolved tenant: nothing visible (fail closed).
        h.Tenant.Id = null;
        Assert.Empty(await h.Db.Devices.ToListAsync());
    }
}
