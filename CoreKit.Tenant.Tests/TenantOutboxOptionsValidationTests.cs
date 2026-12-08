using CoreKit.Tenant.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CoreKit.Tenant.Tests;

/// <summary>
/// D-098: the D-074 sized-lease invariant, exercised through the REAL registration
/// (<see cref="TenantOutboxServiceCollectionExtensions.AddTenantOutboxPublisher"/>):
/// BatchSize × DeliveryTimeout must be strictly shorter than LeaseDuration, so a
/// claimed batch can never outlive its one lease. Tenant options are set through
/// the registration's configure callback (the hook the host uses), not
/// configuration binding. Validation is lazy — it surfaces as
/// <see cref="OptionsValidationException"/> when the options value is first
/// resolved, which is what application startup does. Building the provider alone
/// does not start the registered hosted services, and these facts never start a host.
/// </summary>
public sealed class TenantOutboxOptionsValidationTests
{
    private static ServiceProvider BuildProvider(Action<TenantOutboxOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddTenantOutboxPublisher(configure);
        return services.BuildServiceProvider();
    }

    private static Action<TenantOutboxOptions> Sizing(int batchSize, TimeSpan deliveryTimeout, TimeSpan leaseDuration)
        => o =>
        {
            o.BatchSize = batchSize;
            o.DeliveryTimeout = deliveryTimeout;
            o.LeaseDuration = leaseDuration;
        };

    [Fact]
    public void ShippedDefaults_SatisfyTheSizedLeaseInvariant()
    {
        var options = new TenantOutboxOptions();

        Assert.Equal(5, options.BatchSize);
        Assert.Equal(TimeSpan.FromMinutes(5), options.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(30), options.DeliveryTimeout);
        // Worst case: 5 × 30 s = 2.5 min < 5 min — the whole batch fits in one lease.
        Assert.True(options.BatchSize * options.DeliveryTimeout < options.LeaseDuration);

        // The shipped defaults also pass the real registration's validation.
        using var provider = BuildProvider();
        var resolved = provider.GetRequiredService<IOptions<TenantOutboxOptions>>().Value;
        Assert.Equal(5, resolved.BatchSize);
        Assert.Equal(TimeSpan.FromMinutes(5), resolved.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(30), resolved.DeliveryTimeout);
    }

    [Fact]
    public void BatchWhoseWorstCaseExceedsTheLease_IsRejectedAtStartup()
    {
        // The pre-D-098 defaults: 20 × 30 s = 10 min worst case against a 2 min lease.
        using var provider = BuildProvider(Sizing(20, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)));

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<TenantOutboxOptions>>().Value);
    }

    [Fact]
    public void BatchWhoseWorstCaseExactlyEqualsTheLease_IsRejectedAtStartup()
    {
        // 10 × 30 s = 300 s == 300 s lease: the rule is strict <, so equality fails —
        // a batch that exactly fills its lease leaves no margin for the final write.
        using var provider = BuildProvider(Sizing(10, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)));

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<TenantOutboxOptions>>().Value);
    }

    [Fact]
    public void ValidSizedConfiguration_IsAccepted()
    {
        // 3 × 30 s = 90 s < 120 s lease.
        using var provider = BuildProvider(Sizing(3, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)));

        var resolved = provider.GetRequiredService<IOptions<TenantOutboxOptions>>().Value;

        Assert.Equal(3, resolved.BatchSize);
        Assert.Equal(TimeSpan.FromSeconds(30), resolved.DeliveryTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), resolved.LeaseDuration);
    }
}
