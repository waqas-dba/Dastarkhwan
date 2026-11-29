using CoreKit.Identity.Contracts;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Persistence;

namespace Dastarkhwan.Integration.Identity;

/// <summary>
/// A user may be deleted unless they are the only remaining owner of a tenant that still exists.
/// Blocking every owner of an active tenant and only checking sole ownership for non-active ones
// was inverted: an owner of an active tenant with co-owners must be deletable, while the sole owner
/// of any non-archived tenant must not.
/// </summary>
public sealed class UserDeletionGuard : IUserDeletionGuard
{
    private readonly ITenantMemberRepository _memberRepository;

    public UserDeletionGuard(ITenantMemberRepository memberRepository)
        => _memberRepository = memberRepository;

    public async Task<bool> CanDeleteUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;

        var memberships = await _memberRepository.ListForUserAsync(userId, ct);
        foreach (var membership in memberships)
        {
            if (!membership.IsOwner)
                continue;
            if (membership.Tenant.Status == TenantStatus.Archived)
                continue;
            if (membership.Tenant.Status != TenantStatus.Active)
                continue;
            if (await _memberRepository.CountOwnersAsync(membership.TenantId, ct) <= 1)
                return false;
        }

        return true;
    }
}
