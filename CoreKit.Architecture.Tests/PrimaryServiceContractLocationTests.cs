using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// ARCH-2 (D-065): a module's primary service interfaces live in that module's
/// Contracts assembly, never in its implementation assembly, so consumers can
/// depend on the contract without referencing the implementation. The interfaces
/// keep their historical namespaces (e.g. CoreKit.Identity.Interfaces); only the
/// supplying assembly changes. This mirrors the arrangement Access, Subscription
/// and Store always had, and pins Identity/Tenant to it after their move.
/// </summary>
public sealed class PrimaryServiceContractLocationTests
{
    public static IEnumerable<object[]> PrimaryServiceInterfaces() => new[]
    {
        // Identity — moved to Contracts by D-065 (ARCH-2).
        new object[] { "CoreKit.Identity.Interfaces.IAuthService", "CoreKit.Identity.Contracts" },
        new object[] { "CoreKit.Identity.Interfaces.IUserService", "CoreKit.Identity.Contracts" },
        new object[] { "CoreKit.Identity.Interfaces.IPasswordResetService", "CoreKit.Identity.Contracts" },
        new object[] { "CoreKit.Identity.Interfaces.IRegistrationService", "CoreKit.Identity.Contracts" },
        new object[] { "CoreKit.Identity.Interfaces.IEmailVerificationService", "CoreKit.Identity.Contracts" },
        new object[] { "CoreKit.Identity.Interfaces.IPlatformAuthService", "CoreKit.Identity.Contracts" },
        // Tenant — moved to Contracts by D-065 (ARCH-2).
        new object[] { "CoreKit.Tenant.Abstractions.ITenantService", "CoreKit.Tenant.Contracts" },
        new object[] { "CoreKit.Tenant.Abstractions.ITenantSettingsService", "CoreKit.Tenant.Contracts" },
        new object[] { "CoreKit.Tenant.Abstractions.ITenantMembershipService", "CoreKit.Tenant.Contracts" },
        new object[] { "CoreKit.Tenant.Abstractions.ITenantAuditLog", "CoreKit.Tenant.Contracts" },
        // The arrangement Identity/Tenant now mirror (pre-existing).
        new object[] { "CoreKit.Access.Contracts.IAccessService", "CoreKit.Access.Contracts" },
        new object[] { "CoreKit.Subscription.Contracts.ISubscriptionService", "CoreKit.Subscription.Contracts" },
        new object[] { "CoreKit.Store.Contracts.IStoreService", "CoreKit.Store.Contracts" },
        new object[] { "CoreKit.Catalog.Contracts.ICatalogService", "CoreKit.Catalog.Contracts" },
        new object[] { "CoreKit.Orders.Contracts.IOrderService", "CoreKit.Orders.Contracts" },
        new object[] { "CoreKit.Orders.Contracts.IOrderPublicService", "CoreKit.Orders.Contracts" },
        new object[] { "CoreKit.Printing.Contracts.IPrintingService", "CoreKit.Printing.Contracts" },
        new object[] { "CoreKit.FeatureFlags.Contracts.IFeatureFlagService", "CoreKit.FeatureFlags.Contracts" },
        new object[] { "CoreKit.Notifications.Contracts.INotificationsService", "CoreKit.Notifications.Contracts" },
    };

    // Same missing-assembly guard as ModuleBoundaryTests: a bare FileNotFoundException
    // would hide that the cause is a missing ProjectReference in this test project.
    private static Assembly Load(string module)
    {
        try
        {
            return Assembly.Load(module);
        }
        catch (FileNotFoundException)
        {
            throw new InvalidOperationException(
                $"{module} was not copied to the test output. " +
                "Add a ProjectReference for it to CoreKit.Architecture.Tests.csproj.");
        }
    }

    [Theory]
    [MemberData(nameof(PrimaryServiceInterfaces))]
    public void A_primary_service_interface_lives_in_its_modules_contracts_assembly(string fullTypeName, string contractsAssembly)
    {
        var type = Load(contractsAssembly).GetType(fullTypeName);

        Assert.True(
            type is not null && type.IsInterface,
            $"{fullTypeName} must be an interface supplied by {contractsAssembly}. " +
            "Primary service interfaces belong in the module's Contracts assembly (ARCH-2).");
        Assert.Equal(contractsAssembly, type!.Assembly.GetName().Name);
    }
}
