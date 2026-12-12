using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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
        limited.MapPost("/mfa/setup-with-token", async (PlatformMfaSetupWithTokenRequest request, IPlatformAuthService service, CancellationToken ct) =>
            (await service.BeginMfaEnrollmentWithTokenAsync(request.Auth, request.EnrollmentToken, ct)).ToHttpResult());
        limited.MapPost("/mfa/confirm", async (PlatformAuthRequest request, IPlatformAuthService service, CancellationToken ct) =>
            (await service.ConfirmMfaEnrollmentAsync(request, ct)).ToHttpResult());
        limited.MapPost("/login", async (PlatformAuthRequest request, IPlatformAuthService service, CancellationToken ct) =>
            (await service.LoginAsync(request, ct)).ToHttpResult());
        limited.MapPost("/logout", async (IPlatformAuthService service, CancellationToken ct) =>
            (await service.RevokePlatformTokenAsync(ct)).ToHttpResult())
            .RequireAuthorization(new Microsoft.AspNetCore.Authorization.AuthorizeAttribute
            {
                AuthenticationSchemes = "PlatformBearer"
            });
        return app;
    }

    private static void MapAuth(RouteGroupBuilder auth)
    {
        auth.MapGet("/me", async (IAuthService s, CancellationToken ct) =>
                (await s.GetCurrentUserAsync(ct)).ToHttpResult())
            .RequireAuthorization();

        // Self-service profile edit (D-146A): display name only — email is
        // immutable and the mobile is an unverified login identifier, so
        // neither changes here (see UpdateProfileRequest).
        auth.MapPut("/me/profile", async (UpdateProfileRequest r, IAuthService s, CancellationToken ct) =>
                (await s.UpdateProfileAsync(r, ct)).ToHttpResult())
            .RequireAuthorization()
            .RequireRateLimiting(IdentityRateLimiting.AuthPolicy);

        var limited = auth.MapGroup("").RequireRateLimiting(IdentityRateLimiting.AuthPolicy);

        // Public captcha configuration (B4): everything the sign-in widget
        // needs to render — enabled/mode/provider/public site key — and
        // nothing secret. Anonymous + rate-limited like the rest of the
        // auth surface; the platform sign-in page reads the same endpoint.
        // While captcha is off the answer advertises no provider/key, so
        // the client renders no widget and login is unchanged.
        limited.MapGet("/captcha-config", (IOptions<IdentityCaptchaOptions> captcha) =>
            {
                var o = captcha.Value;
                var enabled = o.Mode != CaptchaMode.Off;
                return Results.Ok(new CaptchaConfigDto(
                    enabled,
                    o.Mode switch
                    {
                        CaptchaMode.Always => "always",
                        CaptchaMode.OnSuspicious => "onSuspicious",
                        _ => "off"
                    },
                    enabled ? o.Provider.Trim().ToLowerInvariant() : null,
                    enabled ? o.SiteKey.Trim() : null));
            })
            .AllowAnonymous();

        // Login ALSO sets the dk_refresh cookie when the cookie session is
        // enabled (Option A, D-1xx); the JSON body is unchanged, so existing
        // bearer clients are unaffected.
        limited.MapPost("/login", async (LoginRequest r, IAuthService s, HttpContext http,
                IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var result = await s.LoginAsync(r, ct);
                if (result.IsSuccess)
                    RefreshCookieSession.Append(http, result.Value, cookieOptions.Value);
                return result.ToHttpResult();
            })
            .AllowAnonymous();

        // Refresh: a body token always wins (back-compat). With no body
        // token, the token comes from the dk_refresh cookie — and then the
        // CSRF header is required (see RefreshCookieSession). On success the
        // service has already rotated the token; the new one is set as the
        // cookie, replacing the presented (now revoked) one.
        limited.MapPost("/refresh", async (
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefreshTokenRequest? r,
                IAuthService s, HttpContext http,
                IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var request = r ?? new RefreshTokenRequest();
                if (string.IsNullOrWhiteSpace(request.RefreshToken)
                    && RefreshCookieSession.TryRead(http, cookieOptions.Value, out var cookieToken))
                {
                    if (!RefreshCookieSession.HasCsrfHeader(http))
                        return Common.IdentityResult.Failure(IdentityErrors.CsrfCheckFailed).ToHttpResult();
                    request = new RefreshTokenRequest { RefreshToken = cookieToken };
                }

                var result = await s.RefreshAsync(request, ct);
                if (result.IsSuccess)
                    RefreshCookieSession.Append(http, result.Value, cookieOptions.Value);
                return result.ToHttpResult();
            })
            .AllowAnonymous();

        // Logout: revokes the token's family (body token, or the cookie's
        // token under the same CSRF rule as refresh) and always clears the
        // cookie on a processed request, so the browser drops it even when
        // the presented token was already unknown/revoked.
        limited.MapPost("/logout", async (
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefreshTokenRequest? r,
                IAuthService s, HttpContext http,
                IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var request = r ?? new RefreshTokenRequest();
                if (string.IsNullOrWhiteSpace(request.RefreshToken)
                    && RefreshCookieSession.TryRead(http, cookieOptions.Value, out var cookieToken))
                {
                    if (!RefreshCookieSession.HasCsrfHeader(http))
                        return Common.IdentityResult.Failure(IdentityErrors.CsrfCheckFailed).ToHttpResult();
                    request = new RefreshTokenRequest { RefreshToken = cookieToken };
                }

                var result = await s.LogoutAsync(request, ct);
                if (result.IsSuccess)
                    RefreshCookieSession.Clear(http, cookieOptions.Value);
                return result.ToHttpResult();
            })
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

        // D-154 employee activation: anonymous + auth rate limit, sets
        // the password and confirms the email; no session is issued —
        // the employee then signs in normally.
        limited.MapPost("/activate-employee", async (ActivateEmployeeRequest r, IEmployeeAccountProvisioner s, CancellationToken ct) =>
                (await s.ActivateAsync(r?.Token ?? string.Empty, r?.NewPassword ?? string.Empty, ct)).ToHttpResult())
            .AllowAnonymous();

        // Self-service account deletion (B-21(b), D-128): filing the request
        // deactivates the account immediately (the deactivation leg); the
        // deletion itself is executed later from the platform surface.
        // Authenticated only — an anonymous caller has no account to delete.
        auth.MapPost("/account-deletion-request", async (AccountDeletionRequestInput input, IAccountDeletionService s, CancellationToken ct) =>
                (await s.RequestAsync(input, ct)).ToHttpResult())
            .RequireAuthorization()
            .RequireRateLimiting(IdentityRateLimiting.AuthPolicy);
        auth.MapDelete("/account-deletion-request", async (IAccountDeletionService s, CancellationToken ct) =>
                (await s.CancelOwnAsync(ct)).ToHttpResult())
            .RequireAuthorization()
            .RequireRateLimiting(IdentityRateLimiting.AuthPolicy);
        auth.MapGet("/account-deletion-request", async (IAccountDeletionService s, CancellationToken ct) =>
                (await s.GetOwnAsync(ct)).ToHttpResult())
            .RequireAuthorization();
    }

    private static void MapUsers(RouteGroupBuilder users, string basePath)
    {
        // Endpoint-level authorization (API-4, D-066), mirroring the platform
        // pattern the other platform mappings use (each platform endpoint
        // carries its own RequirePlatformScopePermission): the group requires an
        // authenticated caller, and EVERY endpoint additionally checks its
        // specific identity.* operation through the host's
        // IIdentityAdminAuthorizer before the handler runs. The service keeps
        // its own identical check (defense in depth) — but authorization no
        // longer rests solely on the host-gated group plus the service, so
        // mapping these routes anywhere else cannot silently drop the gate.
        users.RequireAuthorization();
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
        }).RequireIdentityAdminOperation(IdentityAdminOperation.ReadUsers);

        users.MapGet("/{id:guid}", async (Guid id, IUserService s, CancellationToken ct) =>
                (await s.GetAsync(id, ct)).ToHttpResult())
            .RequireIdentityAdminOperation(IdentityAdminOperation.ReadUsers);

        users.MapPost("/", async (CreateUserRequest r, IUserService s, CancellationToken ct) =>
        {
            var result = await s.CreateAsync(r, ct);

            return result.IsSuccess
                ? Results.Created($"{basePath}/{result.Value.Id}", result.Value)
                : result.ToHttpResult();
        }).RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy)
            .RequireIdentityAdminOperation(IdentityAdminOperation.CreateUsers);

        users.MapPut("/{id:guid}", async (Guid id, UpdateUserRequest r, IUserService s, CancellationToken ct) =>
                (await s.UpdateAsync(id, r, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy)
            .RequireIdentityAdminOperation(IdentityAdminOperation.UpdateUsers);

        users.MapDelete("/{id:guid}", async (Guid id, IUserService s, CancellationToken ct) =>
                (await s.DeleteAsync(id, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy)
            .RequireIdentityAdminOperation(IdentityAdminOperation.DeleteUsers);

        // Account deletion execution (B-21(b), D-128): the platform leg of
        // the self-service pipeline — executes a user's Pending request
        // under the DeleteUsers operation, with the last-owner and
        // last-administrator protections enforced in the service.
        users.MapGet("/deletion-requests", async (IAccountDeletionService s, CancellationToken ct) =>
                (await s.ListPendingAsync(ct)).ToHttpResult())
            .RequireIdentityAdminOperation(IdentityAdminOperation.ReadUsers);
        users.MapPost("/{id:guid}/deletion/execute", async (Guid id, IAccountDeletionService s, CancellationToken ct) =>
                (await s.ExecuteAsync(id, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy)
            .RequireIdentityAdminOperation(IdentityAdminOperation.DeleteUsers);

        users.MapPost("/{id:guid}/mfa/reset", async (Guid id, IPlatformAuthService s, CancellationToken ct) =>
                (await s.ResetMfaAsync(id, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy)
            .RequireIdentityAdminOperation(IdentityAdminOperation.UpdateUsers);

        users.MapPost("/{id:guid}/mfa/enrollment-token", async (Guid id, IPlatformAuthService s, CancellationToken ct) =>
                (await s.IssueEnrollmentTokenAsync(id, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AdminWritePolicy)
            .RequireIdentityAdminOperation(IdentityAdminOperation.UpdateUsers);
    }

    /// <summary>
    /// The endpoint-level gate behind MapUsers (API-4): resolves the host's
    /// IIdentityAdminAuthorizer from the request scope and refuses with the
    /// module's canonical access-denied ProblemDetails when the operation is
    /// not allowed — the endpoint-layer twin of the check UserService performs.
    /// </summary>
    private static RouteHandlerBuilder RequireIdentityAdminOperation(this RouteHandlerBuilder builder, IdentityAdminOperation operation)
        => builder.AddEndpointFilter(async (context, next) =>
        {
            var authorizer = context.HttpContext.RequestServices.GetRequiredService<IIdentityAdminAuthorizer>();
            if (!await authorizer.IsAllowedAsync(operation, context.HttpContext.RequestAborted))
                return Common.IdentityResult.Failure(IdentityErrors.AccessDenied(
                    "You do not have permission to perform this user-management operation.")).ToHttpResult();
            return await next(context);
        });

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
