using CoreKit.Access.Abstractions;
using CoreKit.Identity.Contracts;

namespace Dastarkhwan.Integration.Membership;

public sealed class IdentityAccessUserDirectory : IAccessUserDirectory
{
    private readonly IUserStatusReader _users;

    public IdentityAccessUserDirectory(IUserStatusReader users) => _users = users;

    public Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default)
        => _users.IsActiveUserAsync(userId, ct);
}
