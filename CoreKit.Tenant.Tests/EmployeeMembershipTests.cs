namespace CoreKit.Tenant.Tests;

/// <summary>D-154 trusted employee membership: pending add, suspend
/// (denied resolution, generation bump, cleanup event), reactivate,
/// last-owner/self protection.</summary>
public sealed class EmployeeMembershipTests : IDisposable
{
    private readonly TestEnv _env = new();
    private readonly TenantEntity _tenant;
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _employee = Guid.NewGuid();

    public EmployeeMembershipTests()
    {
        _tenant = _env.AddTenant("Acme", "acme");
        _env.CurrentTenant.Set(_tenant.Id);
        _env.AddMember(_tenant.Id, _owner, isOwner: true, isDefault: true);
    }

    public void Dispose() => _env.Dispose();
    private TenantMembershipService Svc => _env.CreateMembershipService();

    [Fact]
    public async Task PendingAdd_Idempotent_ThenSuspendDeniesAndReactivateRestores()
    {
        var added = await Svc.AddEmployeeMemberTrustedAsync(_tenant.Id, _employee);
        Assert.True(added.IsSuccess, added.Error?.Message);
        Assert.False(added.Value.IsOwner);
        // Idempotent retry (resumable create).
        Assert.True((await Svc.AddEmployeeMemberTrustedAsync(_tenant.Id, _employee)).IsSuccess);
        Assert.NotNull(await _env.MembershipReader.FindFreshAsync(_tenant.Id, _employee));

        var suspended = await Svc.SuspendEmployeeTrustedAsync(_tenant.Id, _employee, _owner);
        Assert.True(suspended.IsSuccess, suspended.Error?.Message);
        // Denied in membership resolution; listed as suspended employee.
        Assert.Null(await _env.MembershipReader.FindFreshAsync(_tenant.Id, _employee));
        Assert.False(await Svc.IsMemberAsync(_tenant.Id, _employee));
        var employees = await _env.MembershipReader.ListEmployeeMembersAsync(_tenant.Id);
        var row = Assert.Single(employees, e => e.UserId == _employee);
        Assert.NotNull(row.SuspendedAt);
        Assert.True(row.MembershipGeneration > 1);
        // Access-cleanup event published; assignable list excludes suspended.
        Assert.Single(_env.EventsOf<TenantMemberRemovedEvent>());
        Assert.DoesNotContain(await _env.MembershipReader.ListMembersAsync(_tenant.Id),
            m => m.UserId == _employee);
        // Re-adding a suspended employee answers employee.suspended.
        var readd = await Svc.AddEmployeeMemberTrustedAsync(_tenant.Id, _employee);
        Assert.True(readd.IsFailure);
        Assert.Equal("employee.suspended", readd.Error!.Code);

        var reactivated = await Svc.ReactivateEmployeeTrustedAsync(_tenant.Id, _employee);
        Assert.True(reactivated.IsSuccess, reactivated.Error?.Message);
        var info = await _env.MembershipReader.FindFreshAsync(_tenant.Id, _employee);
        Assert.NotNull(info);
        Assert.True(info!.MembershipGeneration > row.MembershipGeneration);
    }

    [Fact]
    public async Task Suspend_LastOwnerAndSelfBlocked()
    {
        var self = await Svc.SuspendEmployeeTrustedAsync(_tenant.Id, _owner, _owner);
        Assert.True(self.IsFailure);
        Assert.Equal("employee.self_deactivate", self.Error!.Code);

        var lastOwner = await Svc.SuspendEmployeeTrustedAsync(
            _tenant.Id, _owner, Guid.NewGuid());
        Assert.True(lastOwner.IsFailure);
        Assert.Equal("employee.last_owner", lastOwner.Error!.Code);
    }

    [Fact]
    public async Task SuspendedMember_ExcludedFromPreferredTenantAndUserList()
    {
        await Svc.AddEmployeeMemberTrustedAsync(_tenant.Id, _employee);
        await Svc.SuspendEmployeeTrustedAsync(_tenant.Id, _employee, _owner);
        var query = new TenantMembershipQuery(_env.Members);
        Assert.Null(await query.FindPreferredActiveTenantIdAsync(_employee));
        var summaries = await query.ListForUserAsync(_employee);
        Assert.All(summaries, s => Assert.False(s.IsActive));
        var list = await Svc.ListForUserAsync(_employee);
        Assert.True(list.IsSuccess);
        Assert.Empty(list.Value);
    }
}
