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

    /// <summary>T4-06: whether the user has a platform authenticator
    /// (TOTP) enrolled. Default false for fakes.</summary>
    Task<bool> IsMfaEnrolledAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// REV-R2-01: whether the user has an OPEN D-154 employee
    /// activation token (unused and unrevoked; expiry alone does not
    /// close it — the manager can reissue the link). While one is open
    /// the account is a pending employee whose activation link is held
    /// by a tenant manager, so it must never receive platform access.
    /// Default false for fakes.
    /// </summary>
    Task<bool> HasOpenAccountActivationTokenAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult(false);
}
