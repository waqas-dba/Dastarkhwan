using CoreKit.Access.Contracts;
using CoreKit.Access.Services;
using CoreKit.Access.Tests.Support;

namespace CoreKit.Access.Tests;

/// <summary>
/// D-153 branch-scoped RBAC: closed branch-allowable set, exact-branch guard,
/// multi-branch different roles, subset escalation on branch assignment,
/// generation revocation, suspended/closed semantics, /access/me branches.
/// </summary>
public sealed class BranchScopeTests : IDisposable
{
    private readonly TestEnv _env;
    private readonly FakeBranchValidator _validator = new();
    private readonly FakeBranchContext _branchContext = new();
    private readonly AccessService _access;
    private readonly BranchAccessGuard _guard;

    public BranchScopeTests()
    {
        _env = new TestEnv(catalog: b =>
        {
            b.Add("orders.view", "See orders", AccessPermissionScope.TenantOnly)
             .Add("orders.create", "Create orders", AccessPermissionScope.TenantOnly)
             .Add("orders.update", "Update orders", AccessPermissionScope.TenantOnly)
             .Add("store.view", "See store", AccessPermissionScope.TenantOnly)
             .Add("store.manage", "Manage store", AccessPermissionScope.TenantOnly)
             .Add("catalog.view", "See menu", AccessPermissionScope.TenantOnly)
             .Add("catalog.manage", "Manage menu", AccessPermissionScope.TenantOnly);
            b.AddRoleTemplateForScope("Cashier", "Till", AccessScope.BranchType,
                "orders.view", "orders.create", "store.view");
            b.AddRoleTemplateForScope("Branch Manager", "Runs branch", AccessScope.BranchType,
                "orders.view", "orders.create", "orders.update", "store.view",
                AccessPermissionNames.RolesRead, AccessPermissionNames.AssignmentsRead,
                AccessPermissionNames.AssignmentsManage);
        });
        _validator.TenantId = _env.Scope.Id;
        _access = new AccessService(
            _env.Membership, _env.Assignments, _env.Roles, _env.Cache, _env.Catalog,
            _env.ScopeContext, _env.User, new TestAuthorityPolicy(), _env.UnitOfWork,
            Microsoft.Extensions.Options.Options.Create(_env.Config),
            branchContext: _branchContext, branchValidator: _validator);
        _guard = new BranchAccessGuard(_access, _env.User, _env.ScopeContext, _env.Assignments, _validator);
    }

    public void Dispose() => _env.Dispose();

    private sealed class FakeBranchValidator : IBranchScopeValidator
    {
        public Guid TenantId { get; set; }
        public Dictionary<Guid, string> Statuses { get; } = new();

        public Task<BranchScopeInfo?> ValidateAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult(tenantId == TenantId && Statuses.TryGetValue(branchId, out var status)
                ? new BranchScopeInfo(branchId, tenantId, status)
                : null);
    }

    private sealed class FakeBranchContext : IBranchContext
    {
        public Guid? BranchId { get; set; }
        public bool HeaderPresent => BranchId is not null;
    }

    private Guid NewBranch(string status = "Active")
    {
        var branchId = Guid.NewGuid();
        _validator.Statuses[branchId] = status;
        return branchId;
    }

    /// <summary>Tenant member (no tenant roles) holding one branch role.</summary>
    private Guid BranchUser(Guid branchId, string roleName, params string[] permissions)
    {
        var userId = _env.AddMember();
        _env.Membership.Set(AccessScope.ForBranch(branchId), userId);
        var role = _env.AddRole(roleName, permissions, AccessScope.ForBranch(branchId));
        _env.Assign(userId, role);
        return userId;
    }

    [Fact]
    public void Catalog_BranchScope_AdmitsOnlyAllowableSet()
    {
        var branch = AccessScope.ForBranch(Guid.NewGuid());
        Assert.True(_env.Catalog.IsAllowedInScope("orders.view", branch));
        Assert.True(_env.Catalog.IsAllowedInScope(AccessPermissionNames.AssignmentsManage, branch));
        Assert.False(_env.Catalog.IsAllowedInScope("store.manage", branch));
        Assert.False(_env.Catalog.IsAllowedInScope(AccessPermissionNames.RolesManage, branch));
        Assert.False(_env.Catalog.IsAllowedInScope(AccessPermissionNames.AuditRead, branch));
    }

