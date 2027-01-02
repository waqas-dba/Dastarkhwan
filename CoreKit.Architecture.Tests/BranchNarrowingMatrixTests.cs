using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// FA-SEC-07 branch-narrowing proof matrix. The RequireAccess filter
/// passes a branch-only holder who holds a branch-allowable permission in
/// ANY assigned branch; the authoritative narrowing (own-branch only)
/// lives in each service/endpoint guard. That design is safe only while
/// every branch-allowable endpoint is backed by a narrowing guard — a
/// future endpoint that forgets it is a cross-branch IDOR.
///
/// This test is the exhaustive declaration: it extracts EVERY
/// RequireAccess/RequireAccessPermission(Any) occurrence carrying a
/// branch-allowable permission (literal or known constant) from the
/// endpoint files, and pins the exact file|permission counts. Adding,
/// removing or re-permissioning such an endpoint fails here until the
/// author classifies its narrowing mechanism in
/// <see cref="NarrowingEvidence"/> and updates the pin — the review act
/// FA-SEC-07 requires. Behavioural own-branch/other-branch proof for the
/// guard itself lives in CoreKit.Access.Tests BranchScopeTests
/// (Guard_BranchHolder_PassesOwnBranch_DeniedOtherBranch) and the
/// per-module service suites.
/// </summary>
public sealed class BranchNarrowingMatrixTests
{
    private static readonly HashSet<string> BranchAllowable = new(StringComparer.Ordinal)
    {
        "store.view", "branches.manage", "catalog.view", "catalog.manage",
        "orders.view", "orders.create", "orders.update", "orders.discount",
        "payments.confirm", "tables.view", "tables.manage",
        "kitchen.view", "kitchen.update", "discounts.approve",
        "access.roles.read", "access.assignments.read", "access.assignments.manage",
        "tenants.members.read",
    };

    private static readonly Dictionary<string, string> PermissionConstants = new(StringComparer.Ordinal)
    {
        ["AccessPermissionNames.RolesRead"] = "access.roles.read",
        ["AccessPermissionNames.AssignmentsRead"] = "access.assignments.read",
        ["AccessPermissionNames.AssignmentsManage"] = "access.assignments.manage",
        ["TenantPermissionNames.MembersRead"] = "tenants.members.read",
        ["DeliveryPermissionNames.BoardView"] = "orders.view",
        ["DeliveryPermissionNames.Update"] = "orders.update",
        ["PaymentsPermissionNames.View"] = "orders.view",
        ["PaymentsPermissionNames.Collect"] = "payments.confirm",
        ["PrintingPermissionNames.StoreView"] = "store.view",
        ["PrintingPermissionNames.OrdersView"] = "orders.view",
        ["PrintingPermissionNames.KitchenView"] = "kitchen.view",
        ["PrintingPermissionNames.BranchManage"] = "branches.manage",
    };

