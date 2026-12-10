using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;

namespace CoreKit.Identity.Services;

/// <summary>
/// Public read-only contact lookup backed by Identity's user repository.
/// The phone is the stored E.164 normalized mobile (D-044); the raw as-typed
/// spelling is never exposed to other modules.
/// </summary>
internal sealed class UserContactReader : IUserContactReader
{
    private readonly IUserRepository _users;

    public UserContactReader(IUserRepository users) => _users = users;

    public async Task<UserContact?> GetContactAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return null;

        var user = await _users.FindByIdAsync(userId, ct);
        return user is null ? null : new UserContact(user.Email, user.NormalizedMobile, user.DisplayName);
    }

    public async Task<IReadOnlyDictionary<Guid, UserContact>> GetContactsAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        var users = await _users.FindByIdsAsync(userIds, ct);
        return users.ToDictionary(
            u => u.Id,
            u => new UserContact(u.Email, u.NormalizedMobile, u.DisplayName));
    }
}
