using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// Theme F (D-059, API-2 + API-3) — the cross-module error-envelope pin.
/// Before D-059 the platform emitted three to four incompatible
/// ProblemDetails shapes; the canonical contract is the Identity/Access/
/// Tenant shape (type urn:corekit:{module}:error:{code}, a generic title,
/// the machine code in the errorCode extension, a traceId extension, no
/// instance). These source scans — the ST-08/ST-09 precedent, at the level
/// this suite can honestly support — make a divergent producer fail the
/// build wherever it grows: every Results.Problem producer must carry the
/// canonical keys and type convention, the old Subscription/Store "code"
/// extension key must exist nowhere in production code, and Tenant's
/// hard-coded instance: "/" (API-3) must never return.
/// </summary>
public sealed class ErrorEnvelopeConvergenceTests
{
    private static IEnumerable<string> ProductionFiles()
    {
        var projects = SolutionInventory.ProductionModules
            .Concat(SolutionInventory.CompositionRoots)
            .Select(p => p[..p.LastIndexOf('/')]);

        foreach (var project in projects)
        {
            var dir = Path.Combine(SolutionInventory.SolutionDir, project);
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                    || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                    || file.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"))
                    continue;
                yield return file;
            }
        }
    }

    private static List<(string File, string Source)> ProblemProducers()
        => ProductionFiles()
            .Select(f => (File: f, Source: File.ReadAllText(f)))
            .Where(x => x.Source.Contains("Results.Problem(", StringComparison.Ordinal))
            .ToList();

    [Fact]
    public void Every_problem_producer_emits_the_canonical_errorCode_and_traceId_extensions()
    {
        var producers = ProblemProducers();
        Assert.NotEmpty(producers);

        var offenders = producers
            .Where(x => !x.Source.Contains("[\"errorCode\"]", StringComparison.Ordinal)
                        || !x.Source.Contains("[\"traceId\"]", StringComparison.Ordinal))
            .Select(x => Path.GetRelativePath(SolutionInventory.SolutionDir, x.File))
            .ToArray();

        Assert.True(offenders.Length == 0,
            $"Every Results.Problem producer must emit the canonical errorCode + traceId extensions (D-059). Offenders: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Every_problem_producer_uses_the_urn_corekit_type_convention()
    {
        var offenders = ProblemProducers()
            .Where(x => !x.Source.Contains("urn:corekit:", StringComparison.Ordinal))
            .Select(x => Path.GetRelativePath(SolutionInventory.SolutionDir, x.File))
            .ToArray();

        Assert.True(offenders.Length == 0,
            $"Every Results.Problem producer must set type urn:corekit:{{module}}:error:{{code}} (D-059). Offenders: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void No_production_file_uses_the_divergent_code_extension_key()
    {
        var offenders = ProductionFiles()
            .Where(f => File.ReadAllText(f).Contains("[\"code\"]", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(SolutionInventory.SolutionDir, f))
            .ToArray();

        Assert.True(offenders.Length == 0,
            $"The pre-D-059 Subscription/Store 'code' extension key must not reappear; the canonical key is 'errorCode'. Offenders: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void No_production_file_hard_codes_instance_slash()
    {
        var offenders = ProductionFiles()
            .Where(f => File.ReadAllText(f).Contains("instance: \"/\"", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(SolutionInventory.SolutionDir, f))
            .ToArray();

        Assert.True(offenders.Length == 0,
            $"API-3: no producer may hard-code instance: \"/\" — the canonical envelope omits instance. Offenders: {string.Join(", ", offenders)}");
    }
}
