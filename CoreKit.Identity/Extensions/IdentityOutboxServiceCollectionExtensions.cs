using CoreKit.Identity.Outbox;
using CoreKit.Identity.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Extensions;

public static class IdentityOutboxServiceCollectionExtensions
{
    public static IServiceCollection AddIdentityOutbox(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<IdentityOutboxOptions>(configuration.GetSection("Identity:Outbox"));

        services.TryAddScoped<IIdentityEventPublisher, IdentityOutboxPublisher>();
        services.TryAddScoped<IdentityOutboxDispatcher>();
        services.TryAddSingleton<IIdentityOutboxTransport, NullIdentityOutboxTransport>();

        services.AddHostedService<IdentityOutboxTransportGuard>();
        services.AddHostedService<IdentityOutboxPublisherService>();

        return services;
    }

    /// <summary>
    /// Default transport for standalone hosts without downstream consumers: logs and drops envelopes
    /// when <see cref="IdentityOutboxOptions.RequireConfiguredTransport"/> is false, or fails with RetryLater when true.
    /// </summary>
    private sealed class NullIdentityOutboxTransport : IIdentityOutboxTransport
    {
        private readonly IOptions<IdentityOutboxOptions> _options;
        private readonly ILogger<NullIdentityOutboxTransport> _logger;

        public NullIdentityOutboxTransport(
            IOptions<IdentityOutboxOptions> options,
            ILogger<NullIdentityOutboxTransport> logger)
        {
            _options = options;
            _logger = logger;
        }

        public Task<IdentityOutboxDeliveryResult> DeliverAsync(
            IdentityOutboxEnvelope envelope, CancellationToken ct = default)
        {
            if (_options.Value.RequireConfiguredTransport)
                return Task.FromResult(IdentityOutboxDeliveryResult.RetryLater("No transport configured"));

            _logger.LogWarning(
                "No IIdentityOutboxTransport configured; dropping standalone identity event {EventId} ({EventType}).",
                envelope.EventId, envelope.EventType);
            return Task.FromResult(IdentityOutboxDeliveryResult.Accepted());
        }
    }

    private sealed class IdentityOutboxTransportGuard : IHostedService
    {
        private readonly IServiceProvider _services;
        private readonly IOptions<IdentityOutboxOptions> _options;
        private readonly ILogger<IdentityOutboxTransportGuard> _logger;

        public IdentityOutboxTransportGuard(
            IServiceProvider services,
            IOptions<IdentityOutboxOptions> options,
            ILogger<IdentityOutboxTransportGuard> logger)
        {
            _services = services;
            _options = options;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken ct)
        {
            using var scope = _services.CreateScope();
            var transport = scope.ServiceProvider.GetRequiredService<IIdentityOutboxTransport>();
            if (transport is NullIdentityOutboxTransport)
            {
                if (_options.Value.RequireConfiguredTransport)
                    throw new InvalidOperationException("Identity outbox transport is not configured (NullIdentityOutboxTransport).");

                _logger.LogInformation("Identity outbox running without a downstream transport (standalone mode).");
            }
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
