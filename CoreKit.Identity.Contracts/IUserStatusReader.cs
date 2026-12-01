namespace CoreKit.Identity.Contracts;

/// <summary>
/// Public read-only contract for checking whether an Identity user exists and is active.
/// Other modules and integration adapters should use this contract instead of Identity repositories.
/// </summary>
public interface IUserStatusReader
{
    Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default);
}
