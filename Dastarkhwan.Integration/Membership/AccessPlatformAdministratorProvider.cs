using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using CoreKit.Identity.Contracts;

namespace Dastarkhwan.Integration.Membership;

public sealed class AccessPlatformAdministratorProvider : IPlatformAdministratorProvider, IPlatformMemberProvider
{
    private readonly IAccessService _access;
    private readonly IPlatformMembershipService _members;
    public AccessPlatformAdministratorProvider(IAccessService access, IPlatformMembershipService members) { _access = access; _members = members; }

    public Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default) => _members.IsMemberAsync(userId, ct);

    public Task<IReadOnlyList<Guid>> GetPlatformAdministratorUserIdsAsync(CancellationToken ct = default)
    {
        var scope = AccessScope.ForPlatform(AccessScope.PlatformId);
        return _access.ListUserIdsWithRoleAsync(scope, "Administrator", null, ct);
    }

    public Task<bool> IsPlatformAdministratorAsync(Guid userId, CancellationToken ct = default)
    {
        var scope = AccessScope.ForPlatform(AccessScope.PlatformId);
        return _access.UserHasRoleAsync(scope, userId, "Administrator", null, ct);
    }
}