    [Fact]
    public void Catalog_BranchTemplate_WithNonAllowablePermission_FailsComposition()
    {
        Assert.Throws<InvalidOperationException>(() => new TestEnv(catalog: b =>
        {
            b.Add("store.manage", "Manage store", AccessPermissionScope.TenantOnly);
            b.AddRoleTemplateForScope("Bad", null, AccessScope.BranchType, "store.manage");
        }));
    }

    [Fact]
    public async Task Guard_BranchHolder_PassesOwnBranch_DeniedOtherBranch()
    {
        var branchA = NewBranch();
        var branchB = NewBranch();
        var user = BranchUser(branchA, "Cashier", "orders.view", "orders.create");
        _env.SignIn(user);

        Assert.True(await _guard.HasPermissionForBranchAsync(branchA, "orders.view"));
        Assert.False(await _guard.HasPermissionForBranchAsync(branchB, "orders.view"));
        Assert.False(await _guard.HasPermissionForBranchAsync(branchA, "orders.update"));
        Assert.False(await _guard.HasTenantPermissionAsync("orders.view"));

        var authorized = await _guard.AuthorizedBranchIdsAsync("orders.view");
        Assert.Equal(new[] { branchA }, authorized);
    }

    [Fact]
    public async Task Guard_TenantHolder_PassesAnyTenantBranch_AndIsUnrestricted()
    {
        var branchA = NewBranch();
        var foreign = Guid.NewGuid(); // not in validator: another tenant's branch
        _env.SignInAs("orders.view");

        Assert.True(await _guard.HasPermissionForBranchAsync(branchA, "orders.view"));
        Assert.False(await _guard.HasPermissionForBranchAsync(foreign, "orders.view"));
        Assert.Null(await _guard.AuthorizedBranchIdsAsync("orders.view"));
    }

    [Fact]
    public async Task MultiBranch_DifferentRolesPerBranch_AndMeBranches()
    {
        var branchA = NewBranch();
        var branchB = NewBranch();
        var user = BranchUser(branchA, "Branch Manager", "orders.view", "orders.update");
        _env.Membership.Set(AccessScope.ForBranch(branchB), user);
        var cashierB = _env.AddRole("Cashier", new[] { "orders.view" }, AccessScope.ForBranch(branchB));
        _env.Assign(user, cashierB);
        _env.SignIn(user);

        var branches = await _access.GetBranchAccessAsync(user);
        Assert.Equal(2, branches.Count);
        Assert.Contains(branches, b => b.BranchId == branchA
            && b.Roles.Contains("Branch Manager") && b.Permissions.Contains("orders.update"));
        Assert.Contains(branches, b => b.BranchId == branchB
            && b.Roles.Contains("Cashier") && !b.Permissions.Contains("orders.update"));

        var me = ResultAssert.Ok(await _access.GetMyAccessAsync());
        Assert.Equal(2, me.Branches!.Count);
        Assert.Empty(me.Permissions); // no tenant roles: branch grants stay in branches[]

        // Header union: selected branch B grants orders.view, not orders.update.
        _branchContext.BranchId = branchB;
        Assert.True(await _access.HasPermissionAsync("orders.view"));
        Assert.False(await _access.HasPermissionAsync("orders.update"));
        // Foreign header grants nothing.
        _branchContext.BranchId = Guid.NewGuid();
        Assert.False(await _access.HasPermissionAsync("orders.view"));
    }

    [Fact]
    public async Task SuspendedBranch_DeniesOperational_AllowsAssignmentCleanup_ClosedDeniesAll()
    {
        var suspended = NewBranch("Suspended");
        var closed = NewBranch("Closed");
        var user = BranchUser(suspended, "Branch Manager",
            "orders.view", AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage);
        _env.Membership.Set(AccessScope.ForBranch(closed), user);
        var closedRole = _env.AddRole("Branch Manager",
            new[] { "orders.view", AccessPermissionNames.AssignmentsManage }, AccessScope.ForBranch(closed));
        _env.Assign(user, closedRole);
        _env.SignIn(user);

        Assert.False(await _guard.HasPermissionForBranchAsync(suspended, "orders.view"));
        Assert.True(await _guard.HasPermissionForBranchAsync(suspended, AccessPermissionNames.AssignmentsManage));
        Assert.False(await _guard.HasPermissionForBranchAsync(closed, "orders.view"));
        Assert.False(await _guard.HasPermissionForBranchAsync(closed, AccessPermissionNames.AssignmentsManage));

        // R-04: reported permissions match guard semantics in the shared
        // GetBranchAccessAsync (feeds /access/me + my-branches): Suspended
        // keeps only the cleanup set, Closed reports [] with roles retained.
        var reported = await _access.GetBranchAccessAsync(user);
        var suspendedRow = Assert.Single(reported, b => b.BranchId == suspended);
        Assert.Equal(
            new[] { AccessPermissionNames.AssignmentsManage, AccessPermissionNames.AssignmentsRead }
                .Order(StringComparer.Ordinal),
            suspendedRow.Permissions.Order(StringComparer.Ordinal));
        var closedRow = Assert.Single(reported, b => b.BranchId == closed);
        Assert.Empty(closedRow.Permissions);
        Assert.Contains("Branch Manager", closedRow.Roles);
        var me = ResultAssert.Ok(await _access.GetMyAccessAsync());
        Assert.Empty(Assert.Single(me.Branches!, b => b.BranchId == closed).Permissions);
    }

