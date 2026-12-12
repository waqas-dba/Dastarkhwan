using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Tests.Support;

namespace CoreKit.Tenant.Tests;

/// <summary>
/// D-153: A-09 switch/default rejects non-Active tenants, and member-add
/// eligibility (confirmed email via IOwnerUserValidator) fails with the
/// clear tenant.user_not_eligible code.
/// </summary>
public sealed class BranchOnboardingTenantTests : IDisposable
{
    private readonly TestEnv _env = new();
    private readonly TenantEntity _tenant;

    public BranchOnboardingTenantTests()
    {
        _tenant = _env.AddTenant("Acme", "acme");
        _env.CurrentTenant.Set(_tenant.Id);
    }

    public void Dispose() => _env.Dispose();

    private sealed class StubValidator(bool eligible) : IOwnerUserValidator
    {
        public Task<bool> ValidateOwnerUserAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(eligible);
    }

    private TenantMembershipService Svc(bool eligible = true) => new(
        _env.Tenants, _env.Members, _env.Audit, _env.UnitOfWork, _env.Publisher, _env.Guard,
        _env.PlatformAccess, _env.Actor, _env.Permissions, _env.Time, _env.MembershipReader,
        new TenantOutbox(_env.Db), new StubValidator(eligible));

    [Theory]
    [InlineData(TenantStatus.Pending, "tenant.pending")]
    [InlineData(TenantStatus.Suspended, "tenant.suspended")]
    [InlineData(TenantStatus.Archived, "tenant.archived")]
    public async Task SetDefault_NonActiveTenant_Rejected(TenantStatus status, string code)
    {
        var user = Guid.NewGuid();
        var other = _env.AddTenant("Other", "other", status);
        _env.AddMember(_tenant.Id, user, isDefault: true);
        _env.AddMember(other.Id, user);

        var result = await Svc().SetDefaultTenantAsync(user, other.Id);

        Assert.True(result.IsFailure);
        Assert.Equal(code, result.Error!.Code);
        var members = _env.Read(db => db.Members.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.UserId == user).ToList());
        Assert.True(members.Single(m => m.TenantId == _tenant.Id).IsDefault);
    }

    [Fact]
    public async Task AddMember_IneligibleUser_ClearErrorCode()
    {
        var result = await Svc(eligible: false)
            .AddMemberAsync(_tenant.Id, new AddTenantMemberRequest { UserId = Guid.NewGuid() });

        Assert.True(result.IsFailure);
        Assert.Equal(TenantErrorKind.Validation, result.Error!.Kind);
        Assert.Equal("tenant.user_not_eligible", result.Error.Code);
    }

    [Fact]
    public async Task AddMember_EligibleUser_Succeeds()
    {
        var user = Guid.NewGuid();
        var result = await Svc()
            .AddMemberAsync(_tenant.Id, new AddTenantMemberRequest { UserId = user });
        Assert.True(result.IsSuccess, result.Error?.Message);
    }
}
