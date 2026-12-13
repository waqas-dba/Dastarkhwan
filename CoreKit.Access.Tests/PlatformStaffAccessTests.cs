namespace CoreKit.Access.Tests;

/// <summary>
/// T4-02/T4-03/T4-06 (lane-12 platform staff gaps):
/// - the last-administrator guard counts only sign-in-capable holders
///   (a deactivated/unconfirmed second admin is no cover for removing
///   the only usable one), in both the revoke and role-strip legs,
///   and fails closed with no directory wired;
/// - ListMembersAsync returns active members, revoked only on request;
/// - GET /platform/access/me's service leg reports mfaEnrolled.
/// </summary>
public sealed class PlatformStaffAccessTests : IDisposable
{
    private readonly TestEnv _env = new();
    private static readonly AccessScope Platform =
        AccessScope.ForPlatform(AccessScope.PlatformId);
    private readonly AccessRole _administrator;

    public PlatformStaffAccessTests()
    {
        _administrator = _env.AddRole("Administrator",
            AccessPermissionNames.All.Select(p => p.Name).ToArray(), Platform);
        _env.ScopeContext.Current = Platform;
    }

    public void Dispose() => _env.Dispose();

    private Guid AddPlatformAdmin(bool signInCapable = true)
    {
        var userId = Guid.NewGuid();
        _env.Seed(db => db.PlatformMembers.Add(new AccessPlatformMember
        {
            UserId = userId,
            PlatformId = AccessScope.PlatformId,
            MembershipGeneration = 1,
            JoinedAt = _env.UtcNow,
            RevokedAt = null
        }));
        _env.Membership.Set(Platform, userId);
        _env.Assign(userId, _administrator);
        if (!signInCapable)
            _env.UserDirectory.Incapable.Add(userId);
        return userId;
    }

    [Fact]
    public async Task Revoke_LastCapableAdmin_Refused_WhenSecondAdminCannotSignIn()
    {
        var a = AddPlatformAdmin();
        AddPlatformAdmin(signInCapable: false);
        _env.SignIn(a);

        var result = await _env.CreatePlatformMembershipService().RevokeMemberAsync(a);

        Assert.False(result.IsSuccess);
        Assert.Equal(AccessErrorKind.Conflict, result.Error!.Kind);
        Assert.Contains("last platform administrator", result.Error.Message);
    }

