namespace CoreKit.Identity.Contracts;

/// <summary>
/// A user's contact channels as Identity knows them: the account email and the
/// mobile number stored normalized to E.164 (D-044). PhoneNumber is null for
/// legacy accounts created before a phone was collected.
/// </summary>
public sealed record UserContact(string? Email, string? PhoneNumber, string? DisplayName = null);

/// <summary>
/// Public read-only contract for resolving a user's contact channels. Other
/// modules and integration adapters use this instead of Identity repositories —
/// for example, the platform's manual WhatsApp share (D-044) resolves the
/// tenant owner's number through it. Returns null when no such user exists.
/// </summary>
public interface IUserContactReader
{
    Task<UserContact?> GetContactAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Batch form for list surfaces (D-146A, tenant member names):
    /// one lookup for the whole page instead of N+1. Ids with no user are
    /// simply absent from the result. The default implementation loops the
    /// single lookup so existing implementers keep working; the Identity
    /// implementation overrides it with one query.</summary>
    async Task<IReadOnlyDictionary<Guid, UserContact>> GetContactsAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, UserContact>();
        foreach (var userId in userIds.Distinct())
        {
            if (await GetContactAsync(userId, ct) is { } contact)
                result[userId] = contact;
        }
        return result;
    }
}
