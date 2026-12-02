using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Tenant.Outbox;

public sealed class TenantOutboxPublisherService : BackgroundService
{
    private static readonly TimeSpan MaxIdlePoll = TimeSpan.FromSeconds(30);
    private readonly TenantOutboxDispatcher _dispatcher;
    private readonly TenantOutboxOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TenantOutboxPublisherService> _logger;

    public TenantOutboxPublisherService(
        TenantOutboxDispatcher dispatcher,
        IOptions<TenantOutboxOptions> options,
        TimeProvider time,
        ILogger<TenantOutboxPublisherService> logger)
    {
        _dispatcher = dispatcher;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Adaptive idle backoff, ported from IdentityOutboxPublisherService: a full batch
        // loops immediately, a partial batch waits one PollInterval, and an empty poll
        // (or a failed dispatch) doubles the wait up to MaxIdlePoll.
        var idle = _options.PollInterval;

        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = 0;

            try
            {
                processed = await _dispatcher.RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The tenant outbox publisher loop failed; it will retry.");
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
                await Task.Delay(idle, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}