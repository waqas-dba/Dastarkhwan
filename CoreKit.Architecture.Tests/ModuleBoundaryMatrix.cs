using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// Shared architecture boundary matrix consumed by both ModuleBoundaryTests and
/// ProjectReferenceBoundaryTests. It is the single source of truth for which module
/// may reference which, at both the compiled-assembly level and the declared
/// project-reference level.
///
/// Keys in CompiledAssemblyAllowlist and InternalsVisibleToAllowlist are evaluated
/// assembly names (e.g. "CoreKit.Access"). Keys in ProjectReferenceAllowlist are
/// solution-relative project paths (e.g. "CoreKit.Access/CoreKit.Access.csproj").
/// </summary>
internal static class ModuleBoundaryMatrix
{
    /// <summary>
    /// Production module -> the CoreKit assemblies it may reference (compiled-assembly check).
    /// Keys are evaluated assembly names.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> CompiledAssemblyAllowlist =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            // Q-16: shared kernel (phone normalization + currency
            // registry) — pure logic, references nothing.
            ["CoreKit.Shared"] = Array.Empty<string>(),
            ["CoreKit.Identity.Contracts"] = Array.Empty<string>(),
            ["CoreKit.Access.Contracts"] = Array.Empty<string>(),
            ["CoreKit.Tenant.Contracts"] = Array.Empty<string>(),
            ["CoreKit.Subscription.Contracts"] = Array.Empty<string>(),
            ["CoreKit.Store.Contracts"] = new[] { "CoreKit.Delivery.Contracts", "CoreKit.Shared" },
            ["CoreKit.Delivery.Contracts"] = Array.Empty<string>(),
            ["CoreKit.Payments.Contracts"] = Array.Empty<string>(),
            ["CoreKit.Printing.Contracts"] = Array.Empty<string>(),
            ["CoreKit.FeatureFlags.Contracts"] = Array.Empty<string>(),
            ["CoreKit.Notifications.Contracts"] = Array.Empty<string>(),
            ["CoreKit.Catalog.Contracts"] = Array.Empty<string>(),
            ["CoreKit.Orders.Contracts"] = Array.Empty<string>(),
            // FeatureFlags.Contracts joins as the third flag consumer
            // (identity.google_sign_in, owner 2026-12-21): evaluator + key only.
            ["CoreKit.Identity"] = new[] { "CoreKit.Identity.Contracts", "CoreKit.FeatureFlags.Contracts", "CoreKit.Shared" },
            ["CoreKit.Access"] = new[] { "CoreKit.Access.Contracts", "CoreKit.Shared" }, // shared Database options/policy kernel
            ["CoreKit.Tenant"] = new[] { "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.Shared" },
            // FeatureFlags.Contracts joins as the fourth flag consumer
            // (subscription.commission, BILL-04 D-174): evaluator + key only.
            ["CoreKit.Subscription"] = new[] { "CoreKit.Subscription.Contracts", "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.FeatureFlags.Contracts", "CoreKit.Shared" }, // P1: shared IdempotencyFingerprint kernel
            ["CoreKit.Store"] = new[] { "CoreKit.Store.Contracts", "CoreKit.Delivery.Contracts", "CoreKit.Subscription.Contracts", "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.Shared" },
            ["CoreKit.Delivery"] = new[] { "CoreKit.Delivery.Contracts", "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.Shared" },
            // D-149: Payments owns COD lifecycle; contracts-only outward.
            ["CoreKit.Payments"] = new[] { "CoreKit.Payments.Contracts", "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.Shared" }, // P1: shared IdempotencyFingerprint kernel
            // D-173: Printing owns branch print policy + print documents; contracts-only outward.
            // FeatureFlags.Contracts joins as the first flag consumer
            // (printing.enabled, owner 2026-12-20): evaluator + key only.
            ["CoreKit.Printing"] = new[] { "CoreKit.Printing.Contracts", "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.FeatureFlags.Contracts", "CoreKit.Shared" },
            // VER-02: FeatureFlags owns release flags; Subscription.Contracts
            // only to validate the entitlement-dependency key is a known key.
            ["CoreKit.FeatureFlags"] = new[] { "CoreKit.FeatureFlags.Contracts", "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.Subscription.Contracts", "CoreKit.Shared" },
            // Notifications owns push devices/ledger/deliveries; contracts-only
            // outward. FeatureFlags.Contracts for the push_delivery flag,
            // Subscription.Contracts for the push_alerts entitlement reader.
            // Orders/Subscription/Store facts arrive through Integration
            // bridges over Notifications.Contracts ports, never directly.
            ["CoreKit.Notifications"] = new[] { "CoreKit.Notifications.Contracts", "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.FeatureFlags.Contracts", "CoreKit.Subscription.Contracts", "CoreKit.Shared" },
            ["CoreKit.Catalog"] = new[] { "CoreKit.Catalog.Contracts", "CoreKit.Store.Contracts", "CoreKit.Subscription.Contracts", "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.Shared" },
            // Orders (design §7): consumes the other modules' CONTRACTS only —
            // Catalog (validator + published-menu reader), Store (availability /
            // resolvers / public lookup) and Tenant (the current-tenant port its
            // checker/tenant ports mirror). Entitlement arrives composed inside
            // Store's eligibility verdict, so no Subscription.Contracts reference
            // is needed. Never another module's implementation project or DbContext.
            // Access.Contracts joins for IRlsSystemScope only (D-063, B1) —
            // the anonymous public-order entry points enter the system scope,
            // exactly as Store/Catalog's anonymous resolvers already do.
            ["CoreKit.Orders"] = new[]
            {
                "CoreKit.Orders.Contracts", "CoreKit.Catalog.Contracts", "CoreKit.Store.Contracts",
                "CoreKit.Tenant.Contracts", "CoreKit.Access.Contracts", "CoreKit.Delivery.Contracts",
                // B7: Identity.Contracts for IUserContactReader only — staff
                // activity display names, composed through the contract.
                "CoreKit.Identity.Contracts",
                // Q-16: shared phone normalization.
                "CoreKit.Shared",
            },
            ["Dastarkhwan.Integration"] = new[]
            {
                "CoreKit.Identity",
                "CoreKit.Access",
                "CoreKit.Tenant",
                "CoreKit.Subscription",
                "CoreKit.Identity.Contracts",
                "CoreKit.Access.Contracts",
                "CoreKit.Tenant.Contracts",
                "CoreKit.Subscription.Contracts",
                "CoreKit.Store.Contracts",
                "CoreKit.Catalog.Contracts",
                "CoreKit.Orders.Contracts",
                "CoreKit.Delivery.Contracts",
                "CoreKit.Payments.Contracts",
                "CoreKit.Printing.Contracts",
                "CoreKit.FeatureFlags.Contracts",
                "CoreKit.Notifications.Contracts",
            },
        };

    /// <summary>
    /// Project file path (forward slashes, solution-relative) -> the project paths it may reference
    /// (declared/evaluated project-reference check).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> ProjectReferenceAllowlist =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["CoreKit.Shared/CoreKit.Shared.csproj"] = Array.Empty<string>(),
            ["CoreKit.Identity.Contracts/CoreKit.Identity.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Subscription.Contracts/CoreKit.Subscription.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Store.Contracts/CoreKit.Store.Contracts.csproj"] = new[] { "CoreKit.Delivery.Contracts/CoreKit.Delivery.Contracts.csproj", "CoreKit.Shared/CoreKit.Shared.csproj" },
            ["CoreKit.Delivery.Contracts/CoreKit.Delivery.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Payments.Contracts/CoreKit.Payments.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Printing.Contracts/CoreKit.Printing.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.FeatureFlags.Contracts/CoreKit.FeatureFlags.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Notifications.Contracts/CoreKit.Notifications.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Catalog.Contracts/CoreKit.Catalog.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Orders.Contracts/CoreKit.Orders.Contracts.csproj"] = Array.Empty<string>(),
            ["CoreKit.Access/CoreKit.Access.csproj"] = new[] { "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj", "CoreKit.Shared/CoreKit.Shared.csproj" },
            ["CoreKit.Identity/CoreKit.Identity.csproj"] = new[] { "CoreKit.Identity.Contracts/CoreKit.Identity.Contracts.csproj", "CoreKit.FeatureFlags.Contracts/CoreKit.FeatureFlags.Contracts.csproj", "CoreKit.Shared/CoreKit.Shared.csproj" },
            ["CoreKit.Tenant/CoreKit.Tenant.csproj"] = new[]
            {
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                // D-063 (RLS plan §5): contracts-only, for IRlsSystemScope.
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                "CoreKit.Shared/CoreKit.Shared.csproj",
            },
            ["CoreKit.Subscription/CoreKit.Subscription.csproj"] = new[]
            {
                "CoreKit.Subscription.Contracts/CoreKit.Subscription.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                // D-063 (RLS plan §5): contracts-only, for IRlsSystemScope.
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                // BILL-04: fourth feature-flag consumer
                // (subscription.commission): contracts only,
                // evaluator + registry key.
                "CoreKit.FeatureFlags.Contracts/CoreKit.FeatureFlags.Contracts.csproj",
                // P1: shared IdempotencyFingerprint kernel.
                "CoreKit.Shared/CoreKit.Shared.csproj"
            },
            ["CoreKit.Store/CoreKit.Store.csproj"] = new[]
            {
                "CoreKit.Store.Contracts/CoreKit.Store.Contracts.csproj",
                "CoreKit.Delivery.Contracts/CoreKit.Delivery.Contracts.csproj",
                "CoreKit.Subscription.Contracts/CoreKit.Subscription.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                // D-063 (RLS plan §5): contracts-only, for IRlsSystemScope —
                // the anonymous resolver paths enter the system scope (N-11).
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                // Q-16: shared phone/currency kernel.
                "CoreKit.Shared/CoreKit.Shared.csproj"
            },
            ["CoreKit.Delivery/CoreKit.Delivery.csproj"] = new[]
            {
                "CoreKit.Delivery.Contracts/CoreKit.Delivery.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                "CoreKit.Shared/CoreKit.Shared.csproj",
            },
            ["CoreKit.Payments/CoreKit.Payments.csproj"] = new[]
            {
                "CoreKit.Payments.Contracts/CoreKit.Payments.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                // P1: shared IdempotencyFingerprint kernel.
                "CoreKit.Shared/CoreKit.Shared.csproj"
            },
            ["CoreKit.Printing/CoreKit.Printing.csproj"] = new[]
            {
                "CoreKit.Printing.Contracts/CoreKit.Printing.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                // First feature-flag consumer (printing.enabled):
                // contracts only, evaluator + registry key.
                "CoreKit.FeatureFlags.Contracts/CoreKit.FeatureFlags.Contracts.csproj",
                "CoreKit.Shared/CoreKit.Shared.csproj",
            },
            ["CoreKit.FeatureFlags/CoreKit.FeatureFlags.csproj"] = new[]
            {
                "CoreKit.FeatureFlags.Contracts/CoreKit.FeatureFlags.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                // VER-02: entitlement-dependency key validation only.
                "CoreKit.Subscription.Contracts/CoreKit.Subscription.Contracts.csproj",
                "CoreKit.Shared/CoreKit.Shared.csproj",
            },
            ["CoreKit.Notifications/CoreKit.Notifications.csproj"] = new[]
            {
                "CoreKit.Notifications.Contracts/CoreKit.Notifications.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                // push_delivery flag evaluation (second flag consumer).
                "CoreKit.FeatureFlags.Contracts/CoreKit.FeatureFlags.Contracts.csproj",
                // push_alerts entitlement reader + registry key.
                "CoreKit.Subscription.Contracts/CoreKit.Subscription.Contracts.csproj",
                "CoreKit.Shared/CoreKit.Shared.csproj",
            },
            ["CoreKit.Catalog/CoreKit.Catalog.csproj"] = new[]
            {
                "CoreKit.Catalog.Contracts/CoreKit.Catalog.Contracts.csproj",
                "CoreKit.Store.Contracts/CoreKit.Store.Contracts.csproj",
                "CoreKit.Subscription.Contracts/CoreKit.Subscription.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                // D-063 (RLS plan §5): contracts-only, for IRlsSystemScope —
                // the anonymous published-menu reads enter the system scope (N-11).
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                // Q-16: shared currency registry.
                "CoreKit.Shared/CoreKit.Shared.csproj"
            },
            ["CoreKit.Orders/CoreKit.Orders.csproj"] = new[]
            {
                "CoreKit.Orders.Contracts/CoreKit.Orders.Contracts.csproj",
                "CoreKit.Catalog.Contracts/CoreKit.Catalog.Contracts.csproj",
                "CoreKit.Store.Contracts/CoreKit.Store.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                // D-063 (RLS plan §5): contracts-only, for IRlsSystemScope —
                // the anonymous public-order entry points enter the system
                // scope (B1: without it FORCE RLS hides CAT_Menus and every
                // public order refused orders.price_changed).
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                "CoreKit.Delivery.Contracts/CoreKit.Delivery.Contracts.csproj",
                // B7: contracts-only, for IUserContactReader (staff names).
                "CoreKit.Identity.Contracts/CoreKit.Identity.Contracts.csproj",
                // Q-16: shared phone normalization.
                "CoreKit.Shared/CoreKit.Shared.csproj"
            },
            ["Dastarkhwan.Integration/Dastarkhwan.Integration.csproj"] = new[]
            {
                "CoreKit.Identity/CoreKit.Identity.csproj",
                "CoreKit.Access/CoreKit.Access.csproj",
                "CoreKit.Tenant/CoreKit.Tenant.csproj",
                "CoreKit.Subscription/CoreKit.Subscription.csproj",
                "CoreKit.Identity.Contracts/CoreKit.Identity.Contracts.csproj",
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                "CoreKit.Subscription.Contracts/CoreKit.Subscription.Contracts.csproj",
                "CoreKit.Store.Contracts/CoreKit.Store.Contracts.csproj",
                "CoreKit.Catalog.Contracts/CoreKit.Catalog.Contracts.csproj",
                "CoreKit.Orders.Contracts/CoreKit.Orders.Contracts.csproj",
                "CoreKit.Delivery.Contracts/CoreKit.Delivery.Contracts.csproj",
                "CoreKit.Payments.Contracts/CoreKit.Payments.Contracts.csproj",
                "CoreKit.Printing.Contracts/CoreKit.Printing.Contracts.csproj",
                "CoreKit.FeatureFlags.Contracts/CoreKit.FeatureFlags.Contracts.csproj",
                "CoreKit.Notifications.Contracts/CoreKit.Notifications.Contracts.csproj",
            },
            ["Dastarkhwan.Web/Dastarkhwan.Web.csproj"] = new[]
            {
                "CoreKit.Access/CoreKit.Access.csproj",
                "CoreKit.Identity/CoreKit.Identity.csproj",
                "CoreKit.Tenant/CoreKit.Tenant.csproj",
                "CoreKit.Subscription/CoreKit.Subscription.csproj",
                "CoreKit.Store/CoreKit.Store.csproj",
                "CoreKit.Catalog/CoreKit.Catalog.csproj",
                "CoreKit.Orders/CoreKit.Orders.csproj",
                "CoreKit.Delivery/CoreKit.Delivery.csproj",
                "CoreKit.Payments/CoreKit.Payments.csproj",
                "CoreKit.Printing/CoreKit.Printing.csproj",
                "CoreKit.FeatureFlags/CoreKit.FeatureFlags.csproj",
                "CoreKit.Notifications/CoreKit.Notifications.csproj",
                "Dastarkhwan.Integration/Dastarkhwan.Integration.csproj",
                "CoreKit.Identity.Contracts/CoreKit.Identity.Contracts.csproj",
                "CoreKit.Access.Contracts/CoreKit.Access.Contracts.csproj",
                "CoreKit.Tenant.Contracts/CoreKit.Tenant.Contracts.csproj",
                // D-067 (ARCH-8): Web references all five Contracts directly — the
                // symmetric set; Subscription/Store Contracts no longer arrive
                // only transitively through their implementation projects.
                "CoreKit.Subscription.Contracts/CoreKit.Subscription.Contracts.csproj",
                "CoreKit.Store.Contracts/CoreKit.Store.Contracts.csproj",
                "CoreKit.Catalog.Contracts/CoreKit.Catalog.Contracts.csproj",
                "CoreKit.Orders.Contracts/CoreKit.Orders.Contracts.csproj",
                "CoreKit.Delivery.Contracts/CoreKit.Delivery.Contracts.csproj",
                "CoreKit.Payments.Contracts/CoreKit.Payments.Contracts.csproj",
                "CoreKit.Printing.Contracts/CoreKit.Printing.Contracts.csproj",
                "CoreKit.FeatureFlags.Contracts/CoreKit.FeatureFlags.Contracts.csproj",
                "CoreKit.Notifications.Contracts/CoreKit.Notifications.Contracts.csproj",
                "Dastarkhwan.EmailTemplates/Dastarkhwan.EmailTemplates.csproj",
            },
            ["Dastarkhwan.EmailTemplates/Dastarkhwan.EmailTemplates.csproj"] = Array.Empty<string>(),
        };

    /// <summary>
    /// Assembly name -> friend assembly names allowed to see its internals.
    /// Keys are evaluated assembly names; values are friend assembly names.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> InternalsVisibleToAllowlist =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["CoreKit.Access"] = new[] { "CoreKit.Access.Tests" },
            // Google sign-in (2026-12-21): the OIDC test seam
            // (GoogleOidcClient's internal constructor — fake
            // discovery/JWKS + stub token endpoint) is exercised by
            // CoreKit.Identity.Tests only.
            ["CoreKit.Identity"] = new[] { "CoreKit.Identity.Tests" },
        };

    /// <summary>All production module names (evaluated assembly names).</summary>
    public static readonly IReadOnlyList<string> ProductionModules =
        new[]
        {
            "CoreKit.Shared",
            "CoreKit.Identity.Contracts",
            "CoreKit.Identity",
            "CoreKit.Access.Contracts",
            "CoreKit.Access",
            "CoreKit.Tenant.Contracts",
            "CoreKit.Tenant",
            "CoreKit.Subscription.Contracts",
            "CoreKit.Subscription",
            "CoreKit.Store.Contracts",
            "CoreKit.Store",
            "CoreKit.Catalog.Contracts",
            "CoreKit.Catalog",
            "CoreKit.Orders.Contracts",
            "CoreKit.Orders",
            "CoreKit.Delivery.Contracts",
            "CoreKit.Delivery",
            "CoreKit.Payments.Contracts",
            "CoreKit.Payments",
            "CoreKit.Printing.Contracts",
            "CoreKit.Printing",
            "CoreKit.FeatureFlags.Contracts",
            "CoreKit.FeatureFlags",
            "CoreKit.Notifications.Contracts",
            "CoreKit.Notifications",
            "Dastarkhwan.Integration",
        };

    /// <summary>All production module project paths, solution-relative forward-slash.</summary>
    /// <remarks>Sourced from SolutionInventory (canonical classification) to prevent drift.</remarks>
    public static readonly IReadOnlyList<string> ProductionModuleProjectPaths = SolutionInventory.ProductionModules;

    /// <summary>Application composition root and host-support project paths, solution-relative forward-slash.</summary>
    /// <remarks>Sourced from SolutionInventory (canonical classification) to prevent drift.</remarks>
    public static readonly IReadOnlyList<string> CompositionRoots = SolutionInventory.CompositionRoots;

    /// <summary>All test project names (evaluated assembly names), sourced from
    /// SolutionInventory.ExpectedTestAssemblyNames to prevent drift.</summary>
    public static readonly IReadOnlyList<string> TestProjects =
        SolutionInventory.ExpectedTestAssemblyNames.Values.ToList();

}
