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
/// </summary>
public sealed class SubscriptionLifecycleWorker(
    IServiceScopeFactory scopes, ILogger<SubscriptionLifecycleWorker> log, IRlsSystemScope? rls = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var _ = rls?.EnterSystem();
                await using var scope = scopes.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<ISubscriptionLifecycleProcessor>();
                var count = await processor.ProcessDueAsync(200, stoppingToken);
                if (count > 0) log.LogInformation("Subscription lifecycle processed {Count} due records.", count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Subscription lifecycle processing failed; due records will be retried."); }
            await timer.WaitForNextTickAsync(stoppingToken);
        }
    }
}
