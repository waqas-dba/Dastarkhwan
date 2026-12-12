using CoreKit.Access.Contracts;
using CoreKit.Access.Tests.Support;

namespace CoreKit.Access.Tests;

/// <summary>D-154 per-branch employee seat limit enforced atomically in
/// the assignment core: net-new seats only, existing holders and
/// removals never blocked, stale generations do not consume seats.</summary>
public sealed class EmployeeSeatLimitTests : IDisposable
{
    private readonly TestEnv _env = new();
    private readonly Guid _actor = Guid.NewGuid();
    private static readonly HashSet<string> ActorPermissions = new()
        { "sales.create", "sales.refund", AccessPermissionNames.AssignmentsManage };

    public void Dispose() => _env.Dispose();

    private (AccessScope Scope, Guid RoleId, Guid Role2Id) Branch()
    {
        var scope = AccessScope.ForBranch(Guid.NewGuid());
        var role = _env.AddRole("Cashier", new[] { "sales.create" }, scope);
        var role2 = _env.AddRole("Waiter", new[] { "sales.refund" }, scope);
        return (scope, role.Id, role2.Id);
    }

    private Guid Member(AccessScope scope, long generation = 1)
    {
        var userId = Guid.NewGuid();
        _env.Membership.Set(scope, userId, membershipGeneration: generation);
        return userId;
    }

    private Task<AccessResult<IReadOnlyList<AccessRoleDto>>> Assign(
        AccessScope scope, Guid userId, params Guid[] roleIds)
        => _env.CreateAssignmentService().SetRolesInScopeAsync(
            scope, _actor, ActorPermissions, userId,
            new SetAccessUserRolesRequest { RoleIds = roleIds.ToList() });

    [Fact]
    public async Task LimitReached_NetNewBlocked_ExistingHolderAndRemovalPass_SeatReleased()
    {
        _env.EmployeeLimit = new BranchEmployeeLimit(true, false, 1);
        var (scope, role, role2) = Branch();
        var first = Member(scope);
        var second = Member(scope);

        Assert.True((await Assign(scope, first, role)).IsSuccess);

        var blocked = await Assign(scope, second, role);
        Assert.True(blocked.IsFailure);
        Assert.Equal("access.employee_limit_reached", blocked.Error!.Code);
        Assert.Equal(AccessErrorKind.Conflict, blocked.Error.Kind);
        Assert.Equal(1, blocked.Error.Extensions!["used"]);
        Assert.Equal(1, blocked.Error.Extensions["limit"]);

        // Existing holder role change at limit passes (multi-role = 1 seat).
        Assert.True((await Assign(scope, first, role, role2)).IsSuccess);
        // Removal at limit passes and releases the seat.
        Assert.True((await Assign(scope, first)).IsSuccess);
        Assert.True((await Assign(scope, second, role)).IsSuccess);
    }

    [Fact]
    public async Task LimitZero_NotEntitled_TenantScopeUnaffected()
    {
        _env.EmployeeLimit = BranchEmployeeLimit.None;
        var (scope, role, _) = Branch();
        var user = Member(scope);
        var blocked = await Assign(scope, user, role);
        Assert.True(blocked.IsFailure);
        Assert.Equal("access.employees_not_entitled", blocked.Error!.Code);
        Assert.Equal(AccessErrorKind.Forbidden, blocked.Error.Kind);

        // Tenant-scope assignment is not seat-limited.
        var tenantUser = _env.AddMember();
        var tenantRole = _env.AddRole("Cashier", new[] { "sales.create" });
        var ok = await _env.CreateAssignmentService().SetRolesInScopeAsync(
            _env.Scope, _actor, ActorPermissions, tenantUser,
            new SetAccessUserRolesRequest { RoleIds = new List<Guid> { tenantRole.Id } });
        Assert.True(ok.IsSuccess, ok.Error?.Message);
    }

    [Fact]
    public async Task MultiBranch_CountsEachBranchSeparately()
    {
        _env.EmployeeLimit = new BranchEmployeeLimit(true, false, 1);
        var (scopeA, roleA, _) = Branch();
        var (scopeB, roleB, _) = Branch();
        var user = Member(scopeA);
        _env.Membership.Set(scopeB, user);
        Assert.True((await Assign(scopeA, user, roleA)).IsSuccess);
        // Same person in a second branch takes that branch's seat, not blocked by branch A.
        Assert.True((await Assign(scopeB, user, roleB)).IsSuccess);
        var other = Member(scopeB);
        Assert.True((await Assign(scopeB, other, roleB)).IsFailure);
    }

    [Fact]
    public async Task StaleGenerationHolder_DoesNotConsumeSeat()
    {
        _env.EmployeeLimit = new BranchEmployeeLimit(true, false, 1);
        var (scope, role, _) = Branch();
        var stale = Member(scope, generation: 2);
        var staleRole = _env.Read(db => db.Roles.Single(r => r.Id == role));
        _env.Assign(stale, staleRole, membershipGeneration: 1);
        var fresh = Member(scope);
        Assert.True((await Assign(scope, fresh, role)).IsSuccess);
    }

    [Fact]
    public async Task Unlimited_NeverBlocks()
    {
        _env.EmployeeLimit = BranchEmployeeLimit.Unlimited;
        var (scope, role, _) = Branch();
        for (var i = 0; i < 5; i++)
            Assert.True((await Assign(scope, Member(scope), role)).IsSuccess);
    }
}
