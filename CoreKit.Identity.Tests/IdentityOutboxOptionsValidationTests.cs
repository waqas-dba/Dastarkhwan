using CoreKit.Identity.Extensions;
using CoreKit.Identity.Outbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Identity.Tests;

/// <summary>
/// D-074 sized-lease invariant, exercised through the REAL registration
/// (<see cref="IdentityOutboxServiceCollectionExtensions.AddIdentityOutbox"/>):
/// BatchSize × DeliveryTimeout must be strictly shorter than LeaseDuration, so a
/// claimed batch can never outlive its one lease. Validation is lazy — it surfaces
/// as <see cref="OptionsValidationException"/> when the options value is first
/// resolved, which is what application startup does. Building the provider alone
/// does not start the registered hosted services, and these facts never start a host.
/// </summary>
public sealed class IdentityOutboxOptionsValidationTests
{
    private static ServiceProvider BuildProvider(IDictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        var services = new ServiceCollection();
        services.AddIdentityOutbox(configuration);
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string?> OutboxConfig(
        string batchSize, string deliveryTimeout, string leaseDuration) => new()
        {
            ["Identity:Outbox:BatchSize"] = batchSize,
            ["Identity:Outbox:DeliveryTimeout"] = deliveryTimeout,
            ["Identity:Outbox:LeaseDuration"] = leaseDuration
        };

    [Fact]
    public void ShippedDefaults_SatisfyTheSizedLeaseInvariant()
    {
        var options = new IdentityOutboxOptions();

        Assert.Equal(5, options.BatchSize);
        Assert.Equal(TimeSpan.FromMinutes(5), options.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(30), options.DeliveryTimeout);
        // Worst case: 5 × 30 s = 2.5 min < 5 min — the whole batch fits in one lease.
        Assert.True(options.BatchSize * options.DeliveryTimeout < options.LeaseDuration);

        // The shipped defaults also pass the real registration's validation.
        using var provider = BuildProvider(new Dictionary<string, string?>());
        var resolved = provider.GetRequiredService<IOptions<IdentityOutboxOptions>>().Value;
        Assert.Equal(5, resolved.BatchSize);
        Assert.Equal(TimeSpan.FromMinutes(5), resolved.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(30), resolved.DeliveryTimeout);
    }

    [Fact]
    public void BatchWhoseWorstCaseExceedsTheLease_IsRejectedAtStartup()
    {
        // The pre-D-074 defaults: 20 × 30 s = 10 min worst case against a 2 min lease.
        using var provider = BuildProvider(OutboxConfig("20", "00:00:30", "00:02:00"));

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<IdentityOutboxOptions>>().Value);
    }

    [Fact]
    public void BatchWhoseWorstCaseExactlyEqualsTheLease_IsRejectedAtStartup()
    {
        // 10 × 30 s = 300 s == 300 s lease: the rule is strict <, so equality fails —
        // a batch that exactly fills its lease leaves no margin for the final write.
        using var provider = BuildProvider(OutboxConfig("10", "00:00:30", "00:05:00"));

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<IdentityOutboxOptions>>().Value);
    }

    [Fact]
    public void ValidSizedConfiguration_IsAccepted()
    {
        // 3 × 30 s = 90 s < 120 s lease.
        using var provider = BuildProvider(OutboxConfig("3", "00:00:30", "00:02:00"));

        var resolved = provider.GetRequiredService<IOptions<IdentityOutboxOptions>>().Value;

        Assert.Equal(3, resolved.BatchSize);
        Assert.Equal(TimeSpan.FromSeconds(30), resolved.DeliveryTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), resolved.LeaseDuration);
    }
}
