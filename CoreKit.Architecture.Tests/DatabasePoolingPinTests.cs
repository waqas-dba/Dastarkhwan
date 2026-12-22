using System;
using System.IO;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// FA-DB-08: Database options (MaxPoolSize et al.) must be honoured by
/// ALL twelve DbContexts with the identical rule (explicit config wins,
/// otherwise cap 50), so Npgsql keeps one shared bounded pool instead
/// of a capped pool beside an uncapped default-100 pool. This pin fails
/// if a context's registration drops the shared rule.
/// </summary>
public sealed class DatabasePoolingPinTests
{
    private static string Read(string relative)
    {
        var path = Path.Combine(SolutionInventory.SolutionDir,
            relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected production file is missing: {path}");
        return File.ReadAllText(path);
    }

    [Theory]
    [InlineData("CoreKit.Identity/Persistence/IdentityDbContextConfigurator.cs")]
    [InlineData("CoreKit.Tenant/Persistence/TenantDbContextConfigurator.cs")]
    [InlineData("CoreKit.Access/Persistence/AccessDbContextConfigurator.cs")]
    [InlineData("CoreKit.Catalog/Services/CatalogServiceCollectionExtensions.cs")]
    [InlineData("CoreKit.Delivery/Services/DeliveryServiceCollectionExtensions.cs")]
    [InlineData("CoreKit.Orders/Services/OrdersServiceCollectionExtensions.cs")]
    [InlineData("CoreKit.Payments/Services/PaymentsServiceCollectionExtensions.cs")]
    [InlineData("CoreKit.Printing/Services/PrintingServiceCollectionExtensions.cs")]
    [InlineData("CoreKit.FeatureFlags/Services/FeatureFlagsServiceCollectionExtensions.cs")]
    [InlineData("CoreKit.Notifications/Services/NotificationsServiceCollectionExtensions.cs")]
    [InlineData("CoreKit.Store/Services/StoreServiceCollectionExtensions.cs")]
    [InlineData("CoreKit.Subscription/Services/SubscriptionServiceCollectionExtensions.cs")]
    public void Every_context_applies_the_shared_pool_cap(string file)
    {
        var text = Read(file);
        // Single-owner rule (centralized configuration program): every
        // context delegates the decision to CoreKit.Shared's
        // DatabasePoolPolicy, which owns the cap-50 rule itself.
        Assert.Contains("DatabasePoolPolicy.Resolve", text, StringComparison.Ordinal);
        Assert.Contains("builder.MaxPoolSize = pool", text, StringComparison.Ordinal);
        // DB lifecycle audit A-2/C-2: every one of the 12 paths refuses
        // Pooling=false / Multiplexing=true / Timeout=0 / Command
        // Timeout=0 from the connection string via the central helper.
        Assert.Contains("DatabasePoolPolicy.ValidateConnectionStringParameters(",
            text, StringComparison.Ordinal);
        Assert.Contains(
            "builder.Pooling, builder.Multiplexing, builder.Timeout, builder.CommandTimeout",
            text, StringComparison.Ordinal);
    }

    [Fact]
    public void Shared_policy_owns_the_cap_50_rule()
    {
        var text = Read("CoreKit.Shared/DatabaseOptions.cs");
        Assert.Contains("existingPoolSize == 100 ? 50", text, StringComparison.Ordinal);
        Assert.Contains("FA-DB-08", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Appsettings_documents_the_pool_cap()
    {
        var text = Read("Dastarkhwan.Web/appsettings.json");
        Assert.Contains("\"Database\"", text, StringComparison.Ordinal);
        Assert.Contains("\"MaxPoolSize\": 50", text, StringComparison.Ordinal);
    }
}
