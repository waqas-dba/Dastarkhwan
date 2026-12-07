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
    IServiceScopeFactory scopes, ILogger<SubscriptionLifecycleWorker> log, IRlsSystemScope? rls = null) : BackgroundService
{
    private static readonly TimeSpan MaxIdlePoll = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idle = TimeSpan.FromMinutes(1);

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
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogError(ex, "Subscription lifecycle processing failed; due records will be retried.");
            }

            idle = processed > 0
                ? TimeSpan.FromMinutes(1)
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