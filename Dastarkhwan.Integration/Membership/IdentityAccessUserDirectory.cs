using CoreKit.Access.Abstractions;
using CoreKit.Identity.Interfaces;

namespace Dastarkhwan.Integration.Membership;

public sealed class IdentityAccessUserDirectory : IAccessUserDirectory
{
    private readonly IUserRepository _users;

    public IdentityAccessUserDirectory(IUserRepository users) => _users = users;

    public async Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;

        var user = await _users.FindByIdAsync(userId, ct);
        return user is not null && user.IsActive;
    }
}
