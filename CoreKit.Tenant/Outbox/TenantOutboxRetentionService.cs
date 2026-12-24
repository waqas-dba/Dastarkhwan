using System.Diagnostics;
using CoreKit.Access.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Tenant.Outbox;

public sealed class TenantOutboxRetentionOptions
{
    public const string SectionName = "Tenant:Outbox:Retention";
    public bool Enabled { get; set; } = true;
    public TimeSpan ScanInterval { get; set; } = TimeSpan.FromHours(6);
    public TimeSpan DeliveredRetention { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan DeadLetteredRetention { get; set; } = TimeSpan.FromDays(90);
    public int BatchSize { get; set; } = 1000;
}

public sealed class TenantOutboxRetentionService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TenantOutboxRetentionOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TenantOutboxRetentionService> _logger;
    private readonly IRlsSystemScope? _rls;

    public TenantOutboxRetentionService(
        IServiceScopeFactory scopes,
        IOptions<TenantOutboxRetentionOptions> options,
        TimeProvider time,
        ILogger<TenantOutboxRetentionService> logger,
        IRlsSystemScope? rls = null)
    {
        _scopes = scopes;
        _options = options.Value;
        _time = time;
        _logger = logger;
        // RLS system scope (RLS plan §5): registered unconditionally;
        // optional only for partial compositions.
        _rls = rls;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Tenant outbox retention is disabled.");
            return;
        }

        _logger.LogInformation("[WORKER] Service started | Name=TenantOutboxRetentionService");

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PurgeAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[WORKER] Retention pass failed | ErrorType={ErrorType}",
                    ex.GetType().Name);
            }

            try { await Task.Delay(_options.ScanInterval, _time, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        _logger.LogInformation("[WORKER] Service stopped | Name=TenantOutboxRetentionService");
    }

    private async Task PurgeAsync(CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        // The purge spans tenants (TENANT_OutboxMessages) — system scope (RLS plan §5).
        // The EF-filter analogue (D-081): the deletes bypass the context's fail-closed
        // tenant filter explicitly and carry their own status/cutoff predicates.
        using var _ = _rls?.EnterSystem();
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreKit.Tenant.Persistence.TenantDbContext>();
        var now = _time.GetUtcNow().UtcDateTime;
        var deliveredCutoff = now - _options.DeliveredRetention;
        var deadCutoff = now - _options.DeadLetteredRetention;

        var totalDelivered = 0;
        int deleted;
        do
        {
            deleted = await db.OutboxMessages.IgnoreQueryFilters()
                .Where(m => m.Status == CoreKit.Tenant.Entities.TenantOutboxStatus.Delivered
                         && m.DeliveredAt != null && m.DeliveredAt < deliveredCutoff)
                .OrderBy(m => m.DeliveredAt)
                .Take(_options.BatchSize)
                .ExecuteDeleteAsync(ct);
            totalDelivered += deleted;
        } while (deleted == _options.BatchSize);

        var totalDead = 0;
        do
        {
            deleted = await db.OutboxMessages.IgnoreQueryFilters()
                .Where(m => m.Status == CoreKit.Tenant.Entities.TenantOutboxStatus.DeadLettered
                         && m.DeadLetteredAt != null && m.DeadLetteredAt < deadCutoff)
                .OrderBy(m => m.DeadLetteredAt)
                .Take(_options.BatchSize)
                .ExecuteDeleteAsync(ct);
            totalDead += deleted;
        } while (deleted == _options.BatchSize);

        stopwatch.Stop();
        _logger.LogInformation(
            "[WORKER] Retention pass completed | DeletedDelivered={Delivered} | DeletedDeadLettered={Dead} | DurationMs={DurationMs}",
            totalDelivered, totalDead, stopwatch.ElapsedMilliseconds);
    }
}

public static class TenantOutboxRetentionExtensions
{
    public static IServiceCollection AddTenantOutboxRetention(
        this IServiceCollection services, Action<TenantOutboxRetentionOptions>? configure = null)
    {
        var builder = services.AddOptions<TenantOutboxRetentionOptions>();
        if (configure is not null) builder.Configure(configure);
        builder
            .Validate(o => o.ScanInterval > TimeSpan.Zero, "ScanInterval must be positive.")
            .Validate(o => o.DeliveredRetention > TimeSpan.Zero, "DeliveredRetention must be positive.")
            .Validate(o => o.DeadLetteredRetention >= o.DeliveredRetention,
                "DeadLetteredRetention >= DeliveredRetention.")
            .Validate(o => o.BatchSize >= 1, "BatchSize must be at least 1.")
            .ValidateOnStart();
        services.AddHostedService<TenantOutboxRetentionService>();
        return services;
    }
}