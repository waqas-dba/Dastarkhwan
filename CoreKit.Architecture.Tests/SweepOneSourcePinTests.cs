using System;
using System.IO;
using System.Linq;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// P3 SWEEP-1 (D-066) source pins for the API items whose fix is wiring, not
/// behaviour a unit suite can execute: API-4 (endpoint-level authorization on
/// the platform Identity users endpoints), API-6 (the Web host's global
/// request-size ceiling) and API-8(iv) (platform reads partitioned separately
/// from platform writes in the rate limiter). Each pin reads the production
/// source and fails if the wiring is removed or weakened — the ST-02/ST-06
/// source-scan precedent, at the level these suites can honestly support.
/// </summary>
public sealed class SweepOneSourcePinTests
{
    private static string ReadProduction(params string[] segments)
    {
        var path = Path.Combine(new[] { SolutionInventory.SolutionDir }.Concat(segments).ToArray());
        Assert.True(File.Exists(path), $"Expected production file is missing: {path}");
        return File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static int Count(string source, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    [Fact]
    public void Platform_identity_users_endpoints_carry_endpoint_level_authorization()
    {
        var source = ReadProduction("CoreKit.Identity", "Endpoints", "IdentityEndpointExtensions.cs");

        // The users group requires an authenticated caller at the endpoint layer…
        Assert.Contains("users.RequireAuthorization()", source, StringComparison.Ordinal);
        // …and every one of the ten endpoints checks its own operation through
        // the host authorizer: read ×4 (list, audit — T4-05, get,
        // deletion-requests list — B-21(b)/D-128), create ×1, update ×3
        // (update, MFA reset, enrollment-token issuance — the operations the
        // services themselves check), delete ×2 (delete, deletion execute —
        // B-21(b)/D-128).
        Assert.Equal(4, Count(source, "RequireIdentityAdminOperation(IdentityAdminOperation.ReadUsers)"));
        Assert.Equal(1, Count(source, "RequireIdentityAdminOperation(IdentityAdminOperation.CreateUsers)"));
        Assert.Equal(3, Count(source, "RequireIdentityAdminOperation(IdentityAdminOperation.UpdateUsers)"));
        Assert.Equal(2, Count(source, "RequireIdentityAdminOperation(IdentityAdminOperation.DeleteUsers)"));
        // The gate resolves the authorizer port, never a concrete host type.
        Assert.Contains("GetRequiredService<IIdentityAdminAuthorizer>()", source, StringComparison.Ordinal);
    }

    [Fact]
    public void The_web_host_sets_a_global_request_size_ceiling()
    {
        var source = ReadProduction("Dastarkhwan.Web", "Program.cs");
        // API-6: 1 MB global Kestrel ceiling (the recorded D-066 value).
        Assert.Contains("options.Limits.MaxRequestBodySize = 1_048_576", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Platform_reads_are_rate_limited_separately_from_platform_writes()
    {
        var source = ReadProduction("Dastarkhwan.Web", "Composition", "ServiceComposition.cs");
        // API-8(iv): reads partition separately at the higher limit; writes
        // keep the standing 20/min.
        Assert.Contains("\"platform-read:{actor}\"", source, StringComparison.Ordinal);
        Assert.Contains("PermitLimit = 120", source, StringComparison.Ordinal);
        Assert.Contains("\"platform-write:{actor}\"", source, StringComparison.Ordinal);
        Assert.Contains("PermitLimit = 20", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Media_endpoints_gate_tenant_scope_only_R01()
    {
        var source = ReadProduction("Dastarkhwan.Web", "Media", "MediaEndpoints.cs");
        // Upload/import-url/private-read/delete all use the tenant-only
        // guard; the ambient checker survives only for the
        // platform-reviewer leg.
        Assert.Equal(2, Count(source, "HasTenantPermissionAsync(required, fresh: true"));
        // Private read is purpose-scoped (media lifecycle): known
        // proofs and legacy PDFs read under subscription.view/
        // submit only; legacy unknown-purpose IMAGES also read
        // under store.manage/catalog.manage (cleanup legs, the
        // same store/catalog-or-proof set list/rename/delete
        // apply to legacy images).
        Assert.Equal(4, Count(source, "tenantPermissions.HasTenantPermissionAsync("));
        // 17 = upload + import-url gates (required, fresh, tenant-only;
        // food-editor Concept A link copy is gated exactly like upload)
        // + delete's store/catalog/subscription tenant-only legs +
        // MVP-03 usage read's store.view/store.manage/catalog.manage/
        // subscription.view legs + media-lifecycle library list's
        // store.manage/catalog.manage/subscription submit/view legs
        // + Phase A rename's purpose-permission legs (resolved
        // permission, plus legacy store/catalog/proof fallback);
        // every one is the tenant-only guard (R-01).
        Assert.Equal(17, Count(source, "permissions.HasTenantPermissionAsync("));
        Assert.DoesNotContain("HasPermissionAsync(\"catalog.manage\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("HasFreshPermissionAsync(\"catalog.manage\"", source, StringComparison.Ordinal);
        Assert.Contains("HasPlatformPermissionAsync(\"platform.subscriptions.manage\"", source, StringComparison.Ordinal);
        // Media review: upload + import-url + library list (expensive
        // reference scan) + delete + Phase A rename all carry the
        // tenant.write rate limit; none of the five may silently
        // lose it.
        Assert.Equal(5, Count(source, "RequireRateLimiting(\"tenant.write\")"));
    }

    [Fact]
    public void Branch_assignable_members_picker_no_contacts_R02()
    {
        var source = ReadProduction("Dastarkhwan.Integration", "Endpoints", "BranchAccessEndpointExtensions.cs");
        Assert.Contains("/branches/{branchId:guid}/assignable-members", source, StringComparison.Ordinal);
        Assert.Contains("record AssignableMemberDto(Guid UserId, string? DisplayName, bool IsTenantOwner)", source, StringComparison.Ordinal);
        // Same fresh gate as the assignment write it feeds.
        Assert.Contains("branchId, \"access.assignments.manage\", fresh: true, ct))\n                return Denied();\n            var rows = await members.ListMembersAsync(tenantId, ct);", source, StringComparison.Ordinal);
        // Staff contacts stay behind tenant tenants.members.read.
        Assert.Contains("var showContacts = await guard.HasTenantPermissionAsync(", source, StringComparison.Ordinal);
        Assert.Contains("showContacts ? contact?.Email : null", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Member_lookup_stays_tenant_only_R02()
    {
        var source = ReadProduction("Dastarkhwan.Integration", "Endpoints", "TenantEndpointExtensions.cs");
        Assert.Contains("members.MapPost(\"/lookup\"", source, StringComparison.Ordinal);
        Assert.Contains("TenantPermissionNames.MembersManage, fresh: true", source, StringComparison.Ordinal);
    }
}
