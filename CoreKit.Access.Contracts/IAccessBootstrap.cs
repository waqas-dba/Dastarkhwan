namespace CoreKit.Access.Contracts;

public interface IAccessBootstrap
{
    Task BootstrapInitialPlatformAdminAsync(Guid userId, CancellationToken ct = default);

    Task SyncPlatformAdministratorRoleAsync(CancellationToken ct = default);
}