    /// <summary>Endpoint file -> files that must contain the narrowing
    /// guard calls (AuthorizedBranchIdsAsync / HasPermissionForBranchAsync
    /// / HasTenantPermissionAsync) backing every branch-allowable endpoint
    /// in it. Tenant-wide re-check counts as narrowing (branch holder
    /// denied), per D-153.</summary>
    private static readonly Dictionary<string, string[]> NarrowingEvidence = new(StringComparer.Ordinal)
    {
        ["CoreKit.Access/Endpoints/AccessEndpointExtensions.cs"] = new[]
        {
            // Access role/assignment reads re-check tenant scope in the
            // Access services; branch-scoped reads go through the
            // branch-access endpoints' explicit branch guard.
            "Dastarkhwan.Integration/Endpoints/BranchAccessEndpointExtensions.cs",
        },
        ["Dastarkhwan.Integration/Endpoints/CatalogEndpointExtensions.cs"] = new[]
        {
            "CoreKit.Catalog/Services/CatalogService.cs",
            "CoreKit.Catalog/Services/CatalogService.Branches.cs",
            // Menu activity (2027-01-02, catalog.manage +3): today /
            // drawer / seen narrow branch-only managers to assigned
            // branches plus shared (BranchId null) rows via
            // AuthorizedBranchIdsAsync in ActivityScopeAsync;
            // catalog.view-only roles hold no catalog.manage and are
            // refused. Proof: CatalogMenuActivityTests scope test.
            "CoreKit.Catalog/Services/CatalogService.Activity.cs",
        },
        ["Dastarkhwan.Integration/Endpoints/OrdersEndpointExtensions.cs"] = new[]
        {
            // Incl. 2026-12-17 additions, classified: suspicious-review
            // re-checks the order's branch (GuardBranchAsync in
            // OrderService.Suspicious.cs); customer merge/correct-phone/
            // delete/erase are tenant-only writes (GuardCustomerAdminAsync
            // tenant legs in OrderService.CustomersAdmin.cs — branch-only
            // holders denied); customer export is branch-visibility
            // narrowed (CustomerVisibleAsync); session reopen goes
            // through the table-session branch guard; order amend
            // re-checks the order's branch (BranchAllowedAsync in
            // OrderService.Amendment.cs). The guard-call
            // evidence lives in the OrderService.cs partial.
            "CoreKit.Orders/Services/OrderService.cs",
            // Hourly income (2027-01-01, orders.view 23->24 /
            // tenants.members.read 19->20): basic Today reporting
            // beside /summary, same gate (orders.view AND
            // billing.view|tenants.members.read, re-checked in-layer
            // by GuardAsync + HasCustomersReportsAccessAsync) and
            // same narrowing — ReportOrdersAsync confines branch-only
            // holders via AuthorizedBranchesAsync, tenant query
            // filter on top. Own-branch/other-branch/foreign-filter
            // proof: OrdersHourlyIncomeTests
            // The_branch_filter_and_branch_only_scope_narrow_the_buckets.
            "CoreKit.Orders/Services/OrderService.Reporting.cs",
            // Reports & customers (2026-12-31, orders.view +6 /
            // tenants.members.read +6): customer book + book-summary
            // narrow in CustomerBookBaseAsync (AuthorizedBranchesAsync;
            // a branchId outside the authorized set answers empty,
            // never widened), customer spend via CustomerVisibleAsync,
            // top-products-page confines to authorized branches in
            // its query, and branches-page / staff-activity-page
            // delegate to the already-narrowed GetBranchComparisonAsync
            // / GetStaffActivityAsync in OrderService.Reporting.cs.
            "CoreKit.Orders/Services/OrderService.ReportsCustomers.cs",
            "CoreKit.Payments/Services/PaymentsService.cs",
        },
        ["Dastarkhwan.Integration/Endpoints/StoreEndpointExtensions.cs"] = new[]
        {
            // branches.manage (9, pinned below): branch basics/address/
            // location, hours/special-hours/range, channels and the
            // delivery pause/resume pair all narrow through
            // GuardBranchWriteAsync (tenant store.manage OR
            // branches.manage on THIS branch; defined in StoreService.cs,
            // delivery pause calls it from StoreService.Pause.cs).
            // Incl. GET /customer-policies (store.view, checkpoint
            // 2026-12-20): tenant-wide policy drafts are tenant-only —
            // GetCustomerPoliciesAsync re-checks tenant store.view via
            // GuardTenantOnlyAsync (StoreService.CustomerPolicies.cs,
            // guard defined in StoreService.cs), so a branch-only
            // store.view holder is denied, never narrowed to a branch
            // slice of store-wide data. The historical-version read
            // (GET /customer-policies/{kind}/versions/{version}) and
            // every policy write (draft/publish/unpublish/restore,
            // store.manage) carry the same tenant-only re-check — pinned
            // by Customer_policy_surface_is_tenant_only below.
            "CoreKit.Store/Services/StoreService.cs",
            "CoreKit.Store/Services/StoreService.Branches.cs",
        },
        ["Dastarkhwan.Integration/Endpoints/TenantEndpointExtensions.cs"] = new[]
        {
            // Member lookup re-checks tenant permission / branch guard
            // in the endpoint itself (FA-BE-01 family).
            "Dastarkhwan.Integration/Endpoints/TenantEndpointExtensions.cs",
        },
        ["Dastarkhwan.Integration/Endpoints/DeliveryEndpointExtensions.cs"] = new[]
        {
            // branches.manage (6, pinned below): delivery settings PUT
            // + zone create/update/activate/deactivate/delete narrow
            // own-branch in DeliveryService (GuardBranchWriteAsync:
            // tenant settings-manage OR branches.manage on THIS branch).
            "CoreKit.Delivery/Services/DeliveryService.cs",
        },
        ["Dastarkhwan.Integration/Endpoints/PaymentsEndpointExtensions.cs"] = new[]
        {
            "CoreKit.Payments/Services/PaymentsService.cs",
        },
        ["Dastarkhwan.Integration/Endpoints/PrintingEndpointExtensions.cs"] = new[]
        {
            // D-173: settings read + both documents narrowed to the
            // branch (settings branch / order's branch) by
            // GuardBranchAnyAsync in PrintingService.
            "CoreKit.Printing/Services/PrintingService.cs",
        },
    };

