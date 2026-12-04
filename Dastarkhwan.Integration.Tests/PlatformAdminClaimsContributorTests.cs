using CoreKit.Access.Contracts;
using CoreKit.Identity.Contracts;
using Dastarkhwan.Integration.Membership;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// D-034: the platform-admin claims contributor is registered, so the claim must be emitted
/// for exactly the users the targeted administrator check (D-031) confirms — one
/// platform_admin=true claim for a platform administrator, nothing for anyone else
/// (including platform members who do not hold the Administrator role: the provider's
/// answer is the role check, and the contributor adds nothing when it says no).
/// </summary>
public sealed class PlatformAdminClaimsContributorTests
{
    [Fact]
    public async Task Administrator_gets_exactly_one_platform_admin_claim()
    {
        var adminId = Guid.NewGuid();
        var provider = new FakePlatformAdministratorProvider(adminId);
        var contributor = new PlatformAdminClaimsContributor(provider);

        var claims = await contributor.GetClaimsAsync(adminId);

        var claim = Assert.Single(claims);
        Assert.Equal(CoreKitClaimTypes.PlatformAdmin, claim.Type);
        Assert.Equal("true", claim.Value);
        // The contributor must ask about the token's own user, nobody else.
        Assert.Equal(adminId, provider.LastCheckedUserId);
    }

    [Fact]
    public async Task Non_administrator_gets_no_claims()
    {
        var provider = new FakePlatformAdministratorProvider(Guid.NewGuid());
        var contributor = new PlatformAdminClaimsContributor(provider);
        var otherUserId = Guid.NewGuid();

        var claims = await contributor.GetClaimsAsync(otherUserId);

        Assert.Empty(claims);
        Assert.Equal(otherUserId, provider.LastCheckedUserId);
    }

    private sealed class FakePlatformAdministratorProvider : IPlatformAdministratorProvider
    {
        private readonly HashSet<Guid> _adminIds;

        public FakePlatformAdministratorProvider(params Guid[] adminIds)
            => _adminIds = new HashSet<Guid>(adminIds);

        public Guid? LastCheckedUserId { get; private set; }

        public Task<IReadOnlyList<Guid>> GetPlatformAdministratorUserIdsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>>(_adminIds.ToList());

        public Task<bool> IsPlatformAdministratorAsync(Guid userId, CancellationToken ct = default)
        {
            LastCheckedUserId = userId;
            return Task.FromResult(_adminIds.Contains(userId));
        }
    }
}
