using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Settings;
using Microsoft.AspNetCore.Routing;

namespace CoreKit.Identity.Endpoints;

public static class IdentityRegistrationEndpointExtensions
{
    /// <summary>Maps POST {prefix}/auth/register. Opt-in; pair with AddIdentityRegistration().</summary>
    public static IEndpointRouteBuilder MapIdentityRegistration(this IEndpointRouteBuilder app, string prefix = "/identity")
    {
        prefix = NormalizePrefix(prefix);

        var auth = app.MapGroup(prefix).WithTags("Identity").MapGroup("/auth")
            .RequireRateLimiting(IdentityRateLimiting.AuthPolicy);

        auth.MapPost("/register", async (RegisterRequest r, IRegistrationService s, CancellationToken ct) =>
        {
            var result = await s.RegisterAsync(r, ct);
            return result.IsSuccess
                ? Results.Accepted(value: new RegistrationAcceptedResponse())
                : result.ToHttpResult();
        }).AllowAnonymous();

        return app;
    }

    private static string NormalizePrefix(string? prefix)
    {
        var trimmed = (prefix ?? string.Empty).Trim().TrimEnd('/');
        return trimmed.Length == 0 || trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }
}
