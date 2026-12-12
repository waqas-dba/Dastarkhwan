namespace CoreKit.Identity.Contracts;

/// <summary>
/// Public read-only contract for checking whether an Identity user exists and is active.
/// Other modules and integration adapters should use this contract instead of Identity repositories.
/// </summary>
public interface IUserStatusReader
{
    Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default);

    /// <summary>D-153 (A-02): member/owner eligibility — active AND email
    /// confirmed. Default falls back to active-only for fakes.</summary>
    Task<bool> IsActiveConfirmedUserAsync(Guid userId, CancellationToken ct = default)
        => IsActiveUserAsync(userId, ct);
}
