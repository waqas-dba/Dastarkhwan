using CoreKit.Identity.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Validates that a user exists and is active in Identity before allowing them to become a tenant owner.
/// </summary>
public sealed class IdentityOwnerUserValidator : IOwnerUserValidator
{
    private readonly IUserStatusReader _users;

    public IdentityOwnerUserValidator(IUserStatusReader users)
    {
        _users = users;
    }

    public Task<bool> ValidateOwnerUserAsync(Guid userId, CancellationToken ct = default)
        => _users.IsActiveUserAsync(userId, ct);
}