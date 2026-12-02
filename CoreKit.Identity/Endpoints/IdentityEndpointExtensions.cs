using CoreKit.Identity.Interfaces;
using Microsoft.AspNetCore.Routing;

namespace CoreKit.Identity.Endpoints;

public static class IdentityEndpointExtensions
{
    /// <summary>
    /// Maps the Identity HTTP API under a prefix (default "/Identity"). Optional: an app that wants
    /// its own routes can skip this and call the services directly.
    /// </summary>
    public static IEndpointRouteBuilder MapIdentity(this IEndpointRouteBuilder app, string prefix = "/identity")
    {
        prefix = NormalizePrefix(prefix);

        var Identity = app.MapGroup(prefix).WithTags("Identity");

        MapAuth(Identity.MapGroup("/auth"));

        return app;
    }

    /// <summary>Maps privileged user administration under the host-restricted platform route group.</summary>
    public static IEndpointRouteBuilder MapPlatformIdentityUsers(this IEndpointRouteBuilder app, string prefix = "/platform/users", string? locationPrefix = null)
    {
        prefix = NormalizePrefix(prefix);
        MapUsers(app.MapGroup(prefix).WithTags("Platform.Identity.Users"), NormalizePrefix(locationPrefix ?? prefix));
        return app;
    }

    public static IEndpointRouteBuilder MapPlatformAuth(this IEndpointRouteBuilder app, string prefix = "/platform/auth")
    {
        var auth = app.MapGroup(NormalizePrefix(prefix)).WithTags("Platform.Authentication");
        var limited = auth.MapGroup("").RequireRateLimiting("platform.auth").AllowAnonymous();
        limited.MapPost("/mfa/setup", async (PlatformAuthRequest request, IPlatformAuthService service, CancellationToken ct) =>
            (await service.BeginMfaEnrollmentAsync(request, ct)).ToHttpResult());
        limited.MapPost("/mfa/confirm", async (PlatformAuthRequest request, IPlatformAuthService service, CancellationToken ct) =>
            (await service.ConfirmMfaEnrollmentAsync(request, ct)).ToHttpResult());
        limited.MapPost("/login", async (PlatformAuthRequest request, IPlatformAuthService service, CancellationToken ct) =>
            (await service.LoginAsync(request, ct)).ToHttpResult());
        return app;
    }

    private static void MapAuth(RouteGroupBuilder auth)
    {
        auth.MapGet("/me", async (IAuthService s, CancellationToken ct) =>
                (await s.GetCurrentUserAsync(ct)).ToHttpResult())
            .RequireAuthorization();

        var limited = auth.MapGroup("").RequireRateLimiting(IdentityRateLimiting.AuthPolicy);

        limited.MapPost("/login", async (LoginRequest r, IAuthService s, CancellationToken ct) =>
                (await s.LoginAsync(r, ct)).ToHttpResult())
            .AllowAnonymous();

        limited.MapPost("/refresh", async (RefreshTokenRequest r, IAuthService s, CancellationToken ct) =>
                (await s.RefreshAsync(r, ct)).ToHttpResult())
            .AllowAnonymous();

        limited.MapPost("/logout", async (RefreshTokenRequest r, IAuthService s, CancellationToken ct) =>
                (await s.LogoutAsync(r, ct)).ToHttpResult())
            .AllowAnonymous();

        limited.MapPost("/change-password", async (ChangePasswordRequest r, IAuthService s, CancellationToken ct) =>
                (await s.ChangePasswordAsync(r, ct)).ToHttpResult())
            .RequireAuthorization();

        // Email verification
        limited.MapPost("/verify-email", async (VerifyEmailRequest r, IEmailVerificationService s, CancellationToken ct) =>
                (await s.VerifyAsync(r, ct)).ToHttpResult())
            .AllowAnonymous();

        limited.MapPost("/send-verification", async (IEmailVerificationService s, CancellationToken ct) =>
                (await s.SendToCurrentUserAsync(ct)).ToHttpResult())
            .RequireAuthorization();

        limited.MapPost("/resend-verification", async (ResendVerificationRequest r, IEmailVerificationService s, CancellationToken ct) =>
                (await s.ResendByEmailAsync(r, ct)).ToHttpResult())
            .AllowAnonymous();

        // Password recovery. Both routes are anonymous and rate limited. forgot-password always answers
        // success so it cannot be used to discover which emails have accounts.
        limited.MapPost("/forgot-password", async (ForgotPasswordRequest r, IPasswordResetService s, CancellationToken ct) =>
                (await s.RequestAsync(r, ct)).ToHttpResult())
            .AllowAnonymous();

        limited.MapPost("/reset-password", async (ResetPasswordRequest r, IPasswordResetService s, CancellationToken ct) =>
                (await s.ResetAsync(r, ct)).ToHttpResult())
            .AllowAnonymous();
    }

    private static void MapUsers(RouteGroupBuilder users, string basePath)
    {
        // Every user-management route requires a signed-in user; the service enforces the specific
        // identity.* permission through the host's IIdentityAdminAuthorizer.
        users.MapGet("/", async (
                string? search,
                bool? isActive,
                int? page,
                int? pageSize,
                IUserService s,
                CancellationToken ct) =>
        {
            var query = new UserListQuery
            {
                Search = search,
                IsActive = isActive,
                Page = page ?? 1,
                PageSize = pageSize ?? 20
            };

            return (await s.ListAsync(query, ct)).ToHttpResult();
        });

        users.MapGet("/{id:guid}", async (Guid id, IUserService s, CancellationToken ct) =>
                (await s.GetAsync(id, ct)).ToHttpResult());

        users.MapPost("/", async (CreateUserRequest r, IUserService s, CancellationToken ct) =>
        {
            var result = await s.CreateAsync(r, ct);

            return result.IsSuccess
                ? Results.Created($"{basePath}/{result.Value.Id}", result.Value)
                : result.ToHttpResult();
        }).RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy);

        users.MapPut("/{id:guid}", async (Guid id, UpdateUserRequest r, IUserService s, CancellationToken ct) =>
                (await s.UpdateAsync(id, r, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy);

        users.MapDelete("/{id:guid}", async (Guid id, IUserService s, CancellationToken ct) =>
                (await s.DeleteAsync(id, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy);

        users.MapPost("/{id:guid}/mfa/reset", async (Guid id, IPlatformAuthService s, CancellationToken ct) =>
                (await s.ResetMfaAsync(id, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy);
    }

    /// <summary>
    /// Normalises a route prefix: "Identity", "/Identity/" and "/Identity" all become "/Identity".
    /// An empty prefix stays empty.
    /// </summary>
    private static string NormalizePrefix(string? prefix)
    {
        var trimmed = (prefix ?? string.Empty).Trim().TrimEnd('/');

        return trimmed.Length == 0 || trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }
}
