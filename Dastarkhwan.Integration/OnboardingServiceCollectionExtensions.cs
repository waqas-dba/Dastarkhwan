using Dastarkhwan.Integration.Onboarding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dastarkhwan.Integration;

public static class OnboardingServiceCollectionExtensions
{
    public static IServiceCollection AddDastarkhwanOnboarding(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<IOnboardingStatusService, OnboardingStatusService>();
        services.TryAddScoped<IOnboardingBusinessService, OnboardingBusinessService>();
        return services;
    }
}
