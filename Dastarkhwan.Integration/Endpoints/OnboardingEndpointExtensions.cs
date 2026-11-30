using Dastarkhwan.Integration.Onboarding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

public static class OnboardingEndpointExtensions
{
    public static IEndpointRouteBuilder MapOnboarding(this IEndpointRouteBuilder app, string prefix = "/onboarding")
    {
        prefix = CoreKit.Access.Common.EndpointRoutes.NormalizePrefix(prefix);
        var onboarding = app.MapGroup(prefix).WithTags("Onboarding");

        onboarding.MapGet("/status", async (IOnboardingStatusService s, CancellationToken ct) =>
        {
            var status = await s.GetAsync(ct);
            return status is null ? Results.Unauthorized() : Results.Ok(status);
        }).RequireAuthorization();

        return app;
    }
}
