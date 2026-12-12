using CoreKit.Identity.Common;
using CoreKit.Identity.Models;

namespace CoreKit.Identity.Contracts;

/// <summary>
/// Self-service account deactivation→deletion (B-21(b), D-128, PRD §7/§9).
/// The user-facing leg is a REQUEST: filing it deactivates the account
/// immediately (the deactivation leg — sessions and tokens die with the
/// security-version bump the repository's deactivation performs) and records
/// a Pending request. The deletion leg is PLATFORM execution: a platform
/// administrator executes the pending request, which hard-deletes the user
/// under the module's standing protections — the last active administrator
/// cannot be removed, and a user who is the last owner of an active tenant
/// cannot be deleted (IUserDeletionGuard, §9) until ownership is transferred.
/// Retention periods and automated execution are explicitly out (D-128).
/// </summary>
public interface IAccountDeletionService
{
    /// <summary>Files the CURRENT user's deletion request and deactivates
    /// their account. Idempotent: a user with a Pending request gets that
    /// request back, never a second one. The last active administrator is
    /// refused (the platform must never lock itself out).</summary>
    Task<IdentityResult<AccountDeletionRequestDto>> RequestAsync(AccountDeletionRequestInput input, CancellationToken ct = default);

    /// <summary>Audit A-05: the current user cancels their own Pending
    /// request (reachable after reactivation).</summary>
    Task<IdentityResult<AccountDeletionRequestDto>> CancelOwnAsync(CancellationToken ct = default);

    /// <summary>The CURRENT user's latest deletion request, or not-found.</summary>
    Task<IdentityResult<AccountDeletionRequestDto>> GetOwnAsync(CancellationToken ct = default);

    /// <summary>The platform's pending-request list (platform user
    /// administration, ReadUsers).</summary>
    Task<IdentityResult<IReadOnlyList<AccountDeletionRequestDto>>> ListPendingAsync(CancellationToken ct = default);

    /// <summary>Platform execution of one user's Pending request
    /// (platform user administration, DeleteUsers): hard-deletes the user
    /// under the last-owner and last-administrator protections, publishes
    /// IdentityUserDeleted, and marks the request Executed — in one
    /// transaction.</summary>
    Task<IdentityResult<AccountDeletionRequestDto>> ExecuteAsync(Guid userId, CancellationToken ct = default);
}
