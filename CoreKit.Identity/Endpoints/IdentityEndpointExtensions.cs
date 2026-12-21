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

        // B9 (UX-033): the signed-in platform member's OWN profile — the
        // routes the portal's My-profile dialog always called but which
        // never existed. Deliberately NOT on the anonymous `limited`
        // group: they inherit the platform group's PlatformBearer + host
        // gate (PipelineComposition.MapPlatformRoutes), so only a
        // fully MFA-completed platform session reaches them; mapped
        // standalone they still fail closed (no sub claim = not
        // authenticated in the service). Display name only, own account
        // only (sub claim) — email/mobile/roles/permissions are never
        // self-editable here; the tenant-plane /identity/auth/me pair
        // is the exact precedent (D-146A).
        auth.MapGet("/me", async (IAuthService s, CancellationToken ct) =>
                (await s.GetCurrentUserAsync(ct)).ToHttpResult());
        auth.MapPut("/me/profile", async (UpdateProfileRequest r, IAuthService s, CancellationToken ct) =>
                (await s.UpdateProfileAsync(r, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AuthPolicy);
        // Bilingual tutorials Phase B: the platform member's OWN tutorial
        // state, same service and shaping as the tenant plane. Like /me
        // above, deliberately no plain RequireAuthorization — the platform
        // group's PlatformBearer gate is the authorization, and the
        // default (tenant) scheme would refuse platform sessions.
        MapMyTutorials(auth, requireAuthorization: false);
        // Platform-plane captcha config (01 §4.9): platform login/MFA
        // accept captchaToken, so the platform sign-in page gets the
        // same public-safe config on its own plane instead of fetching
        // cross-plane or hardcoding the provider. Identical payload and
        // shaping as the tenant plane (CaptchaConfig below); anonymous
        // within the host-restricted platform group, platform.auth rate.
        limited.MapGet("/captcha-config",
            (IOptions<IdentityCaptchaOptions> captcha) => CaptchaConfig(captcha.Value));
        limited.MapPost("/mfa/setup", async (PlatformAuthRequest request, IPlatformAuthService service, CancellationToken ct) =>
            (await service.BeginMfaEnrollmentAsync(request, ct)).ToHttpResult());
        limited.MapPost("/mfa/setup-with-token", async (PlatformMfaSetupWithTokenRequest request, IPlatformAuthService service, CancellationToken ct) =>
            (await service.BeginMfaEnrollmentWithTokenAsync(request.Auth, request.EnrollmentToken, ct)).ToHttpResult());
        // AUTH-BE-02: confirm honours rememberMe like login — when it
        // issues a platform refresh family, the cookie is set here.
        limited.MapPost("/mfa/confirm", async (PlatformAuthRequest request, IPlatformAuthService service,
                HttpContext http, IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var result = await service.ConfirmMfaEnrollmentAsync(request, ct);
                if (result.IsSuccess)
                {
                    // REV-A-04: confirm revokes every pre-enrollment
                    // platform family; with no new family issued
                    // (absent rememberMe) the stale cookie is cleared
                    // instead of left presenting a dead session.
                    if (string.IsNullOrWhiteSpace(result.Value.RefreshToken))
                        RefreshCookieSession.ClearPlatform(http, cookieOptions.Value);
                    else
                        RefreshCookieSession.AppendPlatform(http, result.Value, cookieOptions.Value);
                }
                return result.ToHttpResult();
            });
        // Login sets the dk_platform_refresh cookie ONLY when the
        // request carried an explicit rememberMe (T5); absent keeps the
        // historic access-token-only response, cookie included.
        limited.MapPost("/login", async (PlatformAuthRequest request, IPlatformAuthService service,
                HttpContext http, IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var result = await service.LoginAsync(request, ct);
                if (result.IsSuccess)
                    RefreshCookieSession.AppendPlatform(http, result.Value, cookieOptions.Value);
                return result.ToHttpResult();
            });

        // T5 remembered-session refresh: cookie-only (a body token is
        // never accepted on the platform surface), CSRF header required.
        // AUTH-BE-04: its own higher rate limit (identity-refresh), not the
        // strict platform.auth credential limit. The rotated cookie
        // preserves the family's remember-me mode. AUTH-BE-05: a definitive
        // refusal (invalid/replay/expired) clears the cookie; a concurrent
        // rotation (409) or CSRF refusal does not.
        auth.MapPost("/refresh", async (IPlatformAuthService service,
                HttpContext http, IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                if (!RefreshCookieSession.TryReadPlatform(http, cookieOptions.Value, out var cookieToken))
                    return Common.IdentityResult.Failure<PlatformAuthResponse>(IdentityErrors.InvalidRefreshToken).ToHttpResult();
                if (!RefreshCookieSession.HasCsrfHeader(http))
                    return Common.IdentityResult.Failure<PlatformAuthResponse>(IdentityErrors.CsrfCheckFailed).ToHttpResult();

                var result = await service.RefreshAsync(cookieToken, ct);
                if (result.IsSuccess)
                    RefreshCookieSession.AppendPlatform(http, result.Value, cookieOptions.Value);
                else if (result.Error!.Code == IdentityErrors.InvalidRefreshToken.Code)
                    RefreshCookieSession.ClearPlatform(http, cookieOptions.Value);
                return result.ToHttpResult();
            })
            .RequireRateLimiting(IdentityRateLimiting.RefreshPolicy)
            .AllowAnonymous();

        // Logout: JTI revocation as before, PLUS (T5) revocation of the
        // platform refresh family when its cookie is presented — under
        // the CSRF header rule, since the cookie is what authorizes
        // that leg — and the cookie is cleared on a processed logout so
        // the browser drops it (never on CSRF failure, REV-D-01).
        // REV-T58-02: the access token lives 10
        // minutes, so requiring it here would strand a remembered
        // family when an idle admin clicks log out. The cookie leg
        // therefore works without a bearer token (possession of the
        // HttpOnly cookie + CSRF header authorizes revoking its own
        // family, exactly like tenant logout); the JTI leg still only
        // runs for an authenticated platform caller. Neither leg
        // present = not authenticated.
        limited.MapPost("/logout", async (IPlatformAuthService service,
                HttpContext http, IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var hasCookie = RefreshCookieSession.TryReadPlatform(
                    http, cookieOptions.Value, out var cookieToken);
                if (hasCookie && !RefreshCookieSession.HasCsrfHeader(http))
                {
                    // REV-D-01: do NOT clear the cookie on CSRF failure.
                    // Clearing here was a forced-logout vector: any
                    // cross-site POST (cookie sent under Lax top-level /
                    // same-site subdomain) could wipe the victim's
                    // remembered session cookie. Neither revocation nor
                    // clearing happens without the header.
                    return Common.IdentityResult.Failure(IdentityErrors.CsrfCheckFailed).ToHttpResult();
                }

                var result = await service.RevokePlatformTokenAsync(ct);
                if (hasCookie)
                {
                    await service.RevokePlatformRefreshFamilyAsync(cookieToken, ct);
                    RefreshCookieSession.ClearPlatform(http, cookieOptions.Value);
                    return Common.IdentityResult.Success().ToHttpResult();
                }
                RefreshCookieSession.ClearPlatform(http, cookieOptions.Value);
                return result.ToHttpResult();
            })
            .AllowAnonymous();
        return app;
    }

    /// <summary>The /me/tutorials trio both planes answer with (design
    /// 04 §3): GET state+progress, PUT partial state, PUT one progress
    /// row. Writes carry the AuthPolicy rate limit like profile edits.
    /// The tenant plane requires authorization explicitly; the platform
    /// plane inherits its group's PlatformBearer gate instead (the /me
    /// precedent), so only the flag differs.</summary>
    private static void MapMyTutorials(RouteGroupBuilder auth, bool requireAuthorization)
    {
        var get = auth.MapGet("/me/tutorials", async (IUserTutorialService s, CancellationToken ct) =>
            (await s.GetMyTutorialsAsync(ct)).ToHttpResult());
        var putState = auth.MapPut("/me/tutorials",
                async (UpdateUserTutorialsRequest r, IUserTutorialService s, CancellationToken ct) =>
                    (await s.UpdateMyTutorialsAsync(r, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AuthPolicy);
        var putProgress = auth.MapPut("/me/tutorials/{key}",
                async (string key, UpdateUserTutorialProgressRequest r, IUserTutorialService s, CancellationToken ct) =>
                    (await s.UpdateMyTutorialProgressAsync(key, r, ct)).ToHttpResult())
            .RequireRateLimiting(IdentityRateLimiting.AuthPolicy);

        if (requireAuthorization)
        {
            get.RequireAuthorization();
            putState.RequireAuthorization();
            putProgress.RequireAuthorization();
        }
    }

    /// <summary>The one captcha-config shaping both planes answer with:
    /// public-safe fields only; provider/site key are advertised only
    /// while captcha is enabled.</summary>
    private static IResult CaptchaConfig(IdentityCaptchaOptions o)
    {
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

        // Bilingual tutorials Phase B: own-account tutorial state beside
        // /me/profile. RequireAuthorization only — no permission key, no
        // entitlement (help is not a plan feature; design 04 §3/§4) — so
        // owners, employees and pre-tenant accounts all reach it. The
        // platform plane mirrors these routes (MapPlatformAuth).
        MapMyTutorials(auth, requireAuthorization: true);

        var limited = auth.MapGroup("").RequireRateLimiting(IdentityRateLimiting.AuthPolicy);

        // Public captcha configuration (B4): everything the sign-in widget
        // needs to render — enabled/mode/provider/public site key — and
        // nothing secret. Anonymous + rate-limited like the rest of the
        // auth surface. While captcha is off the answer advertises no
        // provider/key, so the client renders no widget and login is
        // unchanged. The platform plane mirrors this route.
        limited.MapGet("/captcha-config",
                (IOptions<IdentityCaptchaOptions> captcha) => CaptchaConfig(captcha.Value))
            .AllowAnonymous();

        // Login sets the dk_refresh cookie when the cookie session is
        // enabled (Option A, D-1xx). FA-SEC-08: the refresh token is
        // cookie-only — the JSON body carries accessToken/user and never
        // a refreshToken field (excluded at the DTO), in both remember-me
        // modes; the checkbox only chooses persistent vs session cookie.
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
        // AUTH-BE-04: refresh carries its own higher limit
        // (identity-refresh), not the strict credential limit.
        auth.MapPost("/refresh", async (
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefreshTokenRequest? r,
                IAuthService s, HttpContext http,
                IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var request = r ?? new RefreshTokenRequest();
                var fromCookie = false;
                if (string.IsNullOrWhiteSpace(request.RefreshToken)
                    && RefreshCookieSession.TryRead(http, cookieOptions.Value, out var cookieToken))
                {
                    if (!RefreshCookieSession.HasCsrfHeader(http))
                        return Common.IdentityResult.Failure(IdentityErrors.CsrfCheckFailed).ToHttpResult();
                    request = new RefreshTokenRequest { RefreshToken = cookieToken };
                    fromCookie = true;
                }

                var result = await s.RefreshAsync(request, ct);
                if (result.IsSuccess)
                    RefreshCookieSession.Append(http, result.Value, cookieOptions.Value);
                else if (fromCookie
                    && result.Error!.Code is var refusalCode
                    && (refusalCode == IdentityErrors.InvalidRefreshToken.Code
                        || refusalCode == IdentityEmailErrors.EmailNotConfirmed.Code))
                {
                    // AUTH-BE-05: definitive refusal of the cookie's token
                    // (invalid/replay/expired) clears the cookie so the
                    // browser stops presenting a dead session. REV-A-04:
                    // email_not_confirmed is equally definitive (the
                    // service revoked every family). Concurrent
                    // rotation (409) and transient failures keep it.
                    RefreshCookieSession.Clear(http, cookieOptions.Value);
                }
                return result.ToHttpResult();
            })
            .RequireRateLimiting(IdentityRateLimiting.RefreshPolicy)
            .AllowAnonymous();

        // Logout: revokes the token's family (body token wins; with no
        // body token, the cookie's token) and clears the cookie on a
        // processed request, so the browser drops it even when the
        // presented token was already unknown/revoked. Whenever the
        // cookie is present the CSRF header is required — the same rule
        // as platform logout — regardless of any body token.
        limited.MapPost("/logout", async (
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefreshTokenRequest? r,
                IAuthService s, HttpContext http,
                IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var request = r ?? new RefreshTokenRequest();
                var hasCookie = RefreshCookieSession.TryRead(
                    http, cookieOptions.Value, out var cookieToken);
                if (hasCookie && !RefreshCookieSession.HasCsrfHeader(http))
                {
                    // REV-D-01: neither revocation nor cookie clearing
                    // without the header — clearing on CSRF failure was
                    // a forced-logout vector. A body token must not
                    // bypass this: a garbage body token plus the
                    // victim's cookie (same-site POST) previously
                    // skipped the CSRF check and still cleared the
                    // cookie, ending the remembered session in the
                    // browser while its family stayed alive server-side.
                    // Body-token clients without the cookie are
                    // unaffected (possession of the token authorizes
                    // revoking its own family).
                    return Common.IdentityResult.Failure(IdentityErrors.CsrfCheckFailed).ToHttpResult();
                }
                if (string.IsNullOrWhiteSpace(request.RefreshToken) && hasCookie)
                    request = new RefreshTokenRequest { RefreshToken = cookieToken };

                var result = await s.LogoutAsync(request, ct);
                RefreshCookieSession.Clear(http, cookieOptions.Value);
                return result.ToHttpResult();
            })
            .AllowAnonymous();

        limited.MapPost("/change-password", async (ChangePasswordRequest r, IAuthService s,
                HttpContext http, IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var result = await s.ChangePasswordAsync(r, ct);
                // AUTH-BE-05: a successful change revokes every session
                // server-side; clear the cookie so the browser agrees.
                // REV-A-04: the platform cookie too — its family was
                // revoked with the rest (Set-Cookie path scopes the
                // clearing to the platform cookie wherever it is stored).
                if (result.IsSuccess)
                {
                    RefreshCookieSession.Clear(http, cookieOptions.Value);
                    RefreshCookieSession.ClearPlatform(http, cookieOptions.Value);
                }
                return result.ToHttpResult();
            })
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

        limited.MapPost("/reset-password", async (ResetPasswordRequest r, IPasswordResetService s,
                HttpContext http, IOptions<IdentityCookieSessionOptions> cookieOptions, CancellationToken ct) =>
            {
                var result = await s.ResetAsync(r, ct);
                // AUTH-BE-05: same as change-password — sessions are
                // revoked server-side, so the cookie goes too.
                // REV-A-04: platform cookie included, as above.
                if (result.IsSuccess)
                {
                    RefreshCookieSession.Clear(http, cookieOptions.Value);
                    RefreshCookieSession.ClearPlatform(http, cookieOptions.Value);
                }
                return result.ToHttpResult();
            })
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

        // Google sign-in (business accounts, central domain only):
        // start/callback redirects, mobile completion, link/unlink,
        // status — all on the identity-auth rate limit.
        GoogleSignInEndpointExtensions.Map(auth);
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

        // T4-05: identity audit read (admin user/MFA/login events),
        // newest first, under the same ReadUsers operation as the user
        // list. Literal segment, mapped before /{id:guid} for clarity.
        users.MapGet("/audit", async (
                int? page, int? pageSize, Guid? userId, string? eventType,
                IIdentityAuditLog s, CancellationToken ct) =>
                (await s.ListAsync(page ?? 1, pageSize ?? 50, userId, eventType, ct)).ToHttpResult())
            .RequireIdentityAdminOperation(IdentityAdminOperation.ReadUsers);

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
    // FA-DB-01: HttpContext item key that establishes platform scope for
    // the request. The literal is a cross-module contract with Access
    // (AccessScopeContextItemKeys.PlatformScope); Identity may not
    // reference Access for one constant, so the architecture parity test
    // pins the two literals together (tenant_id precedent, F-11).
    public const string PlatformScopeItemKey = "platform_scope";

    private static RouteHandlerBuilder RequireIdentityAdminOperation(this RouteHandlerBuilder builder, IdentityAdminOperation operation)
        => builder.AddEndpointFilter(async (context, next) =>
        {
            var authorizer = context.HttpContext.RequestServices.GetRequiredService<IIdentityAdminAuthorizer>();
            if (!await authorizer.IsAllowedAsync(operation, context.HttpContext.RequestAborted))
                return Common.IdentityResult.Failure(IdentityErrors.AccessDenied(
                    "You do not have permission to perform this user-management operation.")).ToHttpResult();
            // Check-then-scope: platform scope exists only after the
            // specific operation check passed. FA-DB-01 must-fix: the
            // handler then runs in RLS system scope (the
            // RequirePlatformScopePermissionFilter twin) — identity user
            // administration is cross-tenant by design and the
            // app.platform_scope leg admits only platform-plane Access
            // SELECTs, so a limited identity.users.* staff member would
            // otherwise see/write zero user rows under FORCE RLS.
            // Unregistered (partial composition only) = null = no-op.
            var items = context.HttpContext.Items;
            var hadPrevious = items.TryGetValue(PlatformScopeItemKey, out var previous);
            items[PlatformScopeItemKey] = true;
            using var system = context.HttpContext.RequestServices
                .GetService<IIdentitySystemScope>()?.EnterSystem();
            try { return await next(context); }
            finally
            {
                if (hadPrevious) items[PlatformScopeItemKey] = previous;
                else items.Remove(PlatformScopeItemKey);
            }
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