    private static readonly Dictionary<string, int> PinnedCounts = new(StringComparer.Ordinal)
    {
        ["CoreKit.Access/Endpoints/AccessEndpointExtensions.cs|access.assignments.manage"] = 1,
        ["CoreKit.Access/Endpoints/AccessEndpointExtensions.cs|access.assignments.read"] = 1,
        ["CoreKit.Access/Endpoints/AccessEndpointExtensions.cs|access.roles.read"] = 3,
        // Q-09/Q-14/Q-16 catalog additions classified 2026-12-19:
        // tenant-wide catalog.manage operations resolve through
        // CatalogService.ResolveScopeAsync (tenant permission only), while
        // branch variant-price writes use HasPermissionForBranchAsync and
        // branch variant-override reads use AuthorizedBranchIdsAsync.
        // 66 -> 65 (2026-12-22 MVP fix stack): legacy multipart
        // POST /catalog/import removed (original spreadsheet never
        // uploaded); its catalog.manage gate went with it.
        // 66 -> 67 (2027-01-02 Prices smart batch):
        // POST /catalog/menus/{menuId}/branch-differences/batch
        // (catalog.manage; ResolveScopeAsync branchIds = target +
        // copy source, so a manager needs manage on both and a
        // cashier/view-only holder is refused in-layer).
        // 65 -> 66 / 17 -> 18 (2027-01-01 single-menu facade):
        // GET /catalog/menu (catalog.view; branch overrides filtered
        // to AuthorizedBranchIdsAsync in-layer) and
        // POST /catalog/menu/publish-all (catalog.manage; tenant-only
        // via ResolveScopeAsync branchIds:null — a branch manager's
        // branch-scoped manage is refused in-layer, never publishes).
        // 67 -> 70 (2027-01-02 menu activity): GET /catalog/activity/today,
        // GET /catalog/activity, POST /catalog/activity/seen
        // (catalog.manage; narrowing evidence above).
        ["Dastarkhwan.Integration/Endpoints/CatalogEndpointExtensions.cs|catalog.manage"] = 70,
        ["Dastarkhwan.Integration/Endpoints/CatalogEndpointExtensions.cs|catalog.view"] = 18,
        ["Dastarkhwan.Integration/Endpoints/CatalogEndpointExtensions.cs|orders.create"] = 1,
        ["Dastarkhwan.Integration/Endpoints/CatalogEndpointExtensions.cs|orders.update"] = 1,
        // branches.manage is branch-allowable (AccessScopePolicy) and
        // was missing from this matrix: delivery settings/zones writes
        // (6), store branch writes incl. delivery pause/resume (9) and
        // printing settings write (1) are now pinned; narrowing
        // evidence above.
        ["Dastarkhwan.Integration/Endpoints/DeliveryEndpointExtensions.cs|branches.manage"] = 6,
        ["Dastarkhwan.Integration/Endpoints/DeliveryEndpointExtensions.cs|orders.update"] = 2,
        ["Dastarkhwan.Integration/Endpoints/DeliveryEndpointExtensions.cs|orders.view"] = 5,
        ["Dastarkhwan.Integration/Endpoints/OrdersEndpointExtensions.cs|kitchen.update"] = 1,
        ["Dastarkhwan.Integration/Endpoints/OrdersEndpointExtensions.cs|kitchen.view"] = 1,
        ["Dastarkhwan.Integration/Endpoints/OrdersEndpointExtensions.cs|orders.create"] = 3,
        // 17 -> 18 orders.update (2027-01-02 move bill:
        // POST /orders/table-sessions/{id}/move, GuardBranchAsync
        // orders.update on the session branch in
        // OrderService.TableSessions.cs). 24 -> 25 orders.view and
        // 20 -> 21 tenants.members.read (2027-01-02 today live
        // summary: GET /orders/today-live-summary, same money gate
        // and AuthorizedBranchesAsync narrowing as hourly income;
        // an unassigned branchId answers 403, never narrowed).
        // 25 -> 31 orders.view and 21 -> 27 tenants.members.read
        // (2026-12-31 reports & customers: GET
        // /orders/reports/top-products-page, /reports/branches-page,
        // /reports/staff-activity-page, /customers/book,
        // /customers/book-summary, /customers/{id}/spend — same
        // orders.view AND (billing.view OR tenants.members.read)
        // gate; narrowing evidence above).
        ["Dastarkhwan.Integration/Endpoints/OrdersEndpointExtensions.cs|orders.update"] = 18,
        ["Dastarkhwan.Integration/Endpoints/OrdersEndpointExtensions.cs|orders.view"] = 31,
        ["Dastarkhwan.Integration/Endpoints/OrdersEndpointExtensions.cs|payments.confirm"] = 2,
        ["Dastarkhwan.Integration/Endpoints/OrdersEndpointExtensions.cs|tenants.members.read"] = 27,
        ["Dastarkhwan.Integration/Endpoints/PaymentsEndpointExtensions.cs|orders.view"] = 2,
        ["Dastarkhwan.Integration/Endpoints/PaymentsEndpointExtensions.cs|payments.confirm"] = 3,
        // 9 = branch update/address/location (3) + delivery
        // pause/resume (2, 2027-01-02) + hours/special-hours/
        // special-hours-range (3) + channels (1).
        ["Dastarkhwan.Integration/Endpoints/StoreEndpointExtensions.cs|branches.manage"] = 9,
        ["Dastarkhwan.Integration/Endpoints/StoreEndpointExtensions.cs|catalog.view"] = 1,
        // D-173: the print-settings read moved to Printing (below);
        // Store keeps no orders.view/kitchen.view endpoint.
        // 17th store.view: GET /customer-policies (tenant-only, above).
        // 18th: GET /customer-policies/{kind}/versions/{version}
        // (tenant-only historical-version read, same guard).
        // 19th (2027-01-02 Business activity): GET
        // /store/business/activity — owner-only fresh check in
        // BusinessActivityService (GetFreshAccessAsync IsOwner);
        // branch-only store.view holders are denied, never narrowed.
        ["Dastarkhwan.Integration/Endpoints/StoreEndpointExtensions.cs|store.view"] = 19,
        // 13 -> 14 (2027-01-02 stable table QR + pause): qr/revoke
        // re-permissioned tables.manage|store.manage -> store.manage
        // only (owner-only; -1), qr/replace added store.manage only
        // (owner-only, not branch-allowable; +0), pause-ordering and
        // resume-ordering added tables.manage|store.manage (+2).
        // Narrowing: SetTableOrderingPausedAsync runs the same
        // GuardTablesBranchAsync branch guard as every table write
        // (tenant store.manage or tables.manage for THIS branch);
        // replace/revoke re-check fresh tenant store.manage in-layer.
        ["Dastarkhwan.Integration/Endpoints/StoreEndpointExtensions.cs|tables.manage"] = 14,
        ["Dastarkhwan.Integration/Endpoints/StoreEndpointExtensions.cs|tables.view"] = 4,
        ["Dastarkhwan.Integration/Endpoints/TenantEndpointExtensions.cs|tenants.members.read"] = 1,
        // D-173 Printing: settings read (store/orders/kitchen view),
        // receipt document (orders.view), kitchen document
        // (kitchen.view|orders.view) — all own-branch narrowed in
        // PrintingService (GuardBranchAnyAsync).
        ["Dastarkhwan.Integration/Endpoints/PrintingEndpointExtensions.cs|branches.manage"] = 1,
        ["Dastarkhwan.Integration/Endpoints/PrintingEndpointExtensions.cs|kitchen.view"] = 2,
        ["Dastarkhwan.Integration/Endpoints/PrintingEndpointExtensions.cs|orders.view"] = 3,
        ["Dastarkhwan.Integration/Endpoints/PrintingEndpointExtensions.cs|store.view"] = 1,
    };

