using CoreKit.Delivery.Contracts;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>Review R3 (M-1): Delivered requires COD collected.</summary>
public sealed class ReviewRound3DeliveryTests
{
    [Fact]
    public async Task Delivered_RefusedUntilCodCollected_ThenSucceeds()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        h.Cod.Collected = false;
        Assert.True((await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched))).IsSuccess);
        var refused = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Delivered));
        Assert.False(refused.IsSuccess);
        Assert.Equal("delivery.cod_not_collected", refused.Failure!.Code);
        Assert.False(await h.Service.IsDeliveredAsync(h.TenantId, order.OrderId));

        h.Cod.Collected = true;
        var delivered = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Delivered));
        Assert.True(delivered.IsSuccess);
        Assert.True(await h.Service.IsDeliveredAsync(h.TenantId, order.OrderId));
    }

    [Fact]
    public async Task DeliveryFailed_NotGatedByCod()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        h.Cod.Collected = false;
        Assert.True((await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched))).IsSuccess);
        var failed = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.DeliveryFailed, "Customer unavailable"));
        Assert.True(failed.IsSuccess);
    }
}
