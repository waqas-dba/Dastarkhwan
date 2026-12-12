using CoreKit.Identity.Common;

namespace CoreKit.Identity.Contracts;

/// <summary>D-154 outcome of provisioning/reusing an employee account.</summary>
public enum EmployeeProvisionStatus
{
    /// <summary>New pending account created; activation token issued.</summary>
    Created,
    /// <summary>Exact email+mobile match, active and email-confirmed:
    /// reuse as-is, no token, contacts untouched.</summary>
    ReusedActive,
    /// <summary>Exact match but email unconfirmed. NO token is issued
    /// here: the orchestration may reissue only when the person is
    /// already a pending member of the same tenant (takeover guard);
    /// otherwise it answers employee.account_exists_unconfirmed.</summary>
    ReusedPending,
    /// <summary>Email/mobile match different accounts, or one matches
    /// and the other differs. Generic; reveals neither party.</summary>
    ContactConflict,
    /// <summary>Exact match on an inactive account. A tenant manager
    /// must never reactivate a global account.</summary>
    InactiveAccount,
    ValidationFailed
}

public sealed record EmployeeProvisionResult(
    EmployeeProvisionStatus Status,
    Guid? UserId,
    string? ActivationToken,
    DateTime? ActivationExpiresAt,
    string? Message);

public sealed record EmployeeActivationLink(string Token, DateTime ExpiresAt);

/// <summary>Account state for the employee list status projection.</summary>
public sealed record EmployeeAccountState(bool IsActive, bool EmailConfirmed);

/// <summary>
/// D-154 narrow Identity contract for manager-created employees.
/// Server-side only; Integration orchestration authorizes the manager
/// (tenant or branch level) before calling. Identity knows nothing of
/// tenants/branches beyond the tenant id stamped on activation tokens.
/// </summary>
public interface IEmployeeAccountProvisioner
{
    Task<EmployeeProvisionResult> ProvisionAsync(
        string displayName, string email, string mobile,
        Guid actorUserId, Guid tenantId, CancellationToken ct = default);

    /// <summary>Issues a fresh activation link for a pending employee
    /// (revokes prior). Null when the account is missing, inactive, or
    /// already activated/confirmed with a chosen password.</summary>
    Task<EmployeeActivationLink?> ReissueActivationAsync(
        Guid userId, Guid actorUserId, Guid tenantId, CancellationToken ct = default);

    /// <summary>Revokes outstanding activation links for this tenant
    /// (deactivate/remove). Best-effort state cleanup.</summary>
    Task RevokeActivationAsync(Guid userId, Guid tenantId, CancellationToken ct = default);

    /// <summary>Anonymous redemption: sets the password, confirms the
    /// email, clears MustChangePassword, bumps SecurityVersion and
    /// revokes refresh tokens atomically. Generic error for every
    /// token failure. No session is issued.</summary>
    Task<IdentityResult> ActivateAsync(
        string token, string newPassword, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, EmployeeAccountState>> GetStatesAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default);

    /// <summary>D-154 manager edit of display name / mobile with
    /// uniqueness. The orchestration guards shared accounts (pending
    /// or sole-tenant only); email is never changed here.</summary>
    Task<IdentityResult> UpdateDetailsAsync(
        Guid userId, string? displayName, string? mobile,
        Guid actorUserId, CancellationToken ct = default);
}

/// <summary>
/// Review M5 narrow port: redemption must prove the token's tenant
/// binding still holds — the person is still a member of that tenant
/// and not suspended/removed. Identity cannot read Tenant rows, so
/// Integration implements this over the Tenant membership reader.
/// Unwired = fail closed at redemption.
/// </summary>
public interface IEmployeeActivationMembershipGuard
{
    Task<bool> IsActiveMemberAsync(
        Guid tenantId, Guid userId, CancellationToken ct = default);
}

/// <summary>Anonymous activation request body.</summary>
public sealed record ActivateEmployeeRequest(string Token, string NewPassword);
