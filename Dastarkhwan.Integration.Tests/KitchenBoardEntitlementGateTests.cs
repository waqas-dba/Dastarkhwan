using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Authorization;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// D-175 kitchen.display: the board gate passes only included /
/// legacy_included, fails closed on everything else, and the
/// Orders routes disposition R-08 bypasses in source (Orders
/// Preparing/Ready, changes/counts/notifications/export/summary,
/// table sessions, fulfillment, delivery, ticket printing are
/// never kitchen-gated).
/// </summary>
public sealed class KitchenBoardEntitlementGateTests
{
    private sealed class FakeTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id; Id = tenantId;
            return new Restore(this, previous);
        }
        private sealed class Restore(FakeTenant tenant, Guid? previous) : IDisposable
        {
            public void Dispose() => tenant.Id = previous;
        }
    }

    private sealed class FakeReader : ISubscriptionEntitlementReader
    {
        public string State { get; set; } = "included";
        public bool Throw { get; set; }
        public Task<KitchenBoardAccessDto> GetKitchenBoardAccessAsync(
            Guid tenantId, CancellationToken ct = default)
        {
            if (Throw) throw new InvalidOperationException("reader down");
            return Task.FromResult(new KitchenBoardAccessDto(State));
        }
        public Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<EffectiveEntitlementDto> GetEntitlementAsync(
            Guid tenantId, string featureKey, CancellationToken ct = default)
            => Task.FromResult(new EffectiveEntitlementDto(featureKey,
                EntitlementType.Boolean, false, false, false, null));
        public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
            => Task.FromResult<decimal?>(null);
        public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<SubscriptionStatus?>(null);
    }

    [Theory]
    [InlineData("included", true)]
    [InlineData("legacy_included", true)]
    [InlineData("not_included", false)]
    [InlineData("paused", false)]
    [InlineData("anything-else", false)]
    public async Task Gate_passes_only_included_states(string state, bool expected)
    {
        var tenant = new FakeTenant { Id = Guid.NewGuid() };
        var reader = new FakeReader { State = state };
        Assert.Equal(expected,
            await KitchenBoardEntitlementGate.IsEntitledAsync(tenant, reader));
    }

    [Fact]
    public async Task Gate_fails_closed_without_tenant_reader_or_on_reader_error()
    {
        var tenant = new FakeTenant { Id = Guid.NewGuid() };
        Assert.False(await KitchenBoardEntitlementGate.IsEntitledAsync(
            new FakeTenant(), new FakeReader()));
        Assert.False(await KitchenBoardEntitlementGate.IsEntitledAsync(tenant, null));
        Assert.False(await KitchenBoardEntitlementGate.IsEntitledAsync(
            tenant, new FakeReader { Throw = true }));
    }

    [Fact]
    public void Orders_routes_gate_only_the_board_and_disposition_bypasses()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "Dastarkhwan.Integration", "Endpoints", "OrdersEndpointExtensions.cs"));
        // Queue: permission first, entitlement filter second.
        var queue = source.IndexOf("\"/kitchen/queue\"", StringComparison.Ordinal);
        Assert.True(queue >= 0);
        var queueBlock = source[queue..(queue + 400)];
        Assert.Contains("kitchen.view", queueBlock);
        Assert.Contains("RequireKitchenBoardEntitlement", queueBlock);
        // Transition: only Preparing/Ready targets gated.
        Assert.Contains("OrderStatus.Preparing or OrderStatus.Ready", source);
        // R-08 disposition comments present for ungated routes.
        Assert.Contains("NEVER kitchen-gated", source);
    }
}
