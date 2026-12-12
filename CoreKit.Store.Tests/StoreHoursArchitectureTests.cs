using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-06 architecture pins (security pass S-1/S-2, the ST-02 source-scan
/// precedent): the hours tables carry no TenantId and no query filter, so the
/// ONLY thing keeping them tenant-safe is that every access is anchored on a
/// branch row resolved inside the caller's tenant scope. These scans pin that
/// discipline to the two files allowed to touch the hours DbSets — the service
/// (after BranchRowAsync) and the resolver (after its explicit-tenant branch
/// resolution) — and pin that no Integration endpoint consumes
/// IStoreAvailability yet: STR-SEC-017's grep-audit, brought forward because
/// ST-09 is the surface most likely to misuse the verdict contract.
/// </summary>
public sealed class StoreHoursArchitectureTests
{
    private static DirectoryInfo RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !(Directory.Exists(Path.Combine(dir.FullName, "CoreKit.Store"))
                    && Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Integration"))))
            dir = dir.Parent;
        Assert.True(dir is not null,
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        return dir!;
    }

    [Fact]
    public void Hours_dbsets_are_touched_only_by_the_service_and_the_resolver()
    {
        var storeDir = Path.Combine(RepoRoot().FullName, "CoreKit.Store");
        var patterns = new[] { ".BranchHours", ".BranchSpecialHours", "Set<BranchHours", "Set<BranchSpecialHours" };
        // Allow-list by repo-relative path, not bare filename: a future file
        // that merely shares one of these names elsewhere earns no exemption.
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.Combine("Persistence", "StoreDbContext.cs"),
            Path.Combine("Services", "StoreService.Hours.cs"),
            Path.Combine("Services", "StoreResolver.cs"),
            // F-04 purge + C-A05 completeness: service partials anchored on
            // tenant-scoped branch/store rows like the hours partial.
            Path.Combine("Services", "StoreService.Purge.cs"),
            Path.Combine("Services", "StoreService.Completeness.cs")
        };
        var offenders = Directory
            .EnumerateFiles(storeDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => patterns.Any(p => File.ReadAllText(path).Contains(p, StringComparison.Ordinal)))
            .Select(path => Path.GetRelativePath(storeDir, path))
            .Where(rel => !allowed.Contains(rel))
            .ToArray();
        Assert.True(offenders.Length == 0,
            $"Hours DbSets accessed outside the anchored files: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void No_integration_code_consumes_the_availability_contract_yet()
    {
        var integrationDir = Path.Combine(RepoRoot().FullName, "Dastarkhwan.Integration");
        var consumers = Directory
            .EnumerateFiles(integrationDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => File.ReadAllText(path).Contains("IStoreAvailability", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(integrationDir, path))
            .ToArray();
        Assert.True(consumers.Length == 0,
            $"IStoreAvailability must stay a trusted server-side contract until ST-09 wires it deliberately (STR-SEC-017): {string.Join(", ", consumers)}");
    }
}
