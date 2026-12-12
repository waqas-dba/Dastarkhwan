namespace CoreKit.Identity.Contracts;

/// <summary>D-153 tenant-safe employee lookup result: the minimum a manager
/// needs to confirm identity before adding a member. No contact channels.</summary>
public sealed record UserLookupDto(
    Guid UserId, string? DisplayName, bool EmailConfirmed, bool IsActive);

/// <summary>
/// Exact-identifier (email or mobile) lookup for member onboarding.
/// Server-side only; the endpoint layer gates it behind
/// tenants.members.manage (fresh) so it is not an enumeration surface.
/// </summary>
public interface IUserLookupReader
{
    Task<UserLookupDto?> FindByIdentifierAsync(string identifier, CancellationToken ct = default);
}
