namespace CoreKit.Identity.Contracts;

/// <summary>
/// A user's contact channels as Identity knows them: the account email and the
/// mobile number stored normalized to E.164 (D-044). PhoneNumber is null for
/// legacy accounts created before a phone was collected.
/// </summary>
public sealed record UserContact(string? Email, string? PhoneNumber);

/// <summary>
/// Public read-only contract for resolving a user's contact channels. Other
/// modules and integration adapters use this instead of Identity repositories —
/// for example, the platform's manual WhatsApp share (D-044) resolves the
/// tenant owner's number through it. Returns null when no such user exists.
/// </summary>
public interface IUserContactReader
{
    Task<UserContact?> GetContactAsync(Guid userId, CancellationToken ct = default);
}
