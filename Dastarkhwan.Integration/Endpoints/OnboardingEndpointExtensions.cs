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

        // OB-03: the status answer carries the derived readiness verdict,
        // computed fresh per request — no-store, so a payment verified or
        // a menu published a second ago flips the very next read and no
        // cache can resurrect a stale "incomplete". ?tenantId= selects
        // among the caller's OWN businesses (membership-validated in the
        // service; a foreign/missing id answers the same 404).
        onboarding.MapGet("/status", async (
            IOnboardingStatusService s, HttpContext http, Guid? tenantId, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var outcome = await s.GetAsync(tenantId, ct);
            if (outcome.TenantNotFound)
                return CanonicalProblem.Create("onboarding", "onboarding.tenant_not_found",
                    "That business was not found.", StatusCodes.Status404NotFound);
            return outcome.Status is null
                ? CanonicalProblem.Create("onboarding", "onboarding.unauthenticated",
                    "Sign in to continue.", StatusCodes.Status401Unauthorized)
                : Results.Ok(outcome.Status);
        }).RequireAuthorization();

        return app;
    }
}