    [Fact]
    public async Task Revoke_Admin_Allowed_WhenSecondAdminCanSignIn()
    {
        var a = AddPlatformAdmin();
        var b = AddPlatformAdmin();
        _env.SignIn(a);

        var result = await _env.CreatePlatformMembershipService().RevokeMemberAsync(b);

        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    [Fact]
    public async Task Revoke_IncapableAdmin_Allowed_EvenWhenNoCapableAdminRemains()
    {
        // Cleaning up the stale holder loses no working administrator.
        var a = AddPlatformAdmin(signInCapable: false);
        var actor = AddPlatformAdmin();
        _env.SignIn(actor);
        _env.UserDirectory.Incapable.Add(actor);

        var result = await _env.CreatePlatformMembershipService().RevokeMemberAsync(a);

        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    [Fact]
    public async Task Revoke_Admin_Refused_WhenDirectoryUnwired()
    {
        var a = AddPlatformAdmin();
        var b = AddPlatformAdmin();
        _env.SignIn(a);

        var result = await _env.CreatePlatformMembershipService(useDirectory: false)
            .RevokeMemberAsync(b);

        Assert.False(result.IsSuccess);
        Assert.Equal(AccessErrorKind.Conflict, result.Error!.Kind);
    }

    [Fact]
    public async Task StripAdministratorRole_Refused_WhenSecondAdminCannotSignIn()
    {
        var a = AddPlatformAdmin();
        AddPlatformAdmin(signInCapable: false);
        _env.SignIn(a);

        var result = await _env.CreateAssignmentService()
            .SetRolesAsync(a, new SetAccessUserRolesRequest());

        ResultAssert.Fails(result, AccessErrorKind.Conflict);
        Assert.Contains("last platform administrator", result.Error!.Message);
    }

    [Fact]
    public async Task StripAdministratorRole_Allowed_WhenSecondAdminCanSignIn()
    {
        var a = AddPlatformAdmin();
        var b = AddPlatformAdmin();
        _env.SignIn(a);

        var result = await _env.CreateAssignmentService()
            .SetRolesAsync(b, new SetAccessUserRolesRequest());

        Assert.Empty(ResultAssert.Ok(result));
    }

    [Fact]
    public async Task ListMembers_ActiveOnlyByDefault_RevokedOnRequest()
    {
        var a = AddPlatformAdmin();
        var b = AddPlatformAdmin();
        _env.Seed(db =>
        {
            var row = db.PlatformMembers.Single(m => m.UserId == b);
            row.RevokedAt = _env.UtcNow;
            row.MembershipGeneration++;
        });
        var svc = _env.CreatePlatformMembershipService();

        var active = await svc.ListMembersAsync();
        Assert.Equal(new[] { a }, active.Select(m => m.UserId));

        var all = await svc.ListMembersAsync(includeRevoked: true);
        Assert.Equal(2, all.Count);
        Assert.NotNull(all.Single(m => m.UserId == b).RevokedAt);
    }

    // REV-R2-01: the fragment legs carry the same provenance guard as
    // POST /platform/staff — a pending D-154 employee (open activation
    // token held by a tenant manager) or an unconfirmed non-member
    // must not receive platform membership or roles through them.

    [Fact]
    public async Task AddMember_PendingEmployee_Refused409_NoMembershipGranted()
    {
        var actor = AddPlatformAdmin();
        _env.SignIn(actor);
        var pending = Guid.NewGuid();
        _env.UserDirectory.PendingEmployees.Add(pending);
        _env.UserDirectory.UnconfirmedUsers.Add(pending);

        var result = await _env.CreatePlatformMembershipService().AddMemberAsync(pending);

        Assert.False(result.IsSuccess);
        Assert.Equal(AccessErrorKind.Conflict, result.Error!.Kind);
        Assert.False(await _env.CreatePlatformMembershipService().IsMemberAsync(pending));
    }

    [Fact]
    public async Task AddMember_UnconfirmedNonMember_Refused_ConfirmedAllowed()
    {
        var actor = AddPlatformAdmin();
        _env.SignIn(actor);
        var unconfirmed = Guid.NewGuid();
        _env.UserDirectory.UnconfirmedUsers.Add(unconfirmed);

        var refused = await _env.CreatePlatformMembershipService().AddMemberAsync(unconfirmed);
        Assert.False(refused.IsSuccess);
        Assert.Equal(AccessErrorKind.Conflict, refused.Error!.Kind);
        Assert.False(await _env.CreatePlatformMembershipService().IsMemberAsync(unconfirmed));

        var confirmed = Guid.NewGuid();
        var allowed = await _env.CreatePlatformMembershipService().AddMemberAsync(confirmed);
        Assert.True(allowed.IsSuccess, allowed.Error?.Message);
        Assert.True(await _env.CreatePlatformMembershipService().IsMemberAsync(confirmed));
    }

    [Fact]
    public async Task SetRoles_PendingEmployeeMember_Refused409_NoRolesGranted()
    {
        var actor = AddPlatformAdmin();
        _env.SignIn(actor);
        // Membership somehow already exists (granted before the
        // activation token was issued): the role leg still refuses.
        var pending = Guid.NewGuid();
        _env.Seed(db => db.PlatformMembers.Add(new AccessPlatformMember
        {
            UserId = pending,
            PlatformId = AccessScope.PlatformId,
            MembershipGeneration = 1,
            JoinedAt = _env.UtcNow,
            RevokedAt = null
        }));
        _env.Membership.Set(Platform, pending);
        _env.UserDirectory.PendingEmployees.Add(pending);

        var result = await _env.CreateAssignmentService().SetRolesAsync(pending,
            new SetAccessUserRolesRequest { RoleIds = new List<Guid> { _administrator.Id } });

        ResultAssert.Fails(result, AccessErrorKind.Conflict);
        Assert.Equal(0, _env.Read(db => db.Assignments.Count(a => a.UserId == pending)));
    }

    [Fact]
    public async Task MyAccess_PlatformScope_ReportsMfaEnrolled()
    {
        var a = AddPlatformAdmin();
        _env.SignIn(a);

        var before = ResultAssert.Ok(await _env.Access.GetMyAccessAsync());
        Assert.False(before.MfaEnrolled);

        _env.UserDirectory.MfaEnrolledUsers.Add(a);
        var after = ResultAssert.Ok(await _env.Access.GetMyAccessAsync());
        Assert.True(after.MfaEnrolled);
        Assert.True(after.IsMember);
    }
}
