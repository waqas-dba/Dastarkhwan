using CoreKit.Identity.Email;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Extensions;

public static class IdentityEmailQueueServiceCollectionExtensions
{
    /// <summary>
    /// CTO-06: registers the durable email queue (enqueue + leased dispatcher
    /// + hosted poll loop). The host still supplies the actual transport as
    /// <see cref="CoreKit.Identity.Interfaces.IIdentityEmailSender"/>; until
    /// it does, the Null sender makes the dispatcher retry/dead-letter
    /// truthfully instead of pretending mail was sent.
    /// </summary>
    public static IServiceCollection AddIdentityEmailQueue(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<IdentityEmailQueueOptions>()
            .Bind(configuration.GetSection(IdentityEmailQueueOptions.SectionName))
            .Validate(o => o.BatchSize >= 1, "Identity email queue BatchSize must be at least 1.")
            .Validate(o => o.MaxAttempts >= 1, "Identity email queue MaxAttempts must be at least 1.")
            .Validate(o => o.SendTimeout > TimeSpan.Zero && o.SendTimeout < o.LeaseDuration,
                "Identity email queue SendTimeout must be positive and shorter than LeaseDuration.")
            .Validate(o => (long)o.BatchSize * o.SendTimeout.Ticks < o.LeaseDuration.Ticks,
                "Identity email queue BatchSize × SendTimeout must be shorter than LeaseDuration " +
                "(the whole claimed batch must fit inside one lease).")
            .Validate(o => o.BaseBackoff > TimeSpan.Zero && o.MaxBackoff >= o.BaseBackoff,
                "Identity email queue backoff values are invalid.")
            .Validate(o => o.PollInterval > TimeSpan.Zero,
                "Identity email queue PollInterval must be positive.")
            .Validate(o => o.RetentionDays >= 1,
                "Identity email queue RetentionDays must be at least 1.")
            .ValidateOnStart();

        // Payload key derives from the validated JWT signing key (purpose-
        // labelled HKDF inside the protector), so no new secret to operate.
        services.TryAddSingleton(sp => new IdentityEmailPayloadProtector(
            sp.GetRequiredService<IOptions<JwtOptions>>().Value.SigningKey));
        services.TryAddScoped<IIdentityEmailQueue, IdentityEmailQueue>();
        services.TryAddScoped<IdentityEmailDispatcher>();
        services.AddHostedService<IdentityEmailDispatchService>();

        return services;
    }
}
