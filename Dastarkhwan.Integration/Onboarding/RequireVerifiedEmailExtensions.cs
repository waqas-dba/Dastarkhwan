using CoreKit.Identity.Common;
using CoreKit.Identity.Interfaces;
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

            if (current.IsFailure)
                return Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "Unauthorized",
                    detail: IdentityErrors.NotAuthenticated.Message,
                    extensions: new Dictionary<string, object?> { ["errorCode"] = IdentityErrors.NotAuthenticated.Code });

            if (!current.Value.EmailConfirmed)
                return Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Forbidden",
                    detail: IdentityEmailErrors.EmailNotConfirmed.Message,
                    extensions: new Dictionary<string, object?> { ["errorCode"] = IdentityEmailErrors.EmailNotConfirmed.Code });

            return await next(context);
        });
}
