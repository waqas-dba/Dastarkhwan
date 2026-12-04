namespace CoreKit.Identity.Contracts;

/// <summary>
/// Provides the set of user IDs that hold the platform Administrator role.
/// Implemented by Access module; consumed by Identity for last-administrator protection.
/// </summary>
public interface IPlatformAdministratorProvider
{
    Task<IReadOnlyList<Guid>> GetPlatformAdministratorUserIdsAsync(CancellationToken ct = default);

    /// <summary>
    /// Whether one user holds the platform Administrator role, as a targeted existence
    /// check (D-031). For per-token-issue callers (the platform-admin claims contributor)
    /// that need a boolean for the current user only; the full list above remains for
    /// last-administrator protection, which must count the whole set.
    /// </summary>
    Task<bool> IsPlatformAdministratorAsync(Guid userId, CancellationToken ct = default);
}

/// <summary>Checks active platform membership without coupling Identity to Access persistence.</summary>
public interface IPlatformMemberProvider
{
    Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default);
}
