using Microsoft.Extensions.Hosting;

namespace CoreKit.Access.Extensions;

internal sealed class PlatformAdministratorRoleSyncService : IHostedService
{
    private readonly IServiceProvider _root;
    private readonly IOptions<AccessOptions> _options;
    private readonly ILogger<PlatformAdministratorRoleSyncService> _logger;

    public PlatformAdministratorRoleSyncService(
        IServiceProvider root,
        IOptions<AccessOptions> options,
        ILogger<PlatformAdministratorRoleSyncService> logger)
    {
        _root = root;
        _options = options;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (!_options.Value.SyncAdministratorRoleOnStartup)
            return;

        using var scope = _root.CreateScope();
        var bootstrap = scope.ServiceProvider.GetRequiredService<IAccessBootstrap>();
        try
        {
            await bootstrap.SyncPlatformAdministratorRoleAsync(ct);
            _logger.LogInformation("The platform Administrator role is in sync with the permission catalog.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogCritical(ex, "The platform Administrator role could not be synced with the permission catalog.");
            throw;
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
