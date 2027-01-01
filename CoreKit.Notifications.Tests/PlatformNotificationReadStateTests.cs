using CoreKit.Access.Contracts;
using CoreKit.Notifications.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Notifications.Tests;

/// <summary>Platform Requests read state: per-platform-user sync of
/// opaque payment:{guid} / plan:{guid} keys, gated on
/// platform.subscriptions.manage (the Requests surface permission),
/// user id from claims only.</summary>
public sealed class PlatformNotificationReadStateTests
{
    private static string PaymentKey() => $"payment:{Guid.NewGuid():D}";
    private static string PlanKey() => $"plan:{Guid.NewGuid():D}";

    [Fact]
    public async Task Mark_read_then_read_state_returns_the_key_for_that_user()
    {
        using var h = new NotificationsHarness();
        var payment = PaymentKey();
        var plan = PlanKey();

        h.Http.ActorId = h.PlatformUserId;
        var empty = await h.Service().GetPlatformNotificationReadStateAsync();
        Assert.True(empty.IsSuccess, empty.Failure?.Message);
        Assert.Empty(empty.Value!.ReadKeys);

        var marked = await h.Service().MarkPlatformNotificationReadAsync(
            new MarkPlatformNotificationReadRequest(payment));
        Assert.True(marked.IsSuccess, marked.Failure?.Message);
        Assert.Equal(new[] { payment }, marked.Value!.ReadKeys);

        var markedAll = await h.Service().MarkAllPlatformNotificationsReadAsync(
            new MarkAllPlatformNotificationsReadRequest(new[] { payment, plan }));
        Assert.True(markedAll.IsSuccess, markedAll.Failure?.Message);
        Assert.Equal(
            new[] { payment, plan }.Order(StringComparer.Ordinal).ToArray(),
            markedAll.Value!.ReadKeys);

        // A fresh service instance (another device/session for the
        // same operator) sees the same state — server-side sync.
        var synced = await h.Service().GetPlatformNotificationReadStateAsync();
        Assert.Equal(markedAll.Value.ReadKeys, synced.Value!.ReadKeys);

        var rows = await h.Db.PlatformReads.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(h.PlatformUserId, row.UserId);
            Assert.Equal(NotificationScopes.Platform, row.Scope);
            Assert.Equal(AccessScope.PlatformId, row.TenantId);
        });
    }

    [Fact]
    public async Task Read_state_is_isolated_per_platform_user()
    {
        using var h = new NotificationsHarness();
        var otherOperator = Guid.NewGuid();
        h.Access.GrantPlatform(otherOperator, "platform.subscriptions.manage");
        var key = PaymentKey();

        h.Http.ActorId = h.PlatformUserId;
        var marked = await h.Service().MarkPlatformNotificationReadAsync(
            new MarkPlatformNotificationReadRequest(key));
        Assert.True(marked.IsSuccess, marked.Failure?.Message);

        // The other operator neither sees nor is affected by it.
        h.Http.ActorId = otherOperator;
        var otherState = await h.Service().GetPlatformNotificationReadStateAsync();
        Assert.True(otherState.IsSuccess, otherState.Failure?.Message);
        Assert.Empty(otherState.Value!.ReadKeys);

        // The other operator marking the same key is their own row.
        var otherMarked = await h.Service().MarkPlatformNotificationReadAsync(
            new MarkPlatformNotificationReadRequest(key));
        Assert.Equal(new[] { key }, otherMarked.Value!.ReadKeys);
        Assert.Equal(2, await h.Db.PlatformReads.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Marking_read_is_idempotent_including_casing_and_duplicates()
    {
        using var h = new NotificationsHarness();
        var id = Guid.NewGuid();
        var key = $"payment:{id:D}";

        h.Http.ActorId = h.PlatformUserId;
        for (var i = 0; i < 3; i++)
        {
            var result = await h.Service().MarkPlatformNotificationReadAsync(
                new MarkPlatformNotificationReadRequest(key));
            Assert.True(result.IsSuccess, result.Failure?.Message);
            Assert.Equal(new[] { key }, result.Value!.ReadKeys);
        }

        // Same request spelled with an uppercase guid, and a batch
        // repeating keys, still lands on the one canonical row.
        var batch = await h.Service().MarkAllPlatformNotificationsReadAsync(
            new MarkAllPlatformNotificationsReadRequest(
                new[] { $"payment:{id:D}".ToUpperInvariant().Replace("PAYMENT:", "payment:"), key, key }));
        Assert.True(batch.IsSuccess, batch.Failure?.Message);
        Assert.Equal(new[] { key }, batch.Value!.ReadKeys);
        Assert.Equal(1, await h.Db.PlatformReads.IgnoreQueryFilters().CountAsync());

        // Empty mark-all is a successful no-op.
        var emptyBatch = await h.Service().MarkAllPlatformNotificationsReadAsync(
            new MarkAllPlatformNotificationsReadRequest(Array.Empty<string>()));
        Assert.True(emptyBatch.IsSuccess, emptyBatch.Failure?.Message);
        Assert.Equal(new[] { key }, emptyBatch.Value!.ReadKeys);
    }

    [Theory]
    [InlineData("")]
    [InlineData("payment:")]
    [InlineData("payment:not-a-guid")]
    [InlineData("plan:123")]
    [InlineData("order:11111111-1111-1111-1111-111111111111")]
    [InlineData("Payment:11111111-1111-1111-1111-111111111111")]
    [InlineData("payment:11111111111111111111111111111111")]
    [InlineData("payment:{11111111-1111-1111-1111-111111111111}")]
    [InlineData("payment:00000000-0000-0000-0000-000000000000")]
    [InlineData(" payment:11111111-1111-1111-1111-111111111111")]
    [InlineData("payment:11111111-1111-1111-1111-111111111111 ")]
    [InlineData("payment:11111111-1111-1111-1111-111111111111:extra")]
    public async Task Invalid_key_is_refused_and_nothing_is_marked(string key)
    {
        using var h = new NotificationsHarness();
        h.Http.ActorId = h.PlatformUserId;

        var single = await h.Service().MarkPlatformNotificationReadAsync(
            new MarkPlatformNotificationReadRequest(key));
        Assert.False(single.IsSuccess);
        Assert.Equal(400, single.Failure!.HttpStatus);

        // One invalid key refuses the whole batch atomically — the
        // valid key in the same batch is not marked either.
        var valid = PaymentKey();
        var batch = await h.Service().MarkAllPlatformNotificationsReadAsync(
            new MarkAllPlatformNotificationsReadRequest(new[] { valid, key }));
        Assert.False(batch.IsSuccess);
        Assert.Equal(400, batch.Failure!.HttpStatus);

        Assert.Equal(0, await h.Db.PlatformReads.IgnoreQueryFilters().CountAsync());
        var state = await h.Service().GetPlatformNotificationReadStateAsync();
        Assert.Empty(state.Value!.ReadKeys);
    }

    [Fact]
    public async Task Oversized_batch_is_refused()
    {
        using var h = new NotificationsHarness();
        h.Http.ActorId = h.PlatformUserId;
        var keys = Enumerable.Range(0, 501).Select(_ => PaymentKey()).ToArray();
        var result = await h.Service().MarkAllPlatformNotificationsReadAsync(
            new MarkAllPlatformNotificationsReadRequest(keys));
        Assert.False(result.IsSuccess);
        Assert.Equal(400, result.Failure!.HttpStatus);
        Assert.Equal(0, await h.Db.PlatformReads.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Unauthorized_callers_are_refused_on_every_route()
    {
        using var h = new NotificationsHarness();
        // Platform member WITHOUT platform.subscriptions.manage
        // (membership alone is not enough for Requests state).
        var staffWithoutPermission = Guid.NewGuid();
        h.Access.GrantPlatform(staffWithoutPermission, "platform.feature_flags.manage");
        var key = PaymentKey();

        foreach (var actor in new[]
        {
            staffWithoutPermission, // platform member, wrong permission
            h.OwnerId,              // tenant owner, not platform staff
            h.OutsiderId,           // no membership anywhere
            Guid.Empty,             // no usable claim
        })
        {
            h.Http.ActorId = actor;
            var state = await h.Service().GetPlatformNotificationReadStateAsync();
            Assert.False(state.IsSuccess);
            Assert.Equal(403, state.Failure!.HttpStatus);

            var mark = await h.Service().MarkPlatformNotificationReadAsync(
                new MarkPlatformNotificationReadRequest(key));
            Assert.False(mark.IsSuccess);
            Assert.Equal(403, mark.Failure!.HttpStatus);

            var markAll = await h.Service().MarkAllPlatformNotificationsReadAsync(
                new MarkAllPlatformNotificationsReadRequest(new[] { key }));
            Assert.False(markAll.IsSuccess);
            Assert.Equal(403, markAll.Failure!.HttpStatus);
        }
        Assert.Equal(0, await h.Db.PlatformReads.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Revoked_permission_stops_read_state_immediately()
    {
        using var h = new NotificationsHarness();
        h.Http.ActorId = h.PlatformUserId;
        var marked = await h.Service().MarkPlatformNotificationReadAsync(
            new MarkPlatformNotificationReadRequest(PaymentKey()));
        Assert.True(marked.IsSuccess, marked.Failure?.Message);

        h.Access.Revoke(AccessScope.PlatformType, AccessScope.PlatformId, h.PlatformUserId);
        var state = await h.Service().GetPlatformNotificationReadStateAsync();
        Assert.False(state.IsSuccess);
        Assert.Equal(403, state.Failure!.HttpStatus);
    }
}
