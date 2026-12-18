using CoreKit.Delivery.Contracts;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>Rider assignment + delivery lifecycle: the former Orders rules
/// (delivery only, terminal/delivered refused, member check, unassign
/// clears; Ready-only transitions incl. DeliveryFailed → Dispatched
/// reattempt; history actor/time/reason).</summary>
public sealed class DeliveryJobTests
{
    [Fact]
    public async Task Ensure_job_is_idempotent()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        await h.Service.EnsureJobAsync(h.TenantId, order.OrderId, h.BranchId);
        await h.Service.EnsureJobAsync(h.TenantId, order.OrderId, h.BranchId);
        var jobs = await h.Service.GetJobsAsync(h.TenantId, new[] { order.OrderId });
        var job = Assert.Single(jobs).Value;
        Assert.Equal(DeliveryStatus.AwaitingDispatch, job.Status);
        Assert.Equal(2, (int)job.Status);
    }

    [Fact]
    public async Task Assign_unassign_and_member_rules()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId, status: "Confirmed");
        await h.Service.EnsureJobAsync(h.TenantId, order.OrderId, h.BranchId);

        var stranger = Guid.NewGuid();
        var denied = await h.Service.AssignRiderAsync(order.OrderId,
            new AssignDeliveryRiderRequest(stranger));
        Assert.Equal("delivery.rider_not_member", denied.Failure!.Code);

        var rider = Guid.NewGuid();
        h.Membership.Members.Add((h.TenantId, rider));
        // Assignment before Ready works (former rule).
        var assigned = await h.Service.AssignRiderAsync(order.OrderId,
            new AssignDeliveryRiderRequest(rider));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);
        Assert.Equal(rider, assigned.Value!.AssignedRiderUserId);
        Assert.Equal(h.Actor, assigned.Value.AssignedRiderByUserId);
        Assert.NotNull(assigned.Value.AssignedRiderAtUtc);

        var unassigned = await h.Service.AssignRiderAsync(order.OrderId,
            new AssignDeliveryRiderRequest(null));
        Assert.True(unassigned.IsSuccess, unassigned.Failure?.Code);
        Assert.Null(unassigned.Value!.AssignedRiderUserId);
        Assert.Null(unassigned.Value.AssignedRiderAtUtc);
        Assert.Null(unassigned.Value.AssignedRiderByUserId);
    }

    [Fact]
    public async Task Assign_refuses_non_delivery_terminal_and_delivered()
    {
        using var h = new DeliveryHarness();
        var takeaway = h.Orders.Add(h.TenantId, h.BranchId, type: "Takeaway");
        var nonDelivery = await h.Service.AssignRiderAsync(takeaway.OrderId,
            new AssignDeliveryRiderRequest(null));
        Assert.Equal("delivery.validation", nonDelivery.Failure!.Code);

        var terminal = h.Orders.Add(h.TenantId, h.BranchId, status: "Cancelled", terminal: true);
        var refused = await h.Service.AssignRiderAsync(terminal.OrderId,
            new AssignDeliveryRiderRequest(null));
        Assert.Equal("delivery.invalid_transition", refused.Failure!.Code);

        var missing = await h.Service.AssignRiderAsync(Guid.NewGuid(),
            new AssignDeliveryRiderRequest(null));
        Assert.Equal("delivery.not_found", missing.Failure!.Code);
    }

    [Fact]
    public async Task Assign_refuses_a_member_who_does_not_work_at_the_branch()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId, status: "Confirmed");
        await h.Service.EnsureJobAsync(h.TenantId, order.OrderId, h.BranchId);
        var otherBranchStaff = Guid.NewGuid();
        h.Membership.Members.Add((h.TenantId, otherBranchStaff));
        h.Membership.IneligibleRiders.Add(otherBranchStaff);

        var denied = await h.Service.AssignRiderAsync(order.OrderId,
            new AssignDeliveryRiderRequest(otherBranchStaff));
        Assert.Equal("delivery.rider_not_eligible", denied.Failure!.Code);
    }

    [Fact]
    public async Task Membership_failure_fails_closed()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        h.Membership.Throw = true;
        var result = await h.Service.AssignRiderAsync(order.OrderId,
            new AssignDeliveryRiderRequest(Guid.NewGuid()));
        Assert.Equal("delivery.rider_not_member", result.Failure!.Code);
    }

    [Fact]
    public async Task Lifecycle_dispatch_fail_reattempt_deliver_with_history()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        await h.Service.EnsureJobAsync(h.TenantId, order.OrderId, h.BranchId);

        // Illegal skip.
        var skip = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Delivered));
        Assert.Equal("delivery.invalid_transition", skip.Failure!.Code);

        var dispatched = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched));
        Assert.True(dispatched.IsSuccess, dispatched.Failure?.Code);
        Assert.NotNull(dispatched.Value!.DispatchedAtUtc);

        h.Time.Now = h.Time.Now.AddMinutes(15);
        var failed = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.DeliveryFailed, "Customer unavailable"));
        Assert.True(failed.IsSuccess, failed.Failure?.Code);
        Assert.False(await h.Service.IsDeliveredAsync(h.TenantId, order.OrderId));

        h.Time.Now = h.Time.Now.AddMinutes(30);
        var retried = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched));
        Assert.True(retried.IsSuccess, retried.Failure?.Code);
        Assert.Equal(h.Time.Now.UtcDateTime, retried.Value!.DispatchedAtUtc);

        var delivered = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Delivered));
        Assert.True(delivered.IsSuccess, delivered.Failure?.Code);
        Assert.NotNull(delivered.Value!.DeliveredAtUtc);
        Assert.True(await h.Service.IsDeliveredAsync(h.TenantId, order.OrderId));

        var history = await h.Service.GetHistoryAsync(h.TenantId, order.OrderId);
        Assert.Equal(4, history.Count);
        Assert.Equal(DeliveryStatus.AwaitingDispatch, history[0].FromStatus);
        Assert.Equal(DeliveryStatus.Dispatched, history[0].ToStatus);
        Assert.Equal("Customer unavailable", history[1].Reason);
        Assert.All(history, entry => Assert.Equal(h.Actor, entry.ActorUserId));
    }

    [Fact]
    public async Task Transition_requires_ready_and_reason_within_limit()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId, status: "Preparing");
        var early = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched));
        Assert.Equal("delivery.invalid_transition", early.Failure!.Code);

        h.Orders.SetStatus(order.OrderId, "Ready");
        var longReason = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched, new string('x', 501)));
        Assert.Equal("delivery.validation", longReason.Failure!.Code);
    }

    [Fact]
    public async Task Board_and_detail_compose_order_facts()
    {
        using var h = new DeliveryHarness();
        var first = h.Orders.Add(h.TenantId, h.BranchId, deliveryZoneName: "City centre");
        var second = h.Orders.Add(h.TenantId, h.BranchId, status: "Confirmed");
        await h.Service.EnsureJobAsync(h.TenantId, first.OrderId, h.BranchId);
        await h.Service.TransitionAsync(first.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched));

        var board = await h.Service.GetBoardAsync(null, null);
        Assert.True(board.IsSuccess, board.Failure?.Code);
        Assert.Equal(2, board.Value!.Items.Count);
        var dispatched = Assert.Single(board.Value!.Items, i => i.OrderId == first.OrderId);
        Assert.Equal(DeliveryStatus.Dispatched, dispatched.DeliveryStatus);
        Assert.Equal("DK-MAIN-20261212-0001", dispatched.OrderNumber);
        // Q-14 (L6-06): matched delivery-area snapshot reaches the board.
        Assert.Equal("City centre", dispatched.DeliveryZoneName);
        Assert.Equal(150m, dispatched.DeliveryCharge);
        // Missing job synthesizes AwaitingDispatch on reads.
        var awaiting = Assert.Single(board.Value!.Items, i => i.OrderId == second.OrderId);
        Assert.Equal(DeliveryStatus.AwaitingDispatch, awaiting.DeliveryStatus);

        var filtered = await h.Service.GetBoardAsync(h.BranchId, DeliveryStatus.Dispatched);
        Assert.Single(filtered.Value!.Items);

        var detail = await h.Service.GetJobAsync(first.OrderId);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        Assert.Equal(DeliveryStatus.Dispatched, detail.Value!.Job.Status);
        Assert.Single(detail.Value.History);
        Assert.Equal(first.OrderId, detail.Value.Order.OrderId);
    }

    [Fact]
    public async Task Board_excludes_cancelled_and_rejected_but_keeps_completed_delivered()
    {
        using var h = new DeliveryHarness();
        var active = h.Orders.Add(h.TenantId, h.BranchId);
        var cancelled = h.Orders.Add(h.TenantId, h.BranchId, status: "Cancelled", terminal: true);
        var rejected = h.Orders.Add(h.TenantId, h.BranchId, status: "Rejected", terminal: true);
        var completed = h.Orders.Add(h.TenantId, h.BranchId, status: "Completed", terminal: true);
        await h.Service.EnsureJobAsync(h.TenantId, completed.OrderId, h.BranchId);
        h.Orders.SetStatus(completed.OrderId, "Ready");
        await h.Service.TransitionAsync(completed.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched));
        await h.Service.TransitionAsync(completed.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Delivered));
        h.Orders.SetStatus(completed.OrderId, "Completed", terminal: true);

        var board = await h.Service.GetBoardAsync(null, null);
        Assert.True(board.IsSuccess, board.Failure?.Code);
        Assert.Equal(2, board.Value!.Items.Count);
        Assert.Contains(board.Value!.Items, i => i.OrderId == active.OrderId);
        var delivered = Assert.Single(board.Value!.Items, i => i.OrderId == completed.OrderId);
        Assert.Equal(DeliveryStatus.Delivered, delivered.DeliveryStatus);
        Assert.DoesNotContain(board.Value!.Items, i => i.OrderId == cancelled.OrderId);
        Assert.DoesNotContain(board.Value!.Items, i => i.OrderId == rejected.OrderId);

        var deliveredTab = await h.Service.GetBoardAsync(null, DeliveryStatus.Delivered);
        Assert.Single(deliveredTab.Value!.Items);
    }

    [Fact]
    public async Task Cancel_hook_preserves_job_state()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        await h.Service.EnsureJobAsync(h.TenantId, order.OrderId, h.BranchId);
        await h.Service.OnOrderCancelledAsync(h.TenantId, order.OrderId);
        var jobs = await h.Service.GetJobsAsync(h.TenantId, new[] { order.OrderId });
        Assert.Equal(DeliveryStatus.AwaitingDispatch, jobs[order.OrderId].Status);
    }
}
