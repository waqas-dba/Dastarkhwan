using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// P3 SWEEP-2 (D-067) source pins for ARCH-5 and ARCH-8.
///
/// ARCH-5: a module's EF DbContext is that module's private persistence
/// surface. The compiled-assembly and project-reference fences in
/// ModuleBoundaryMatrix stop a module from REFERENCING another module's
/// implementation assembly, but nothing stopped source in an allowed
/// assembly (or a future reference widening) from NAMING another module's
/// DbContext type. This scan pins the current, correct state: outside a
/// context's owning project, only the composition roots (Dastarkhwan.Web,
/// which wires DI/migrations/health, and Dastarkhwan.Integration, the
/// composition layer) may name it — mirroring the ST-02/ST-06 anchored
/// source scans in the Store suite. Test projects are out of scope: suites
/// legitimately construct the contexts they test.
///
/// Web assembly-level fencing is deliberately NOT added to
/// ModuleBoundaryTests: the harness's CompiledAssemblyAllowlist keys are
/// exactly SolutionInventory's production modules, and Web is classified
/// there as a composition root, already fenced in both Debug and Release
/// by the evaluated project-reference allowlist
/// (ProjectReferenceBoundaryTests.Every_evaluated_reference_is_allowed
/// covers composition roots). Loading the Sdk.Web host assembly into this
/// test host would require this project to reference the web host and its
/// ASP.NET Core framework graph solely to re-check, at the assembly level,
/// a reference set the MSBuild evaluation already pins exactly. The
/// project-reference fence plus this source scan is the proportionate
/// fence; D-067 records the reasoning.
///
/// ARCH-8: Web references all eleven module Contracts directly (the
/// symmetric set); the pin below fails if any one of them is dropped back
/// to transitive-only arrival.
/// </summary>
public sealed class CrossModuleDbContextSourceScanTests
{
    /// <summary>DbContext type name -> the project directory that owns it.</summary>
    private static readonly IReadOnlyDictionary<string, string> ContextOwners =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["IdentityDbContext"] = "CoreKit.Identity",
            ["AccessDbContext"] = "CoreKit.Access",
            ["TenantDbContext"] = "CoreKit.Tenant",
            ["SubscriptionDbContext"] = "CoreKit.Subscription",
            ["StoreDbContext"] = "CoreKit.Store",
            ["CatalogDbContext"] = "CoreKit.Catalog",
            ["OrdersDbContext"] = "CoreKit.Orders",
            ["DeliveryDbContext"] = "CoreKit.Delivery",
            ["PaymentsDbContext"] = "CoreKit.Payments",
            ["PrintingDbContext"] = "CoreKit.Printing",
            ["FeatureFlagsDbContext"] = "CoreKit.FeatureFlags",
            ["NotificationsDbContext"] = "CoreKit.Notifications",
        };

    /// <summary>Composition roots allowed to name any module's DbContext.</summary>
    private static readonly string[] CompositionRootDirs = { "Dastarkhwan.Web", "Dastarkhwan.Integration" };

    /// <summary>Every production project directory (modules + composition roots).</summary>
    private static readonly string[] ProductionProjectDirs =
    {
        "CoreKit.Shared",
        "CoreKit.Identity", "CoreKit.Identity.Contracts",
        "CoreKit.Access", "CoreKit.Access.Contracts",
        "CoreKit.Tenant", "CoreKit.Tenant.Contracts",
        "CoreKit.Subscription", "CoreKit.Subscription.Contracts",
        "CoreKit.Store", "CoreKit.Store.Contracts",
        "CoreKit.Catalog", "CoreKit.Catalog.Contracts",
        "CoreKit.Orders", "CoreKit.Orders.Contracts",
        "CoreKit.Delivery", "CoreKit.Delivery.Contracts",
        "CoreKit.Payments", "CoreKit.Payments.Contracts",
        "CoreKit.Printing", "CoreKit.Printing.Contracts",
        "CoreKit.FeatureFlags", "CoreKit.FeatureFlags.Contracts",
        "CoreKit.Notifications", "CoreKit.Notifications.Contracts",
        "Dastarkhwan.Integration", "Dastarkhwan.Web",
    };

    private static IEnumerable<string> ProductionFiles(string projectDir)
    {
        var root = Path.Combine(SolutionInventory.SolutionDir, projectDir);
        Assert.True(Directory.Exists(root), $"Expected production project directory is missing: {root}");
        return Directory
            .EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
    }

    [Fact]
    public void No_production_source_outside_the_owner_and_composition_roots_names_a_modules_dbcontext()
    {
        var violations = new List<string>();
        var ownerHits = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var projectDir in ProductionProjectDirs)
        {
            foreach (var file in ProductionFiles(projectDir))
            {
                var source = File.ReadAllText(file);
                foreach (var (context, owner) in ContextOwners)
                {
                    if (!Regex.IsMatch(source, $@"\b{context}\b", RegexOptions.None))
                        continue;

                    if (string.Equals(projectDir, owner, StringComparison.Ordinal))
                    {
                        ownerHits[context] = ownerHits.GetValueOrDefault(context) + 1;
                        continue;
                    }

                    if (CompositionRootDirs.Contains(projectDir, StringComparer.Ordinal))
                        continue;

                    violations.Add(
                        $"{Path.GetRelativePath(SolutionInventory.SolutionDir, file)} names {context}, " +
                        $"which belongs to {owner}. A module's DbContext is private to that module; " +
                        "only its owner and the composition roots (Web/Integration) may name it.");
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"Cross-module DbContext use detected:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");

        // The scan must not be vacuous: every context is named inside its own
        // project today (its declaration, factory, configurator and migrations).
        foreach (var context in ContextOwners.Keys)
            Assert.True(ownerHits.GetValueOrDefault(context) > 0,
                $"Scan found no use of {context} inside its owning project — the scan is not reading the sources it claims to fence.");
    }

    [Fact]
    public void Web_references_all_twelve_module_contracts_directly()
    {
        var webProjectPath = Path.Combine(SolutionInventory.SolutionDir, "Dastarkhwan.Web", "Dastarkhwan.Web.csproj");
        Assert.True(File.Exists(webProjectPath), $"Expected Web project file is missing: {webProjectPath}");
        var webProject = File.ReadAllText(webProjectPath);

        var contracts = new[]
        {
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
        };

        // Direct references in the project file (ARCH-8's symmetric set)…
        foreach (var contract in contracts)
            Assert.Contains(
                $@"ProjectReference Include=""..\{contract}\{contract}.csproj""",
                webProject, StringComparison.Ordinal);

        // …and the same twelve in the boundary matrix's Web row, so the
        // evaluated-reference fence and the project file cannot drift apart.
        var allowed = ModuleBoundaryMatrix.ProjectReferenceAllowlist["Dastarkhwan.Web/Dastarkhwan.Web.csproj"];
        foreach (var contract in contracts)
            Assert.Contains($"{contract}/{contract}.csproj", allowed);
    }
}
