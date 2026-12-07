using CoreKit.Access.Contracts;
using CoreKit.Access.Tests.Support;
namespace CoreKit.Access.Tests;

public sealed class AccessAssignmentServiceTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private AccessAssignmentService Svc => _env.CreateAssignmentService();

    private static SetAccessUserRolesRequest Roles(params AccessRole[] roles)
        => new() { RoleIds = roles.Select(r => r.Id).ToList() };

    [Fact]
    public async Task SetRoles_GivesAMemberARole_AndRecordsWhoDidIt()
    {
        var owner = _env.SignInOwner();
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var staff = _env.AddMember();

        var roles = ResultAssert.Ok(await Svc.SetRolesAsync(staff, Roles(cashier)));

        Assert.Equal("Cashier", Assert.Single(roles).Name);

        var assignment = _env.Read(db => db.Assignments.Single(a => a.UserId == staff));
        Assert.Equal(staff, assignment.UserId);
        Assert.Equal(cashier.Id, assignment.RoleId);
        Assert.Equal(owner, assignment.AssignedBy);
        Assert.Equal(_env.Scope.Id, assignment.ScopeId);
        Assert.Equal(_env.UtcNow, assignment.AssignedAt);

        var audit = _env.Read(db => db.AuditEntries.Single(a => a.Action == AccessAuditActions.RolesAssigned));
        Assert.Contains("Cashier", audit.Details);
    }

    [Fact]
    public async Task SetRoles_ReplacesTheWholeSet()
    {
        _env.SignInOwner();
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var stock = _env.AddRole("Stock", new[] { "products.manage" });
        var staff = _env.AddMember(roles: new[] { cashier });

        var roles = ResultAssert.Ok(await Svc.SetRolesAsync(staff, Roles(stock)));

        Assert.Equal(new[] { "Stock" }, roles.Select(r => r.Name));
        Assert.Equal(stock.Id, _env.Read(db => db.Assignments.Single(a => a.UserId == staff)).RoleId);
    }

    [Fact]
    public async Task SetRoles_WithNoRoles_RemovesThemAll()
    {
        _env.SignInOwner();
        var cashier = _env.AddRole("Cashier");
        var staff = _env.AddMember(roles: new[] { cashier });

        var roles = ResultAssert.Ok(await Svc.SetRolesAsync(staff, new SetAccessUserRolesRequest()));

        Assert.Empty(roles);
        Assert.Empty(_env.Read(db => db.Assignments.Where(a => a.UserId == staff).ToList()));
    }

    [Fact]
    public async Task SetRoles_TheSameSet_IsASilentSuccess()
    {
        _env.SignInOwner();
        var cashier = _env.AddRole("Cashier");
        var staff = _env.AddMember(roles: new[] { cashier });

        ResultAssert.Ok(await Svc.SetRolesAsync(staff, Roles(cashier)));

        Assert.Empty(_env.Read(db => db.AuditEntries.ToList()));
    }

    [Fact]
    public async Task SetRoles_IgnoresRepeatedAndEmptyRoleIds()
    {
        _env.SignInOwner();
        var cashier = _env.AddRole("Cashier");
        var staff = _env.AddMember();

        var request = new SetAccessUserRolesRequest { RoleIds = { cashier.Id, cashier.Id, Guid.Empty } };

        Assert.Single(ResultAssert.Ok(await Svc.SetRolesAsync(staff, request)));
        Assert.Single(_env.Read(db => db.Assignments.Where(a => a.UserId == staff).ToList()));
    }

    [Fact]
    public async Task SetRoles_OnlyForPeopleWhoBelongToTheScope()
    {
        var owner = _env.SignInOwner();
        var cashier = _env.AddRole("Cashier");

        ResultAssert.Fails(await Svc.SetRolesAsync(Guid.NewGuid(), Roles(cashier)), AccessErrorKind.Validation);
        ResultAssert.Fails(await Svc.SetRolesAsync(Guid.Empty, Roles(cashier)), AccessErrorKind.Validation);
        Assert.Empty(_env.Read(db => db.Assignments.Where(a => a.UserId != owner).ToList()));
    }

    [Fact]
    public async Task SetRoles_UnknownRolesAndRolesOfAnotherScopeAreNotFound()
    {
        _env.SignInOwner();
        var staff = _env.AddMember();
        var foreign = _env.AddRole("Foreign", scope: AccessScope.ForTenant(Guid.NewGuid()));

        ResultAssert.Fails(
            await Svc.SetRolesAsync(staff, new SetAccessUserRolesRequest { RoleIds = { Guid.NewGuid() } }), AccessErrorKind.NotFound);
        ResultAssert.Fails(await Svc.SetRolesAsync(staff, Roles(foreign)), AccessErrorKind.NotFound);
    }

    [Fact]
    public async Task SetRoles_CannotAssignRoleToUserOutsideScope()
    {
        _env.SignInOwner();
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var otherScope = AccessScope.ForTenant(Guid.NewGuid());
        var foreignMember = _env.AddMember(scope: otherScope);

        ResultAssert.Fails(await Svc.SetRolesAsync(foreignMember, Roles(cashier)), AccessErrorKind.Validation);

        Assert.Empty(_env.Read(db => db.Assignments.Where(a => a.UserId == foreignMember).ToList()));
    }

    [Fact]
    public async Task SetRoles_EnforcesTheLimitPerPerson()
    {
        using var env = new TestEnv(new AccessOptions { MaxRolesPerUser = 1 });
        env.SignInOwner();
        var staff = env.AddMember();

        ResultAssert.Fails(
            await env.CreateAssignmentService().SetRolesAsync(staff, new SetAccessUserRolesRequest
            {
                RoleIds = { env.AddRole("One").Id, env.AddRole("Two").Id }
            }),
            AccessErrorKind.Conflict);
    }

    [Fact]
    public async Task SetRoles_NeedsTheManagePermission()
    {
        _env.SignInAs(AccessPermissionNames.AssignmentsRead);
        var cashier = _env.AddRole("Cashier");
        var staff = _env.AddMember();

        ResultAssert.Fails(await Svc.SetRolesAsync(staff, Roles(cashier)), AccessErrorKind.Forbidden, "access.denied");
    }

    [Fact]
    public async Task SetRoles_CannotGiveARoleStrongerThanTheCaller()
    {
        _env.SignInAs(AccessPermissionNames.AssignmentsManage, "sales.create");
        var seller = _env.AddRole("Seller", new[] { "sales.create" });
        var boss = _env.AddRole("Boss", new[] { "sales.create", "sales.refund" });
        var staff = _env.AddMember();

        ResultAssert.Fails(await Svc.SetRolesAsync(staff, Roles(boss)), AccessErrorKind.Forbidden, "access.escalation");
        ResultAssert.Ok(await Svc.SetRolesAsync(staff, Roles(seller)));
    }

    [Fact]
    public async Task SetRoles_CannotTakeAwayARoleStrongerThanTheCaller()
    {
        _env.SignInAs(AccessPermissionNames.AssignmentsManage, "sales.create");
        var boss = _env.AddRole("Boss", new[] { "sales.create", "sales.refund" });
        var staff = _env.AddMember(roles: new[] { boss });

        ResultAssert.Fails(await Svc.SetRolesAsync(staff, new SetAccessUserRolesRequest()), AccessErrorKind.Forbidden, "access.escalation");

        var assignments = _env.Read(db => db.Assignments
            .Where(a => a.UserId == staff)
            .ToList());

        var assignment = Assert.Single(assignments);
        Assert.Equal(boss.Id, assignment.RoleId);
    }

    [Fact]
    public async Task SetRoles_NobodyCanPromoteThemselvesPastTheirOwnLevel()
    {
        var caller = _env.SignInAs(AccessPermissionNames.AssignmentsManage);
        var boss = _env.AddRole("Boss", new[] { "sales.refund" });

        ResultAssert.Fails(await Svc.SetRolesAsync(caller, Roles(boss)), AccessErrorKind.Forbidden, "access.escalation");
    }

    [Fact]
    public async Task SetRoles_TakesEffectAtOnce()
    {
        _env.SignInOwner();
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var staff = _env.AddMember();
        Assert.False((await _env.Access.GetAccessAsync(staff, _env.Scope)).Has("sales.create"));

        await Svc.SetRolesAsync(staff, Roles(cashier));

        Assert.True((await _env.Access.GetAccessAsync(staff, _env.Scope)).Has("sales.create"));

        await Svc.SetRolesAsync(staff, new SetAccessUserRolesRequest());

        Assert.False((await _env.Access.GetAccessAsync(staff, _env.Scope)).Has("sales.create"));
    }

    [Fact]
    public async Task GetRoles_ShowsWhatAPersonHolds_AndNeedsTheReadPermission()
    {
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var staff = _env.AddMember(roles: new[] { cashier });

        _env.SignInAs("sales.create");
        ResultAssert.Fails(await Svc.GetRolesAsync(staff), AccessErrorKind.Forbidden, "access.denied");

        _env.SignInAs(AccessPermissionNames.AssignmentsRead);
        var roles = ResultAssert.Ok(await Svc.GetRolesAsync(staff));

        Assert.Equal("Cashier", Assert.Single(roles).Name);
        Assert.Equal(1, roles[0].MemberCount);
        ResultAssert.Fails(await Svc.GetRolesAsync(Guid.Empty), AccessErrorKind.Validation);
    }

    [Fact]
    public async Task SetRoles_LastActiveOwnerRemainsProtected_WhenStaleGenerationOwnerAssignmentExists()
    {
        var activeOwner = _env.SignInOwner();
        var ownerRole = _env.Read(db => db.Roles.Single(r => r.ScopeId == _env.Scope.Id && r.NormalizedName == "OWNER"));
        var cashierRole = _env.AddRole("Cashier", new[] { "sales.create" });

        // Move activeOwner to membership generation 2 with their Owner assignment re-stamped
        // to generation 2 (the state an authorized SetRoles call would have produced). The
        // fixture builds it directly: at generation 2 the generation-1 Owner row alone would
        // confer no authority, so activeOwner could not re-stamp it through the service.
        _env.Membership.Set(_env.Scope, activeOwner, isOwner: true, membershipGeneration: 2);
        _env.RestampAssignments(activeOwner, membershipGeneration: 2);
        ResultAssert.Ok(await Svc.SetRolesAsync(activeOwner, Roles(ownerRole, cashierRole)));

        var staleRemovedOwner = Guid.NewGuid();
        _env.Assign(staleRemovedOwner, ownerRole, membershipGeneration: 1);

        // Removing Owner from activeOwner must still fail because stale generation-1
        // rows are ignored and activeOwner is the sole generation-2 Owner.
        ResultAssert.Fails(await Svc.SetRolesAsync(activeOwner, Roles(cashierRole)), AccessErrorKind.Conflict);
    }

    [Fact]
    public async Task SetRoles_OwnerCanBeDemoted_WhenAnotherActiveOwnerExistsAtCurrentGeneration()
    {
        var ownerOne = _env.SignInOwner();
        var ownerRole = _env.Read(db => db.Roles.Single(r => r.ScopeId == _env.Scope.Id && r.NormalizedName == "OWNER"));
        var cashierRole = _env.AddRole("Cashier", new[] { "sales.create" });

        // Both owners are built at generation 2 with their Owner assignments re-stamped to
        // match, for the same reason as in the stale-generation protection test above.
        _env.Membership.Set(_env.Scope, ownerOne, isOwner: true, membershipGeneration: 2);
        _env.RestampAssignments(ownerOne, membershipGeneration: 2);
        ResultAssert.Ok(await Svc.SetRolesAsync(ownerOne, Roles(ownerRole, cashierRole)));

        var ownerTwo = _env.AddMember(isOwner: false, roles: new[] { ownerRole });
        _env.Membership.Set(_env.Scope, ownerTwo, isOwner: true, membershipGeneration: 2);
        _env.RestampAssignments(ownerTwo, membershipGeneration: 2);
        ResultAssert.Ok(await Svc.SetRolesAsync(ownerTwo, Roles(ownerRole)));

        // Stale generation-1 assignment for a removed member does not affect valid generation-2 demotion.
        _env.Assign(Guid.NewGuid(), ownerRole, membershipGeneration: 1);

        var remaining = ResultAssert.Ok(await Svc.SetRolesAsync(ownerOne, Roles(cashierRole)));
        Assert.Equal(new[] { "Cashier" }, remaining.Select(r => r.Name));
    }
}
