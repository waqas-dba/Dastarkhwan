using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// A-02 architecture pins (D-134), in the ST-08 source-scan precedent:
/// (A) the StoreQrs set (no TenantId, no query filter — the fourth
///     sanctioned exception) is queried only from the anchored files: the
///     management service partial, the resolver, and the DbContext
///     configuration. The lifecycle hooks live in that same service
///     partial, so the status funnels never touch the set directly;
/// (B) IStoreQrResolver is consumed by Integration in exactly one place
///     (the anonymous resolve endpoint in StoreEndpointExtensions.cs);
/// (C) token/hash material appears in no contract DTO except
///     IssueStoreQrResult.RawToken;
/// (D) QRCoder is referenced by NO CoreKit project (Integration only);
/// (E) the live model carries STO_StoreQrs with its check constraints,
///     partial uniques and FK delete behaviours as designed (the committed
///     snapshot's parity with this model is MigrationSnapshotTests' job).
/// </summary>
public sealed class StoreStoreQrArchitectureTests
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

    private static IEnumerable<string> ProductionFiles(string projectDir)
        => Directory
            .EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    [Fact]
    public void The_store_qr_entity_stores_only_a_token_hash()
    {
        var properties = typeof(StoreQr).GetProperties();
        Assert.Contains(properties, p => p.Name == "TokenHash");
        var tokenLike = properties
            .Where(p => p.Name.Contains("Token", StringComparison.Ordinal) && p.Name != "TokenHash")
            .Select(p => p.Name)
            .ToArray();
        Assert.True(tokenLike.Length == 0,
            $"StoreQr must never gain a raw-token property: {string.Join(", ", tokenLike)}");
        var strings = properties.Where(p => p.PropertyType == typeof(string)).Select(p => p.Name).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { "RevocationReason", "TokenHash" }, strings);
    }

    [Fact]
    public void The_store_qrs_set_is_queried_only_from_the_service_partial_the_resolver_and_the_context()
    {
        var storeDir = Path.Combine(RepoRoot().FullName, "CoreKit.Store");
        var patterns = new[] { ".StoreQrs", "Set<StoreQr" };
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.Combine("Persistence", "StoreDbContext.cs"),
            Path.Combine("Services", "StoreService.StoreQrs.cs"),
            Path.Combine("Services", "StoreResolver.cs"),
            Path.Combine("Services", "StoreService.Purge.cs") // F-04 tenant purge
        };
        var offenders = ProductionFiles(storeDir)
            .Where(path => patterns.Any(p => File.ReadAllText(path).Contains(p, StringComparison.Ordinal)))
            .Select(path => Path.GetRelativePath(storeDir, path))
            .Where(rel => !allowed.Contains(rel))
            .ToArray();
        Assert.True(offenders.Length == 0,
            $"StoreQrs set accessed outside the anchored files: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Integration_consumes_the_store_qr_resolver_only_in_the_endpoint_file()
    {
        var integrationDir = Path.Combine(RepoRoot().FullName, "Dastarkhwan.Integration");
        var consumers = ProductionFiles(integrationDir)
            .Where(path => File.ReadAllText(path).Contains("IStoreQrResolver", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(integrationDir, path))
            .ToArray();
        Assert.Equal(new[] { Path.Combine("Endpoints", "StoreEndpointExtensions.cs") }, consumers);
        // And the resolve mapping hands the handler ONLY that interface:
        // the mapping method's own text names no tenant-plane service.
        var endpointFile = File.ReadAllText(Path.Combine(integrationDir, "Endpoints", "StoreEndpointExtensions.cs"));
        var start = endpointFile.IndexOf("MapStoreQrResolution", StringComparison.Ordinal);
        Assert.True(start >= 0, "MapStoreQrResolution must exist in StoreEndpointExtensions.cs");
        var methodText = endpointFile[start..];
        var end = methodText.IndexOf("ComposePayloadUrl", StringComparison.Ordinal);
        if (end > 0) methodText = methodText[..end];
        Assert.DoesNotContain("IStoreService", methodText, StringComparison.Ordinal);
    }

    [Fact]
    public void Token_material_appears_in_no_dto_except_the_issue_result()
    {
        foreach (var type in new[] { typeof(StoreQrDto), typeof(StoreQrContextDto) })
        {
            var offenders = type.GetProperties()
                .Where(p => p.Name.Contains("Token", StringComparison.Ordinal)
                            || p.Name.Contains("Hash", StringComparison.Ordinal))
                .Select(p => p.Name).ToArray();
            Assert.True(offenders.Length == 0,
                $"{type.Name} must never carry token material: {string.Join(", ", offenders)}");
        }
        Assert.Contains(typeof(IssueStoreQrResult).GetProperties(), p => p.Name == "RawToken");
        // The contracts source names TokenHash nowhere: the hash is a
        // storage fact of the Store module, never a contract concept.
        var contracts = File.ReadAllText(Path.Combine(
            RepoRoot().FullName, "CoreKit.Store.Contracts", "StoreContracts.cs"));
        Assert.DoesNotContain("TokenHash", contracts, StringComparison.Ordinal);
    }

    [Fact]
    public void QrCoder_is_referenced_by_no_corekit_project()
    {
        var root = RepoRoot().FullName;
        var offenders = Directory
            .EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => File.ReadAllText(path).Contains("QRCoder", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path))
            .ToArray();
        Assert.Equal(new[] { Path.Combine("Dastarkhwan.Integration", "Dastarkhwan.Integration.csproj") }, offenders);
    }

    [Fact]
    public void The_live_model_carries_the_store_qrs_table_as_designed()
    {
        var options = new DbContextOptionsBuilder<StoreDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new StoreDbContext(options);
        IModel model = db.GetService<IDesignTimeModel>().Model;
        var entity = model.FindEntityType(typeof(StoreQr));
        Assert.NotNull(entity);
        Assert.Equal("STO_StoreQrs", entity!.GetTableName());

        var checks = entity.GetCheckConstraints().Select(c => c.Name).ToHashSet();
        Assert.Contains("CK_STO_StoreQrs_Status", checks);
        Assert.Contains("CK_STO_StoreQrs_Scope", checks);
        Assert.Contains("CK_STO_StoreQrs_TokenHashLength", checks);
        Assert.Contains("CK_STO_StoreQrs_ScopePairing", checks);

        // UNIQUE(TokenHash) + the two scope partial uniques.
        var indexes = entity.GetIndexes().ToArray();
        Assert.Contains(indexes, i => i.IsUnique
            && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "TokenHash" }));
        Assert.Contains(indexes, i => i.IsUnique
            && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "StoreId" })
            && (i.GetFilter() ?? "").Contains("'Store'"));
        Assert.Contains(indexes, i => i.IsUnique
            && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "BranchId" })
            && (i.GetFilter() ?? "").Contains("'Branch'"));

        // FK delete behaviours: Store Cascade, Branch Restrict.
        var fks = entity.GetForeignKeys().ToArray();
        Assert.Contains(fks, f => f.Properties.Select(p => p.Name).SequenceEqual(new[] { "StoreId" })
            && f.DeleteBehavior == DeleteBehavior.Cascade);
        // F-06: branch FK is composite (StoreId, BranchId) so a branch-scope
        // QR can never name another store's branch.
        Assert.Contains(fks, f => f.Properties.Select(p => p.Name).SequenceEqual(new[] { "StoreId", "BranchId" })
            && f.DeleteBehavior == DeleteBehavior.Restrict);
    }
}
