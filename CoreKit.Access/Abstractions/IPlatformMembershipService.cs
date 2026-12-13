namespace CoreKit.Access.Abstractions;

using CoreKit.Access.Contracts;
using CoreKit.Access.Models;

/// <summary>
/// Manages platform membership: add, revoke, and membership lookup. Independent of role assignments.
/// A platform member with no role assignments holds no permissions.
/// </summary>
public interface IPlatformMembershipService
{
    /// <summary>Adds a user as a platform member, or reactivates a revoked membership with a new generation.
    /// REV-R2-01: granting membership is provenance-guarded through
    /// <see cref="IAccessUserDirectory.CanReceivePlatformGrantAsync"/>
    /// (pending-employee / unconfirmed-non-member accounts are refused),
    /// so the fragment endpoint cannot bypass the staff-create guard.</summary>
    Task<PlatformMemberResult> AddMemberAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// AddMemberAsync for a caller that has ALREADY established account
    /// provenance itself: the orchestrated POST /platform/staff, which
    /// either created the account in the same request or passed the
    /// confirmed-email / existing-member / no-open-activation-token
    /// guard before calling. A just-created staff account is unconfirmed
    /// and not yet a member, so the guarded leg would refuse the very
    /// account the admin just created. Fragment/support endpoints must
    /// never call this — they use <see cref="AddMemberAsync"/>.
    /// Default falls back to the guarded leg.
    /// </summary>
    Task<PlatformMemberResult> AddMemberWithVerifiedProvenanceAsync(
        Guid userId, CancellationToken ct = default)
        => AddMemberAsync(userId, ct);

    /// <summary>Revokes platform membership. Role assignments remain but become inactive.</summary>
    Task<PlatformMemberResult> RevokeMemberAsync(Guid userId, CancellationToken ct = default);

    /// <summary>True when the user is an active (non-revoked) platform member.</summary>
    Task<bool> IsMemberAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// T4-03: every platform member row (active only, or including
    /// revoked when <paramref name="includeRevoked"/>), oldest join
    /// first. Unguarded read in the IsMemberAsync posture — the caller
    /// authorizes (GET /platform/access/members gates on
    /// access.assignments.read + identity.users.read, REV-R2-03, and
    /// composes Identity flags over this).
    /// Identity fields on the DTO stay null here; Access owns
    /// membership only.
    /// </summary>
    Task<IReadOnlyList<PlatformMemberDto>> ListMembersAsync(
        bool includeRevoked = false, CancellationToken ct = default);
}

/// <summary>Result of a platform membership operation.</summary>
public sealed record PlatformMemberResult(bool IsSuccess, AccessError? Error = null)
{
    public static PlatformMemberResult Ok() => new(true);
    public static PlatformMemberResult Fail(AccessErrorKind kind, string errorCode, string message) => new(false, new AccessError(kind, errorCode, message));
}