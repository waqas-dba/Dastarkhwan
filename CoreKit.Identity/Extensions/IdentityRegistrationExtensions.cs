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
        // Audit E-10: validators are registered once by AddIdentity
        // (D-135 one registration line per module); registering again here
        // duplicated every Identity IValidator<T>.
        services.AddOptions<IdentityRegistrationOptions>()
            .Bind(configuration.GetSection(IdentityRegistrationOptions.SectionName))
            .ValidateOnStart();

        services.TryAddScoped<IRegistrationService, RegistrationService>();
        return services;
    }
}
