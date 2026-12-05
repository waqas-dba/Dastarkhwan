using CoreKit.Identity.Common;
using CoreKit.Identity.Interfaces;
using Dastarkhwan.Integration.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Dastarkhwan.Integration.Onboarding;

public static class RequireVerifiedEmailExtensions
{
    /// <summary>
    /// 403 auth.email_not_confirmed unless the signed-in user's email is confirmed in the database.
    /// Put it on every onboarding step (create business, create store, invite staff).
    /// </summary>
    public static TBuilder RequireVerifiedEmail<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.AddEndpointFilter(async (context, next) =>
        {
            var auth = context.HttpContext.RequestServices.GetRequiredService<IAuthService>();
            var current = await auth.GetCurrentUserAsync(context.HttpContext.RequestAborted);

            // The canonical envelope (D-059, API-2): these are Identity's own
            // errors (its codes and messages, its canonical titles for
            // 401/403); only the envelope is now formed the canonical way,
            // with type and traceId, like every other producer.
            if (current.IsFailure)
                return CanonicalProblem.Create(
                    "onboarding", IdentityErrors.NotAuthenticated.Code,
                    IdentityErrors.NotAuthenticated.Message, StatusCodes.Status401Unauthorized);

            if (!current.Value.EmailConfirmed)
                return CanonicalProblem.Create(
                    "onboarding", IdentityEmailErrors.EmailNotConfirmed.Code,
                    IdentityEmailErrors.EmailNotConfirmed.Message, StatusCodes.Status403Forbidden);

            return await next(context);
        });
}
