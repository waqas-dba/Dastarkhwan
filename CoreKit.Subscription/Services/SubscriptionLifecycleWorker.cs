using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Services;

public sealed class SubscriptionLifecycleWorker(IServiceScopeFactory scopes, ILogger<SubscriptionLifecycleWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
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
