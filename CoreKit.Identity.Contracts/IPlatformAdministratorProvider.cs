namespace CoreKit.Identity.Contracts;

/// <summary>
/// Provides the set of user IDs that hold the platform Administrator role.
/// Implemented by Access module; consumed by Identity for last-administrator protection.
/// </summary>
public interface IPlatformAdministratorProvider
{
    Task<IReadOnlyList<Guid>> GetPlatformAdministratorUserIdsAsync(CancellationToken ct = default);
}

/// <summary>Checks active platform membership without coupling Identity to Access persistence.</summary>
public interface IPlatformMemberProvider
{
    Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default);
}
