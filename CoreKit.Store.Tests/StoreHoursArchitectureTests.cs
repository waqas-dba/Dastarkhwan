using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-06 architecture pins (security pass S-1/S-2, the ST-02 source-scan
/// precedent): the hours tables carry no TenantId and no query filter, so the
/// ONLY thing keeping them tenant-safe is that every access is anchored on a
/// branch row resolved inside the caller's tenant scope. These scans pin that
/// discipline to the two files allowed to touch the hours DbSets — the service
/// (after BranchRowAsync) and the resolver (after its explicit-tenant branch
/// resolution) — and pin that only the sanctioned QR-validation endpoint file
/// consumes IStoreAvailability in Integration: STR-SEC-017's grep-audit,
/// brought forward because ST-09 is the surface most likely to misuse the
/// verdict contract.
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
    public void Only_the_qr_validation_endpoint_consumes_the_availability_contract()
    {
        var integrationDir = Path.Combine(RepoRoot().FullName, "Dastarkhwan.Integration");
        var consumers = Directory
            .EnumerateFiles(integrationDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => File.ReadAllText(path).Contains("IStoreAvailability", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(integrationDir, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        // E-09 deliberate consumer: MapStoreQrValidation passes only the
        // tenant/branch ids from the resolved table-token context (never
        // request data) and returns coarse open/closed + next opening.
        // Any additional Integration consumer must be reviewed and pinned
        // here explicitly (STR-SEC-017).
        Assert.Equal(
            new[] { Path.Combine("Endpoints", "StoreEndpointExtensions.cs") },
            consumers);
    }
}
