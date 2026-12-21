using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// P2-2 source pins (Notifications/FCM re-review): the
/// allowing-suspended membership/access reads and the
/// HasFeatureForNotificationsAsync entitlement leg exist ONLY so a
/// suspended/lapsed business still receives billing and
/// account-safety push. They deliberately bypass the suspended-
/// tenant refusal every other path enforces, so their caller set
/// is pinned exactly: production callers are the Notifications
/// module, the tenant-resolution middleware (its own narrow
/// notifications-route leg), and the Integration membership
/// provider bridging Tenant into Access. Any new production file
/// naming them fails here and must be reviewed as a widening of
/// the suspended-tenant bypass, not slipped in as a convenience
/// read. Declarations and the owning implementations are listed
/// explicitly; test projects are out of scope (fakes and the
/// suites that exercise these seams legitimately name them).
/// </summary>
public sealed class NotificationsSuspendedCallerPinTests
{
    /// <summary>Production files allowed to name an
    /// *AllowingSuspended* member: declarations, owning
    /// implementations, and the three pinned caller sites.</summary>
    private static readonly IReadOnlySet<string> AllowingSuspendedAllowlist =
        new HashSet<string>(StringComparer.Ordinal)
        {
            // Declarations.
            "CoreKit.Access.Contracts/AccessMembership.cs",
            "CoreKit.Access.Contracts/IAccessService.cs",
            "CoreKit.Tenant.Contracts/ITenantMembershipReader.cs",
            // Owning implementations (internal delegation only).
            "CoreKit.Access/Services/AccessMembership.cs",
            "CoreKit.Access/Services/AccessService.cs",
            "CoreKit.Tenant/Services/TenantMembershipReader.cs",
            // Pinned callers: Notifications, middleware, Integration provider.
            "CoreKit.Notifications/Services/RecipientResolver.cs",
            "CoreKit.Tenant/Resolution/TenantResolutionMiddleware.cs",
            "Dastarkhwan.Integration/Membership/TenantScopeMembershipProvider.cs",
        };

    /// <summary>Production files allowed to name the narrow
    /// Notifications entitlement leg: its declaration, the real
    /// reader, and the Notifications eligibility rule.</summary>
    private static readonly IReadOnlySet<string> NotificationsLegAllowlist =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "CoreKit.Subscription.Contracts/SubscriptionContracts.cs",
            "CoreKit.Subscription/Services/SubscriptionEntitlementReader.cs",
            "CoreKit.Notifications/Services/PushEligibility.cs",
        };

    private static IEnumerable<(string Relative, string Source)> ProductionSources()
    {
        var projectDirs = SolutionInventory.ProductionModules
            .Concat(SolutionInventory.CompositionRoots)
            .Select(path => Path.GetDirectoryName(path)!)
            .Distinct(StringComparer.Ordinal);
        foreach (var projectDir in projectDirs)
        {
            var root = Path.Combine(
                SolutionInventory.SolutionDir,
                projectDir.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(Directory.Exists(root),
                $"Expected production project directory is missing: {root}");
            foreach (var file in Directory
                .EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                               && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
            {
                var relative = Path.GetRelativePath(SolutionInventory.SolutionDir, file)
                    .Replace(Path.DirectorySeparatorChar, '/');
                yield return (relative, File.ReadAllText(file));
            }
        }
    }

    private static void AssertPinned(
        string pattern, IReadOnlySet<string> allowlist, string seam)
    {
        var violations = new List<string>();
        var hits = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (relative, source) in ProductionSources())
        {
            if (!Regex.IsMatch(source, pattern, RegexOptions.None))
                continue;
            hits.Add(relative);
            if (!allowlist.Contains(relative))
                violations.Add(
                    $"{relative} names {seam} outside the pinned caller set. " +
                    "This seam bypasses the suspended/lapsed refusal for " +
                    "Notifications billing/security push only; a new caller " +
                    "is a widening that needs explicit review.");
        }

        Assert.True(violations.Count == 0,
            $"Unpinned {seam} use detected:{Environment.NewLine}" +
            string.Join(Environment.NewLine, violations));

        // Non-vacuous: every allowlisted file still names the seam,
        // so the scan is reading the sources it claims to fence and
        // a stale allowlist entry cannot mask a moved caller.
        foreach (var allowed in allowlist)
            Assert.True(hits.Contains(allowed),
                $"Scan found no {seam} use in allowlisted {allowed} — " +
                "the pin is stale or the scan is not reading production sources.");
    }

    [Fact]
    public void Allowing_suspended_callers_are_notifications_middleware_and_integration_provider_only()
        => AssertPinned(
            @"\b\w*AllowingSuspended\w*\b",
            AllowingSuspendedAllowlist,
            "an *AllowingSuspended* member");

    [Fact]
    public void Notifications_entitlement_leg_callers_are_notifications_only()
        => AssertPinned(
            @"\bHasFeatureForNotificationsAsync\b",
            NotificationsLegAllowlist,
            "HasFeatureForNotificationsAsync");
}
