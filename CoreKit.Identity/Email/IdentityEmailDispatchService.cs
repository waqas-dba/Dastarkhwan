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
        _logger.LogInformation("Identity email dispatcher started");
        var idle = _options.PollInterval;
        var lastPurge = DateTime.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            int processed;
            try
            {
                using var scope = _services.CreateScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<IdentityEmailDispatcher>();
                processed = await dispatcher.DispatchPendingAsync(stoppingToken);

                var now = _time.GetUtcNow().UtcDateTime;
                if (now - lastPurge >= PurgeInterval)
                {
                    lastPurge = now;
                    var purged = await dispatcher.PurgeTerminalAsync(stoppingToken);
                    if (purged > 0)
                        _logger.LogInformation(
                            "Purged {Count} terminal queued-email rows past retention.", purged);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Type only in the message; the exception itself is attached
                // for the log sink. No payload data flows through here.
                _logger.LogError(ex, "Error in identity email dispatcher loop ({ErrorKind})",
                    ex.GetType().Name);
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

        _logger.LogInformation("Identity email dispatcher stopped");
    }
}
