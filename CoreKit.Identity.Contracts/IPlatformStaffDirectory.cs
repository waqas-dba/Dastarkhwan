namespace CoreKit.Identity.Contracts;

/// <summary>
/// The Identity facts the platform staff surfaces compose over Access
/// membership/assignments (T4-03 member list, T4-04 staff creation
/// roll-forward): contact channels plus the sign-in posture flags.
/// No credential material, ever.
/// </summary>
public sealed record PlatformStaffUserSummary(
    Guid UserId,
    string? DisplayName,
    string? Email,
    string? Mobile,
    bool IsActive,
    bool EmailConfirmed,
    bool MfaEnrolled,
    bool MustChangePassword,
    // REV-R2-01: an open (unused + unrevoked) D-154 employee
    // activation token — the roll-forward provenance guard refuses
    // such accounts outright, whatever the other flags say.
    bool HasOpenActivationToken = false);

/// <summary>
/// Batch summary read for platform staff composition. Unguarded in the
/// IUserContactReader posture — the endpoint layer gates the surface
/// (access.assignments.read + identity.users.read for the member list,
/// REV-R2-03; the three staff-create permissions for POST
/// /platform/staff) before composing, so this read must not re-gate
/// and hide flags from a caller the route already authorized. Ids
/// with no user are absent.
/// </summary>
public interface IPlatformStaffDirectory
{
    Task<IReadOnlyDictionary<Guid, PlatformStaffUserSummary>> GetSummariesAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default);
}