    [Fact]
    public async Task BranchCatalogManage_AmbientUnion_ButTenantOnlyGateDenies()
    {
        // R-01/R-05 regression at the gate media + catalog audit now use:
        // branch catalog.manage passes the ambient union (header selected)
        // yet the tenant-only check those surfaces call still denies.
        var branch = NewBranch();
        var user = BranchUser(branch, "Branch Manager", "catalog.manage", "catalog.view");
        _env.SignIn(user);
        _branchContext.BranchId = branch;

        Assert.True(await _access.HasPermissionAsync("catalog.manage"));
        Assert.False(await _guard.HasTenantPermissionAsync("catalog.manage", fresh: true));
        Assert.False(await _guard.HasTenantPermissionAsync("catalog.view"));
    }

    [Fact]
    public async Task StaleGeneration_BranchAssignmentStopsResolving()
    {
        var branch = NewBranch();
        var user = BranchUser(branch, "Cashier", "orders.view");
        _env.SignIn(user);
        Assert.True(await _guard.HasPermissionForBranchAsync(branch, "orders.view"));

        // Tenant membership removed + re-added: generation advances, old
        // branch assignment (generation 1) must not revive.
        _env.Membership.Set(_env.Scope, user, membershipGeneration: 2);
        _env.Membership.Set(AccessScope.ForBranch(branch), user, membershipGeneration: 2);

        Assert.False(await _guard.HasPermissionForBranchAsync(branch, "orders.view", fresh: true));
        Assert.Empty(await _access.GetBranchAccessAsync(user));
    }

    [Fact]
    public async Task BranchAssignment_SubsetEscalation_AndTenantRoleNotAssignable()
    {
        var branch = NewBranch();
        var scope = AccessScope.ForBranch(branch);
        var manager = BranchUser(branch, "Branch Manager",
            "orders.view", AccessPermissionNames.AssignmentsManage);
        var target = _env.AddMember();
        _env.Membership.Set(scope, target);
        var cashier = _env.AddRole("Cashier", new[] { "orders.view" }, scope);
        var powerful = _env.AddRole("Powerful", new[] { "orders.view", "orders.update" }, scope);
        var tenantRole = _env.AddRole("Owner", new[] { "orders.view" }); // tenant scope row
        var svc = _env.CreateAssignmentService();
        var actorPermissions = new HashSet<string> { "orders.view", AccessPermissionNames.AssignmentsManage };

        // Within actor set: allowed.
        var ok = await svc.SetRolesInScopeAsync(scope, manager, actorPermissions, target,
            new SetAccessUserRolesRequest { RoleIds = new List<Guid> { cashier.Id } });
        Assert.True(ok.IsSuccess, ok.Error?.Message);

        // Beyond actor set (orders.update not held): escalation denied.
        var escalate = await svc.SetRolesInScopeAsync(scope, manager, actorPermissions, target,
            new SetAccessUserRolesRequest { RoleIds = new List<Guid> { powerful.Id } });
        Assert.True(escalate.IsFailure);

        // Tenant-scope Owner role is structurally not a branch role: not found.
        var tenant = await svc.SetRolesInScopeAsync(scope, manager, actorPermissions, target,
            new SetAccessUserRolesRequest { RoleIds = new List<Guid> { tenantRole.Id } });
        Assert.True(tenant.IsFailure);
        Assert.Equal(AccessErrorKind.NotFound, tenant.Error!.Kind);

        // Empty set removes branch assignment (branch removal path).
        var cleared = await svc.SetRolesInScopeAsync(scope, manager, actorPermissions, target,
            new SetAccessUserRolesRequest { RoleIds = new List<Guid>() });
        Assert.True(cleared.IsSuccess, cleared.Error?.Message);
        Assert.Empty(cleared.Value);
    }
}