    private static string Read(string relative)
    {
        var path = Path.Combine(SolutionInventory.SolutionDir,
            relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected production file is missing: {path}");
        return File.ReadAllText(path);
    }

    [Fact]
    public void Every_branch_allowable_endpoint_is_pinned_and_has_narrowing_evidence()
    {
        var endpointFiles = Directory
            .EnumerateFiles(Path.Combine(SolutionInventory.SolutionDir, "Dastarkhwan.Integration", "Endpoints"), "*.cs")
            .Concat(Directory.EnumerateFiles(Path.Combine(SolutionInventory.SolutionDir, "CoreKit.Access", "Endpoints"), "*.cs"))
            .Concat(Directory.EnumerateFiles(Path.Combine(SolutionInventory.SolutionDir, "CoreKit.Tenant", "Endpoints"), "*.cs"))
            .Select(f => Path.GetRelativePath(SolutionInventory.SolutionDir, f).Replace(Path.DirectorySeparatorChar, '/'))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

        var actual = new Dictionary<string, int>(StringComparer.Ordinal);
        var gate = new Regex(@"RequireAccess(?:Permission)?(?:Any)?\(([^)]*)\)");
        foreach (var file in endpointFiles)
        {
            foreach (Match match in gate.Matches(Read(file)))
            {
                var arg = match.Groups[1].Value;
                foreach (Match literal in Regex.Matches(arg, "\"([^\"]+)\""))
                {
                    var permission = literal.Groups[1].Value;
                    if (!BranchAllowable.Contains(permission)) continue;
                    var key = $"{file}|{permission}";
                    actual[key] = actual.GetValueOrDefault(key) + 1;
                }
                foreach (var (constant, permission) in PermissionConstants)
                {
                    if (!arg.Contains(constant, StringComparison.Ordinal)) continue;
                    var key = $"{file}|{permission}";
                    actual[key] = actual.GetValueOrDefault(key) + 1;
                }
            }
        }

        var differences = PinnedCounts.Keys.Union(actual.Keys)
            .Where(k => PinnedCounts.GetValueOrDefault(k) != actual.GetValueOrDefault(k))
            .Select(k => $"{k}: pinned {PinnedCounts.GetValueOrDefault(k)}, actual {actual.GetValueOrDefault(k)}")
            .ToArray();
        Assert.True(differences.Length == 0,
            "Branch-allowable endpoint matrix changed (FA-SEC-07). Classify the narrowing "
            + "guard for the new/changed endpoint in NarrowingEvidence, prove own-branch vs "
            + "other-branch behaviour, then update PinnedCounts:\n" + string.Join("\n", differences));

        foreach (var file in actual.Keys.Select(k => k.Split('|')[0]).Distinct())
        {
            Assert.True(NarrowingEvidence.TryGetValue(file, out var evidence),
                $"{file} has branch-allowable endpoints but no narrowing classification (FA-SEC-07)");
            foreach (var evidenceFile in evidence!)
            {
                var text = Read(evidenceFile);
                Assert.True(
                    text.Contains("AuthorizedBranchIdsAsync", StringComparison.Ordinal)
                    || text.Contains("AuthorizedBranchesAsync", StringComparison.Ordinal)
                    || text.Contains("HasPermissionForBranchAsync", StringComparison.Ordinal)
                    || text.Contains("HasTenantPermissionAsync", StringComparison.Ordinal),
                    $"{evidenceFile} no longer contains a branch-narrowing guard call backing {file} (FA-SEC-07)");
            }
        }
    }

    [Fact]
    public void Customer_policy_surface_is_tenant_only()
    {
        // Every customer-policy operation (management read, historical
        // version read, draft save, publish, unpublish, restore) must
        // re-check tenant-only scope in the service: store.view is
        // branch-allowable and store.manage must never become
        // branch-reachable for store-wide legal text by an allowlist
        // edit alone. One GuardTenantOnlyAsync call per operation.
        var service = Read("CoreKit.Store/Services/StoreService.CustomerPolicies.cs");
        var guardCalls = Regex.Matches(service, @"GuardTenantOnlyAsync<").Count;
        Assert.Equal(6, guardCalls);
        foreach (var operation in new[]
        {
            "GetCustomerPoliciesAsync", "SaveCustomerPolicyDraftAsync",
            "PublishCustomerPolicyAsync", "UnpublishCustomerPolicyAsync",
            "RestoreCustomerPolicyAsync", "GetCustomerPolicyVersionAsync",
        })
            Assert.Contains(operation, service, StringComparison.Ordinal);
    }

    [Fact]
    public void Branch_allowable_set_matches_the_access_scope_policy()
    {
        var policy = Read("CoreKit.Access.Contracts/AccessScopePolicy.cs");
        foreach (var permission in BranchAllowable)
            Assert.Contains($"\"{permission}\"", policy, StringComparison.Ordinal);
    }
}
