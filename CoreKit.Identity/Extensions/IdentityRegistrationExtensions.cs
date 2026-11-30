using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Services;
using CoreKit.Identity.Settings;

namespace CoreKit.Identity.Extensions;

public static class IdentityRegistrationExtensions
{
    /// <summary>Opt in to public self-registration. Call after AddIdentity().</summary>
    public static IServiceCollection AddIdentityRegistration(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<IdentityRegistrationOptions>()
            .Bind(configuration.GetSection(IdentityRegistrationOptions.SectionName));

        services.TryAddScoped<IRegistrationService, RegistrationService>();
        return services;
    }
}
