using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Email;

/// <summary>
/// Polls the durable email queue and delivers through
/// <see cref="IdentityEmailDispatcher"/>. Idle polling backs off to 30s like
/// the outbox publisher; a full batch loops immediately. Terminal-row purge
/// runs hourly. A dispatch failure never kills the loop: queued mail simply
/// waits for the next poll, which is the point of persisting it.
/// </summary>
public sealed class IdentityEmailDispatchService : BackgroundService
{
    private static readonly TimeSpan MaxIdlePoll = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    private readonly IServiceProvider _services;
    private readonly IdentityEmailQueueOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityEmailDispatchService> _logger;

    public IdentityEmailDispatchService(
        IServiceProvider services,
        IOptions<IdentityEmailQueueOptions> options,
        TimeProvider time,
        ILogger<IdentityEmailDispatchService> logger)
    {
        _services = services;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[WORKER] Service started | Name=IdentityEmailDispatchService");
        var idle = _options.PollInterval;
        var lastPurge = DateTime.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            var stopwatch = Stopwatch.StartNew();
            int processed;
            int purged = 0;
            try
            {
                using var scope = _services.CreateScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<IdentityEmailDispatcher>();
                processed = await dispatcher.DispatchPendingAsync(stoppingToken);

                var now = _time.GetUtcNow().UtcDateTime;
                if (now - lastPurge >= PurgeInterval)
                {
                    lastPurge = now;
                    purged = await dispatcher.PurgeTerminalAsync(stoppingToken);
                    if (purged > 0)
                        _logger.LogInformation(
                            "[EMAIL] Retention purge | Purged={Purged} terminal rows past retention.", purged);
                }
                stopwatch.Stop();

                if (processed > 0 || purged > 0)
                    _logger.LogInformation(
                        "[WORKER] Processing cycle completed | Sent={Sent} | Purged={Purged} | DurationMs={DurationMs}",
                        processed, purged, stopwatch.ElapsedMilliseconds);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _logger.LogError(ex, "[WORKER] Processing cycle failed | ErrorType={ErrorType} | DurationMs={DurationMs}",
                    ex.GetType().Name, stopwatch.ElapsedMilliseconds);
                processed = 0;
            }

            if (processed >= _options.BatchSize)
            {
                idle = _options.PollInterval;
                continue;
            }
            idle = processed > 0
                ? _options.PollInterval
                : TimeSpan.FromTicks(Math.Min(idle.Ticks * 2, MaxIdlePoll.Ticks));

            try
            {
                await Task.Delay(idle, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("[WORKER] Service stopped | Name=IdentityEmailDispatchService");
    }
}
