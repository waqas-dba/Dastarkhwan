using CoreKit.Tenant.Common;
using CoreKit.Tenant.Models;

namespace CoreKit.Tenant.Abstractions;

public interface ITenantMembershipService
{
    Task<TenantResult<IReadOnlyList<TenantMemberDto>>> ListMembersAsync(Guid tenantId, CancellationToken ct = default);

    Task<TenantResult<TenantMemberDto>> AddMemberAsync(
        Guid tenantId, AddTenantMemberRequest request, CancellationToken ct = default);

    /// <summary>The last owner of a tenant cannot be removed.</summary>
    Task<TenantResult> RemoveMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>The last owner of a tenant cannot lose ownership.</summary>
    Task<TenantResult<TenantMemberDto>> SetOwnerAsync(
        Guid tenantId, Guid userId, SetTenantOwnerRequest request, CancellationToken ct = default);

    /// <summary>The tenants a user belongs to. Allowed for the user themselves or for platform administrators.</summary>
    Task<TenantResult<IReadOnlyList<TenantMembershipDto>>> ListForUserAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Allowed for the user themselves or for platform administrators.</summary>
    Task<TenantResult> SetDefaultTenantAsync(Guid userId, Guid tenantId, CancellationToken ct = default);

    Task<bool> IsMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>D-154 TRUSTED internal path, Integration employee
    /// orchestration only (it authorizes first: tenant members.manage +
    /// assignments.manage, or branch assignments.manage in the target
    /// branch). Adds a non-owner member WITHOUT the confirmed-email
    /// eligibility gate, so a just-provisioned pending employee can hold
    /// membership + branch role while login stays blocked until
    /// activation. Idempotent for an already-active member; a suspended
    /// member answers employee.suspended. Never expose over HTTP.</summary>
    Task<TenantResult<TenantMemberDto>> AddEmployeeMemberTrustedAsync(
        Guid tenantId, Guid userId, CancellationToken ct = default)
        => Task.FromResult(TenantResult.Failure<TenantMemberDto>(
            new TenantError(TenantErrorKind.Forbidden, "forbidden", "Not supported.")));

    /// <summary>D-154 TRUSTED deactivate (orchestration authorizes):
    /// SuspendedAt + generation bump; assignment cleanup rides the
    /// member-removed access-revocation event. Last-owner and self
    /// protection enforced here. Never expose over HTTP.</summary>
    Task<TenantResult> SuspendEmployeeTrustedAsync(
        Guid tenantId, Guid userId, Guid actorUserId, CancellationToken ct = default)
        => Task.FromResult(TenantResult.Failure(
            new TenantError(TenantErrorKind.Forbidden, "forbidden", "Not supported.")));

    /// <summary>D-154 TRUSTED reactivate (orchestration authorizes,
    /// tenant members.manage only): clears SuspendedAt, generation bump;
    /// roles are not auto-restored. Never expose over HTTP.</summary>
    Task<TenantResult> ReactivateEmployeeTrustedAsync(
        Guid tenantId, Guid userId, CancellationToken ct = default)
        => Task.FromResult(TenantResult.Failure(
            new TenantError(TenantErrorKind.Forbidden, "forbidden", "Not supported.")));

    /// <summary>
    /// Removes all membership rows for a deleted user across all tenants.
    /// This is a system-level operation called when an Identity user is deleted.
    /// Since the user no longer exists, owner protection and authorization checks are bypassed.
    /// Returns the count of removed membership rows.
    /// </summary>
    Task<int> RemoveAllMembershipsForDeletedUserAsync(Guid userId, CancellationToken ct = default);
}