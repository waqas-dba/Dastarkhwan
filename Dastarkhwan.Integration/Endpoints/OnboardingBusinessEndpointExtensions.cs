using Dastarkhwan.Integration.Onboarding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>Request to create a business during self-service onboarding.
/// D-175: name ONLY — no plan/cycle/trial/price field exists, so forged
/// plan inputs in the JSON are ignored by binding and can never influence
/// the auto-assigned default plan.</summary>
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
                var payload = new
                {
                    tenantId = result.TenantId,
                    name = result.Name,
                    subscriptionStarted = result.SubscriptionStarted,
                    planName = result.PlanName,
                    assignmentState = result.AssignmentState,
                    subscriptionStatus = result.SubscriptionStatus,
                    amountDue = result.AmountDue,
                    currency = result.Currency,
                    periodEndsAtUtc = result.PeriodEndsAtUtc,
                    message = result.Message,
                    accessToken = result.AccessToken,
                    accessTokenExpiresAt = result.AccessTokenExpiresAt
                };

                // 200 when the person already had a shop, 201 only when one was really created.
                // The Location now points at a route that exists (the owner can read it since the H2 fix).
                return result.AlreadyExisted
                    ? Results.Ok(payload)
                    : Results.Created($"/tenants/{result.TenantId}", payload);
            }

            // The canonical envelope (D-059, API-2): the old shape carried a
            // constant business-creation title and no type/traceId.
            // The title is now the canonical one for the status; the code —
            // borrowed from the owning module (Tenant/Identity) — is unchanged.
            var statusCode = result.StatusCode ?? StatusCodes.Status400BadRequest;
            return result.ErrorCode is not null
                ? CanonicalProblem.Create("onboarding", result.ErrorCode, result.Error!, statusCode,
                    CanonicalProblem.ErrorsExtension(result.FieldErrors))
                : CanonicalProblem.CreateUncoded(result.Error!, statusCode);
        })
        .RequireAuthorization()
        .RequireVerifiedEmail()
        .RequireRateLimiting(TenantEndpointExtensions.TenantWritePolicy);

        return app;
    }
}
