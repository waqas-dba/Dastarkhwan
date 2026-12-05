using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-07 architecture pins (the ST-02/ST-06 source-scan precedent):
/// (A) the D-048 fencing rule, completed — Subscription's entitlement reader is
/// called from exactly ONE file in CoreKit.Store, the gate; the ST-02 pin only
/// banned the conflating numeric-limit member, so a future service or resolver
/// could have called the reader directly and silently bypassed the gate's
/// fail-closed mapping and scope memoisation. The scan matches the bare member
/// name, so even a doc-comment reference outside the gate fails it.
/// (B) the ordering.* entitlement keys exist as literals ONLY in the contracts
/// file that defines the StoreFeatureKeys constants: every consumer references
/// the constant, so the channel→key mapping has exactly one spelling and the
/// service test that pins the mapping cannot be quietly routed around.
/// </summary>
public sealed class StoreChannelArchitectureTests
{
    private static DirectoryInfo RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !(Directory.Exists(Path.Combine(dir.FullName, "CoreKit.Store"))
                    && Directory.Exists(Path.Combine(dir.FullName, "CoreKit.Store.Contracts"))))
            dir = dir.Parent;
        Assert.True(dir is not null,
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        return dir!;
    }

    private static IEnumerable<string> ProductionFiles(string projectDir)
        => Directory
            .EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    [Fact]
    public void The_entitlement_reader_is_called_only_from_the_gate()
    {
        var storeDir = Path.Combine(RepoRoot().FullName, "CoreKit.Store");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.Combine("Services", "StoreEntitlementGate.cs")
        };
        var offenders = ProductionFiles(storeDir)
            .Where(path => File.ReadAllText(path).Contains("GetEntitlementAsync", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(storeDir, path))
            .Where(rel => !allowed.Contains(rel))
            .ToArray();
        Assert.True(offenders.Length == 0,
            $"GetEntitlementAsync must stay behind StoreEntitlementGate (D-048 fencing): {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Ordering_keys_are_literals_only_in_the_contracts_constants()
    {
        var root = RepoRoot().FullName;
        var offenders = new List<string>();
        foreach (var project in new[] { "CoreKit.Store", "CoreKit.Store.Contracts" })
        {
            var dir = Path.Combine(root, project);
            offenders.AddRange(ProductionFiles(dir)
                .Where(path => File.ReadAllText(path).Contains("\"ordering.", StringComparison.Ordinal))
                .Select(path => Path.Combine(project, Path.GetRelativePath(dir, path))));
        }
        var allowed = Path.Combine("CoreKit.Store.Contracts", "StoreContracts.cs");
        var unexpected = offenders.Where(path => path != allowed).ToArray();
        Assert.True(unexpected.Length == 0,
            $"ordering.* keys must be referenced through StoreFeatureKeys constants only: {string.Join(", ", unexpected)}");
        Assert.Contains(allowed, offenders); // the constants themselves exist
    }
}

