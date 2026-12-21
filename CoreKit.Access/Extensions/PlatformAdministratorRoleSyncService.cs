using CoreKit.Access.Rls;
using Microsoft.Extensions.Hosting;

namespace CoreKit.Access.Extensions;

internal sealed class PlatformAdministratorRoleSyncService : IHostedService
{
    private readonly IServiceProvider _root;
    private readonly IOptions<AccessOptions> _options;
    private readonly ILogger<PlatformAdministratorRoleSyncService> _logger;
    private readonly RlsContext? _rls;

    public PlatformAdministratorRoleSyncService(
        IServiceProvider root,
        IOptions<AccessOptions> options,
        ILogger<PlatformAdministratorRoleSyncService> logger,
        RlsContext? rls = null)
    {
        _root = root;
        _options = options;
        _logger = logger;
        // RLS system scope (RLS plan §5): RlsContext is registered
        // unconditionally, so this startup write declares system scope even
        // while Access:Rls:Enabled is off (the 42501 root fix, 2026-12-21).
        // Optional only for partial compositions.
        _rls = rls;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (!_options.Value.SyncAdministratorRoleOnStartup)
            return;

        // The sync writes platform-scope role rows — system scope (RLS plan §5).
        using var _ = _rls?.EnterSystem();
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
