using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CoreKit.Identity.Services;

public interface IIdentityBackgroundWork
{
    /// <summary>Queues work to run in its own DI scope. Returns false when the queue is full.</summary>
    bool TryEnqueue(Func<IServiceProvider, CancellationToken, Task> work);
}

/// <summary>
/// Runs email sends off the request path so "forgot password" and "resend verification" take the same time
/// whether or not the account exists. In-process and best-effort: queued items are lost on shutdown. Use the
/// identity outbox instead if you need durable delivery.
/// </summary>
public sealed class IdentityBackgroundWorkQueue : BackgroundService, IIdentityBackgroundWork
{
    private readonly Channel<Func<IServiceProvider, CancellationToken, Task>> _channel =
        Channel.CreateBounded<Func<IServiceProvider, CancellationToken, Task>>(
            new BoundedChannelOptions(1000)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true
            });

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<IdentityBackgroundWorkQueue> _logger;

    public IdentityBackgroundWorkQueue(IServiceScopeFactory scopes, ILogger<IdentityBackgroundWorkQueue> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public bool TryEnqueue(Func<IServiceProvider, CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_channel.Writer.TryWrite(work))
            return true;
        _logger.LogWarning("Identity background work queue is full; dropping an item.");
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var work in _channel.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await using var scope = _scopes.CreateAsyncScope();
                    await work(scope.ServiceProvider, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Identity background work item failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
