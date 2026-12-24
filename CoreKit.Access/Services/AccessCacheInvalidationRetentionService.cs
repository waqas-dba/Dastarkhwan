using System.Diagnostics;
using CoreKit.Access.Persistence;
using CoreKit.Access.Rls;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Access.Services;

/// <summary>
/// Periodically purges expired cross-instance cache-invalidation markers so the CacheInvalidations
/// table remains small and LatestInvalidationSinceAsync stays fast.
/// </summary>
internal sealed class AccessCacheInvalidationRetentionService : BackgroundService
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinRetention = TimeSpan.FromMinutes(10);
    private const int BatchSize = 1000;

    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<AccessOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<AccessCacheInvalidationRetentionService> _logger;
    private readonly RlsContext? _rls;

    public AccessCacheInvalidationRetentionService(
        IServiceScopeFactory scopes,
        IOptions<AccessOptions> options,
        TimeProvider time,
        ILogger<AccessCacheInvalidationRetentionService> logger,
        RlsContext? rls = null)
    {
        _scopes = scopes;
        _options = options;
        _time = time;
        _logger = logger;
        _rls = rls;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[WORKER] Service started | Name=AccessCacheInvalidationRetentionService");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ScanInterval, _time, stoppingToken);
                await PurgeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[WORKER] Retention pass failed | ErrorType={ErrorType}", ex.GetType().Name);
            }
        }

        _logger.LogInformation("[WORKER] Service stopped | Name=AccessCacheInvalidationRetentionService");
    }

    private async Task PurgeAsync(CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var ttl = TimeSpan.FromSeconds(Math.Max(_options.Value.CacheSeconds, 0) * 2L);
        var retention = ttl > MinRetention ? ttl : MinRetention;
        var cutoff = _time.GetUtcNow().UtcDateTime - retention;

        using var _ = _rls?.EnterSystem();
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();

        var totalDeleted = 0;
        int deleted;
        do
        {
            deleted = await db.CacheInvalidations
                .Where(x => x.OccurredAt < cutoff)
                .OrderBy(x => x.OccurredAt)
                .Take(BatchSize)
                .ExecuteDeleteAsync(ct);
            totalDeleted += deleted;
        } while (deleted == BatchSize);

        stopwatch.Stop();
        if (totalDeleted > 0)
            _logger.LogInformation(
                "[WORKER] Retention pass completed | Deleted={Deleted} | DurationMs={DurationMs}",
                totalDeleted, stopwatch.ElapsedMilliseconds);
        else
            _logger.LogDebug(
                "[WORKER] Retention pass completed | Nothing due | DurationMs={DurationMs}",
                stopwatch.ElapsedMilliseconds);
    }
}
