using System.Diagnostics;
using CoreKit.Access.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CoreKit.Notifications.Services;

/// <summary>
/// The one background service (existing host, no new worker
/// deployment, no broker): scan-derived fan-out, leased dispatch,
/// hourly retention. While the provider is not configured each
/// pass is a no-op (cursor seeds on first configured scan, so the
/// off period never buzzes late). Push down never breaks ordering —
/// inboxes + polling remain authoritative; a failed pass logs and
/// retries next poll.
/// </summary>
public sealed class PushDispatchWorker(
    IServiceScopeFactory scopes,
    ILogger<PushDispatchWorker> log,
    IRlsSystemScope? rls = null,
    TimeProvider? time = null) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    /// <summary>PostgreSQL SQLSTATE from anywhere in the exception
    /// chain, without touching messages/details (which can carry
    /// row values, identifiers included).</summary>
    internal static string? SqlStateOf(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException postgres
                && !string.IsNullOrWhiteSpace(postgres.SqlState))
                return postgres.SqlState;
        return null;
    }
    private static readonly TimeSpan RetentionInterval = TimeSpan.FromHours(1);
    private DateTime _lastRetentionUtc = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("[WORKER] Service started | Name=PushDispatchWorker");

        while (!stoppingToken.IsCancellationRequested)
        {
            var stopwatch = Stopwatch.StartNew();
            var fanned = 0;
            var attempted = 0;

            try
            {
                using var _ = rls?.EnterSystem();
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<NotificationsService>();
                fanned = await service.FanOutScanAsync(stoppingToken);
                attempted = await service.DispatchPendingAsync(stoppingToken);
                stopwatch.Stop();

                if (fanned > 0 || attempted > 0)
                    log.LogInformation(
                        "[WORKER] Processing cycle completed | Fanned={Fanned} | Attempted={Attempted} | DurationMs={DurationMs}",
                        fanned, attempted, stopwatch.ElapsedMilliseconds);

                var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                if (now - _lastRetentionUtc >= RetentionInterval)
                {
                    _lastRetentionUtc = now;
                    await service.RunRetentionAsync(stoppingToken);
                    log.LogInformation("[WORKER] Retention sweep completed");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                // Sanitized: exception TYPE (and provider SQL state
                // when present) only — never the exception object.
                // A DbUpdateException from a device write can carry
                // the identifier value in its inner detail, and the
                // identifier is credential-like: it must not reach
                // logs. The pass retries next poll either way.
                log.LogError(
                    "[WORKER] Processing cycle failed | ErrorType={ErrorType}{SqlState} | DurationMs={DurationMs}",
                    ex.GetType().Name,
                    SqlStateOf(ex) is { } state ? $", sqlstate={state}" : string.Empty,
                    stopwatch.ElapsedMilliseconds);
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        log.LogInformation("[WORKER] Service stopped | Name=PushDispatchWorker");
    }
}
