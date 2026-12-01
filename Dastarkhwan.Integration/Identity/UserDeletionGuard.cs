using CoreKit.Identity.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Identity;

/// <summary>
/// A user may be deleted unless they are the only remaining owner of a non-archived tenant.
/// </summary>
public sealed class UserDeletionGuard : IUserDeletionGuard
{
    private readonly ITenantMembershipQuery _membershipQuery;

    public UserDeletionGuard(ITenantMembershipQuery membershipQuery)
        => _membershipQuery = membershipQuery;

    public async Task<bool> CanDeleteUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;

        return !await _membershipQuery.IsSoleOwnerOfAnyActiveTenantAsync(userId, ct);
    }
}
