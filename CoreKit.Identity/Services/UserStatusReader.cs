using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;

namespace CoreKit.Identity.Services;

/// <summary>
/// Public read-only status lookup backed by Identity's user repository.
/// </summary>
internal sealed class UserStatusReader : IUserStatusReader
{
    private readonly IUserRepository _users;

    public UserStatusReader(IUserRepository users) => _users = users;

    public async Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;

        var user = await _users.FindByIdAsync(userId, ct);
        return user is not null && user.IsActive;
    }
}
