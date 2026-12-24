using System.Diagnostics;
using CoreKit.Access.Contracts;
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
    private readonly IRlsSystemScope? _rls;

    public TenantOutboxPublisherService(
        TenantOutboxDispatcher dispatcher,
        IOptions<TenantOutboxOptions> options,
        TimeProvider time,
        ILogger<TenantOutboxPublisherService> logger,
        IRlsSystemScope? rls = null)
    {
        _dispatcher = dispatcher;
        _options = options.Value;
        _time = time;
        _logger = logger;
        // RLS system scope (RLS plan §5): registered unconditionally;
        // optional only for partial compositions.
        _rls = rls;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Adaptive idle backoff, ported from IdentityOutboxPublisherService: a full batch
        // loops immediately, a partial batch waits one PollInterval, and an empty poll
        // (or a failed dispatch) doubles the wait up to MaxIdlePoll.
        var idle = _options.PollInterval;
        _logger.LogInformation("[WORKER] Service started | Name=TenantOutboxPublisherService");

        while (!stoppingToken.IsCancellationRequested)
        {
            var stopwatch = Stopwatch.StartNew();
            var processed = 0;

            try
            {
                // The claim scan spans tenants; the dispatcher's delivery flow
                // (including Integration handlers) runs inside this async flow,
                // so the system scope entered here covers all of it.
                using var _ = _rls?.EnterSystem();
                processed = await _dispatcher.RunOnceAsync(stoppingToken);
                stopwatch.Stop();

                if (processed > 0)
                    _logger.LogInformation(
                        "[WORKER] Processing cycle completed | Claimed={Claimed} | DurationMs={DurationMs}",
                        processed, stopwatch.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _logger.LogError(ex,
                    "[WORKER] Processing cycle failed | ErrorType={ErrorType} | DurationMs={DurationMs}",
                    ex.GetType().Name, stopwatch.ElapsedMilliseconds);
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

        _logger.LogInformation("[WORKER] Service stopped | Name=TenantOutboxPublisherService");
    }
}