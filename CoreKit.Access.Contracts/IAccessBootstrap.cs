namespace CoreKit.Access.Contracts;

public interface IAccessBootstrap
{
    Task<bool> IsInitialPlatformAdminBootstrapAvailableAsync(CancellationToken ct = default);

    Task BootstrapInitialPlatformAdminAsync(Guid userId, CancellationToken ct = default);

    Task SyncPlatformAdministratorRoleAsync(CancellationToken ct = default);
}
