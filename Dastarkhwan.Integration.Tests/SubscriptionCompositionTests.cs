using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// Theme H (composition &amp; ownership) pins for ARCH-1 — Deep Independent
/// Review 2026-12-05, closed by D-058. Subscription used to be registered ONLY
/// as a side effect of AddDastarkhwanIntegration, and only when a non-null
/// configuration was passed; the Web composition root now registers it
/// explicitly and unconditionally, the shape Store always had. These pins
/// follow the source-scan precedent of AnonymousSurfaceHardeningTests and add
/// a descriptor-level check: they fail if Subscription registration ever
/// migrates back into Integration, if a second production AddSubscription
/// call appears, or if the explicit registration stops registering the module.
/// </summary>
public sealed class SubscriptionCompositionTests
{
    private static DirectoryInfo RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !(Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Integration"))
                    && Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Web"))))
            dir = dir.Parent;
        Assert.True(dir is not null,
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        return dir!;
    }

    private static string ReadSource(params string[] segments)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot().FullName }.Concat(segments).ToArray()));

    private static IConfiguration ConfigurationWithConnectionString()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=dastarkhwan-test"
            })
            .Build();

    [Fact]
    public void Integration_composition_registers_no_subscription_services_even_with_configuration()
    {
        var services = new ServiceCollection();

        services.AddDastarkhwanIntegration(ConfigurationWithConnectionString());

        // The old arrangement registered the whole Subscription module here as a
        // side effect of the non-null configuration. It must never come back:
        // no subscription service, context or lifecycle worker descriptors.
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(ISubscriptionService));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IPlatformSubscriptionService));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(ITenantSubscriptionService));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(SubscriptionDbContext));
    }

    [Fact]
    public void Integration_source_contains_no_subscription_registration_call()
    {
        var source = ReadSource("Dastarkhwan.Integration", "IntegrationServiceCollectionExtensions.cs");

        Assert.DoesNotContain("AddSubscription(", source);
    }

    [Fact]
    public void Web_composition_registers_subscription_exactly_once_before_integration()
    {
        var source = ReadSource("Dastarkhwan.Web", "Composition", "ServiceComposition.cs");

        // Exactly one production AddSubscription call, in the Web composition,
        // ahead of the Integration composition it used to hide inside.
        Assert.Equal(1, source.Split(".AddSubscription(").Length - 1);
        var subscriptionAt = source.IndexOf(".AddSubscription(", StringComparison.Ordinal);
        var integrationAt = source.IndexOf("AddDastarkhwanIntegration(", StringComparison.Ordinal);
        Assert.True(subscriptionAt >= 0 && integrationAt > subscriptionAt,
            "AddSubscription must appear in ServiceComposition before AddDastarkhwanIntegration.");
    }

    [Fact]
    public void Explicit_add_subscription_registers_the_module_services()
    {
        var services = new ServiceCollection();

        // The call the Web composition root now makes (D-058): the module's
        // service contracts and context are registered by it, and only by it.
        services.AddSubscription(ConfigurationWithConnectionString());

        Assert.Contains(services, d => d.ServiceType == typeof(ISubscriptionService));
        Assert.Contains(services, d => d.ServiceType == typeof(IPlatformSubscriptionService));
        Assert.Contains(services, d => d.ServiceType == typeof(ITenantSubscriptionService));
        Assert.Contains(services, d => d.ServiceType == typeof(ISubscriptionEntitlementReader));
        Assert.Contains(services, d => d.ServiceType == typeof(SubscriptionDbContext));
    }
}
