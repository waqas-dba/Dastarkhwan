using Dastarkhwan.Integration.Onboarding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>Request to create a business during self-service onboarding.</summary>
public sealed class CreateOnboardingBusinessRequest
{
    public string Name { get; set; } = string.Empty;
}

public static class OnboardingBusinessEndpointExtensions
{
    public static IEndpointRouteBuilder MapOnboardingBusiness(
        this IEndpointRouteBuilder app, string prefix = "/onboarding")
    {
        prefix = CoreKit.Access.Common.EndpointRoutes.NormalizePrefix(prefix);
        var onboarding = app.MapGroup(prefix).WithTags("Onboarding");

        onboarding.MapPost("/business", async (
            CreateOnboardingBusinessRequest request,
            IOnboardingBusinessService service,
            CancellationToken ct) =>
        {
            var result = await service.CreateBusinessAsync(request.Name, ct);

            if (result.IsSuccess)
            {
                var payload = new { tenantId = result.TenantId, name = result.Name, subscriptionStarted = result.SubscriptionStarted, planName = result.PlanName };

                // 200 when the person already had a shop, 201 only when one was really created.
                // The Location now points at a route that exists (the owner can read it since the H2 fix).
                return result.AlreadyExisted
                    ? Results.Ok(payload)
                    : Results.Created($"/tenants/{result.TenantId}", payload);
            }

            return Results.Problem(
                    statusCode: result.StatusCode ?? StatusCodes.Status400BadRequest,
                    title: "Business creation failed",
                    detail: result.Error,
                    extensions: result.ErrorCode is not null
                        ? new Dictionary<string, object?> { ["errorCode"] = result.ErrorCode }
                        : null);
        })
        .RequireAuthorization()
        .RequireVerifiedEmail()
        .RequireRateLimiting(TenantEndpointExtensions.TenantWritePolicy);

        return app;
    }
}
