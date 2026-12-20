using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using CoreKit.Subscription.Contracts;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// MVP-04: a cached entitlement answer never outlives the
/// subscription's own time bound (ValidUntilUtc). Before this, a grant
/// cached just before period/grace end could serve up to the full TTL
/// past expiry. The cross-instance backstop TTL is 60 seconds.
/// </summary>
public sealed class StoreEntitlementExpiryTests
{
    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Cached_grant_expires_at_the_subscription_time_bound_not_the_ttl()
    {
        var start = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var reader = new FakeSubscriptionEntitlementReader().Script(
            new EffectiveEntitlementDto(StoreFeatureKeys.DigitalMenu, EntitlementType.Boolean,
                Configured: true, Unlimited: false, BooleanValue: true, NumericValue: null,
                ValidUntilUtc: start.UtcDateTime.AddSeconds(30)));
        var gate = new StoreEntitlementGate(reader, time: clock);
        var tenant = Guid.NewGuid();

        Assert.True(await gate.HasFeatureAsync(tenant, StoreFeatureKeys.DigitalMenu));
        Assert.Equal(1, reader.GetEntitlementCallCount);

        // Inside the bound: memoised, no second reader call.
        clock.Now = start.AddSeconds(29);
        Assert.True(await gate.HasFeatureAsync(tenant, StoreFeatureKeys.DigitalMenu));
        Assert.Equal(1, reader.GetEntitlementCallCount);

        // The subscription has now expired on time alone; the reader
        // answers unconfigured. The gate must re-resolve and deny —
        // the stale grant must not serve past the bound.
        reader.Script(new EffectiveEntitlementDto(StoreFeatureKeys.DigitalMenu,
            EntitlementType.Boolean, Configured: false, Unlimited: false,
            BooleanValue: false, NumericValue: null));
        clock.Now = start.AddSeconds(31);
        Assert.False(await gate.HasFeatureAsync(tenant, StoreFeatureKeys.DigitalMenu));
        Assert.Equal(2, reader.GetEntitlementCallCount);
    }

    [Fact]
    public async Task Answer_already_at_its_bound_is_never_cached()
    {
        var start = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var reader = new FakeSubscriptionEntitlementReader().Script(
            new EffectiveEntitlementDto(StoreFeatureKeys.DigitalMenu, EntitlementType.Boolean,
                Configured: true, Unlimited: false, BooleanValue: true, NumericValue: null,
                ValidUntilUtc: start.UtcDateTime));
        var gate = new StoreEntitlementGate(reader, time: clock);
        var tenant = Guid.NewGuid();

        Assert.True(await gate.HasFeatureAsync(tenant, StoreFeatureKeys.DigitalMenu));
        Assert.True(await gate.HasFeatureAsync(tenant, StoreFeatureKeys.DigitalMenu));
        // Every read went back to the reader: nothing was cached past
        // the bound, so the next read after expiry denies immediately.
        Assert.Equal(2, reader.GetEntitlementCallCount);
    }

    [Fact]
    public async Task Unbounded_answer_uses_the_sixty_second_backstop_ttl()
    {
        var start = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var reader = new FakeSubscriptionEntitlementReader()
            .ScriptBoolean(StoreFeatureKeys.DigitalMenu, true);
        var gate = new StoreEntitlementGate(reader, time: clock);
        var tenant = Guid.NewGuid();

        Assert.True(await gate.HasFeatureAsync(tenant, StoreFeatureKeys.DigitalMenu));
        clock.Now = start.AddSeconds(59);
        Assert.True(await gate.HasFeatureAsync(tenant, StoreFeatureKeys.DigitalMenu));
        Assert.Equal(1, reader.GetEntitlementCallCount);
        clock.Now = start.AddSeconds(61);
        Assert.True(await gate.HasFeatureAsync(tenant, StoreFeatureKeys.DigitalMenu));
        Assert.Equal(2, reader.GetEntitlementCallCount);
    }
}
