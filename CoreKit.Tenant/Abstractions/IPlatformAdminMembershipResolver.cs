namespace CoreKit.Tenant.Abstractions;

/// <summary>
/// Allows the tenant module to implicitly recognize platform administrators
/// as valid members of any tenant without hardcoding Access logic.
/// </summary>
public interface IPlatformAdminMembershipResolver
{
    Task<bool> IsPlatformAdminAsync(Guid userId, CancellationToken ct = default);
}
