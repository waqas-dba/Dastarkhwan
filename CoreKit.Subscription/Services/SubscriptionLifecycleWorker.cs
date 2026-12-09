using CoreKit.Access.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Sweeps due subscriptions across ALL tenants. The optional
/// <paramref name="rls"/> is the RLS system scope (RLS plan §5): it is only
/// registered when <c>Access:Rls:Enabled</c> is true, so while the flag is off
/// the parameter is null, <c>?.EnterSystem()</c> is a no-op, and this worker
/// constructs and runs identically. When the gate is activated, each pass runs
/// inside <c>EnterSystem()</c> so the cross-tenant sweep takes the policies'
/// system branch.
///
/// Uses adaptive backoff: a full batch loops immediately, a partial batch waits
/// one PollInterval, and an empty poll (or a failed dispatch) doubles the wait
/// up to MaxIdlePoll. This prevents log flooding during prolonged database
/// outages while keeping the sweep responsive when work is available.
/// </summary>
public sealed class SubscriptionLifecycleWorker(
    IServiceScopeFactory scopes, ILogger<SubscriptionLifecycleWorker> log, IRlsSystemScope? rls = null,
    SubscriptionLifecycleStatus? status = null, TimeProvider? time = null) : BackgroundService
{
    /// <summary>Upper bound for the idle backoff between empty polls.</summary>
    private static readonly TimeSpan MaxIdlePoll = TimeSpan.FromMinutes(5);

    /// <summary>Wait after a partial (non-empty, non-full) batch.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Idle backoff persists across iterations so an empty poll doubles the wait
        // each time, up to MaxIdlePoll. It resets whenever work is found.
        var idle = TimeSpan.FromSeconds(30);

        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = 0;

            try
            {
                using var _ = rls?.EnterSystem();
                await using var scope = scopes.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<ISubscriptionLifecycleProcessor>();
                processed = await processor.ProcessDueAsync(200, stoppingToken);
                if (processed > 0) log.LogInformation("Subscription lifecycle processed {Count} due records.", processed);
                // D-127 (B-20): record the sweep for the operator surface —
                // time, processed count, outcome only (see
                // SubscriptionLifecycleStatus). Optional dependency: a
                // composition without the status singleton runs unchanged.
                status?.RecordSuccess((time ?? TimeProvider.System).GetUtcNow().UtcDateTime, processed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogError(ex, "Subscription lifecycle processing failed; due records will be retried.");
                status?.RecordFailure((time ?? TimeProvider.System).GetUtcNow().UtcDateTime, ex.GetType().Name);
            }

            // Full batch: loop immediately. Partial batch: wait one PollInterval.
            // Empty poll: double the idle backoff, up to MaxIdlePoll.
            idle = processed >= 200
                ? TimeSpan.Zero
                : processed > 0
                    ? PollInterval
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
    }
}