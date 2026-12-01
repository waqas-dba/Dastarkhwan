namespace CoreKit.Access.Abstractions;

/// <summary>
/// Optional port that lets the Access module ask the host whether a user id belongs to a real, active
/// user. Access knows nothing about Identity, so the host supplies this (see
/// Dastarkhwan.Integration.Membership.IdentityAccessUserDirectory).
/// When the host registers nothing, the check is skipped (the previous behaviour).
/// </summary>
public interface IAccessUserDirectory
{
    Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default);
}
