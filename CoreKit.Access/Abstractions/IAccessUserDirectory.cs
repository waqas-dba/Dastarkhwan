namespace CoreKit.Access.Abstractions;

/// <summary>
/// Optional port that lets the Access module ask the host whether a user id belongs to a real, active
/// user. Access knows nothing about Identity, so the host supplies this (see
/// Dastarkhwan.Integration.Membership.IdentityAccessUserDirectory).
/// When the host registers nothing, the active check is skipped (the previous behaviour) — except
/// the last-administrator guard, which fails closed without this port (T4-02): an unverifiable
/// second administrator never counts as a sign-in-capable one.
/// </summary>
public interface IAccessUserDirectory
{
    Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// T4-02: whether the user can actually complete sign-in (active AND
    /// email-confirmed in Identity terms, AND MFA-enrolled when the host
    /// requires MFA — REV-R2-02). The last-administrator guard
    /// counts only holders who pass this, so a deactivated or unconfirmed
    /// second administrator cannot mask the removal of the only usable
    /// one. Default falls back to the active check for hosts/fakes that
    /// model nothing more.
    /// </summary>
    Task<bool> IsSignInCapableUserAsync(Guid userId, CancellationToken ct = default)
        => IsActiveUserAsync(userId, ct);

    /// <summary>
    /// T4-06: whether the user has an authenticator enrolled for platform
    /// sign-in, for the caller's own GET /platform/access/me. Default
    /// false for hosts/fakes without MFA.
    /// </summary>
    Task<bool> IsMfaEnrolledAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// REV-R2-01 provenance guard for GRANTING platform access (adding a
    /// platform member, assigning platform roles): the account must not
    /// be a pending D-154 employee (an open activation link is held by a
    /// tenant manager, so platform roles would hand the portal to
    /// whoever holds that link), and an account that is not already a
    /// platform member must have a confirmed email — MustChangePassword
    /// is NOT proof an admin created it, because pending employees share
    /// that flag. Existing members may roll forward while unconfirmed
    /// (admin-created staff awaiting verification), but an open
    /// activation token refuses even then. The host with Identity MUST
    /// override this; the default only models hosts/fakes with no
    /// employee-activation concept, where sign-in capability is the
    /// closest provenance signal available.
    /// </summary>
    /// <summary>
    /// B9 (UX-048): plain display names for audit actors, batch by user
    /// id. Access knows no user names, so the host supplies them;
    /// default empty (audit rows fall back to the short id).
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> GetDisplayNamesAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());

    async Task<bool> CanReceivePlatformGrantAsync(
        Guid userId, bool isExistingMember, CancellationToken ct = default)
        => isExistingMember || await IsSignInCapableUserAsync(userId, ct);
}
