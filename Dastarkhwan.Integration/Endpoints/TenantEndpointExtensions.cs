using CoreKit.Access.Abstractions;
using CoreKit.Access.Common;
using CoreKit.Access.Contracts;
using CoreKit.Access.Endpoints;
using CoreKit.Identity.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Common;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Endpoints;
using CoreKit.Tenant.Models;
using Dastarkhwan.Integration.Authorization;
using Dastarkhwan.Integration.Onboarding;
using Dastarkhwan.Integration.Validation;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Threading.RateLimiting;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// Maps the tenant HTTP API under a prefix (default "/tenants"). Optional: an app that wants its own
/// routes can skip this and call the services directly.
/// </summary>
public static class TenantEndpointExtensions
{
    public const string TenantWritePolicy = "tenant.write";

    public static IEndpointRouteBuilder MapTenants(this IEndpointRouteBuilder app, string prefix = "/tenants")
    {
        prefix = EndpointRoutes.NormalizePrefix(prefix);

        var tenants = app.MapGroup(prefix).WithTags("Tenants");

        MapTenantRoutes(tenants, prefix);
        MapSettingRoutes(tenants.MapGroup("/{tenantId:guid}/settings").ScopeToRouteTenant("tenantId"));
        MapMemberRoutes(tenants.MapGroup("/{tenantId:guid}/members").ScopeToRouteTenant("tenantId"));

        tenants.MapGet("/{tenantId:guid}/audit", async (
                Guid tenantId, int? page, int? pageSize, ITenantAuditLog s, CancellationToken ct) =>
            (await s.ListAsync(tenantId, new TenantAuditQuery { Page = page ?? 1, PageSize = pageSize ?? 50 }, ct)).ToHttpResult())
            .ScopeToRouteTenant("tenantId")
            .RequireAccessPermission(TenantPermissionNames.AuditRead);

        // Tenant switching (H4): validates active membership in the target tenant, updates the
        // user's default tenant, and mints a fresh access token carrying the new tenant_id claim.
        app.MapPost("/identity/auth/switch-tenant", async (
                SwitchTenantRequest request,
                HttpContext http,
                ITenantActor actor,
                ITenantMembershipService memberships,
                CoreKit.Identity.Contracts.IUserAccessTokenIssuer tokenIssuer,
                CancellationToken ct) =>
        {
            if (request is null)
                return CanonicalProblem.Create("tenant", "tenant.validation", "A valid tenantId is required.", StatusCodes.Status400BadRequest);
            // Shape validation (FluentValidation Stage 4):
            // SwitchTenantRequestValidator lifts the former inline
            // empty-tenantId check verbatim — same code, same message, same
            // first-message rendering through CanonicalProblem. The
            // validator is resolved from the request services with the
            // direct-construction fallback the module services use for
            // optional validator injection, so a host that maps these
            // routes without AddDastarkhwanIntegration keeps working. The
            // membership check below is authorization and is untouched.
            var switchValidator = http.RequestServices.GetService<IValidator<SwitchTenantRequest>>()
                ?? new SwitchTenantRequestValidator();
            var switchValidation = await switchValidator.ValidateAsync(request, ct);
            if (!switchValidation.IsValid)
                return CanonicalProblem.Create("tenant", "tenant.validation", switchValidation.Errors[0].ErrorMessage, StatusCodes.Status400BadRequest,
                    CanonicalProblem.ErrorsExtension(switchValidation));
            if (actor.UserId is not { } userId || userId == Guid.Empty)
                return CanonicalProblem.Create("auth", "auth.not_authenticated", "You are not signed in.", StatusCodes.Status401Unauthorized);

            var switched = await memberships.SetDefaultTenantAsync(userId, request.TenantId, ct);
            if (switched.IsFailure)
                return switched.ToHttpResult();

            var token = await tokenIssuer.IssueForCurrentUserAsync(ct);
            return token is null
                ? CanonicalProblem.Create("auth", "auth.not_authenticated", "Unable to issue a token for the current user.", StatusCodes.Status401Unauthorized)
                : Results.Ok(new { tenantId = request.TenantId, accessToken = token.AccessToken, accessTokenExpiresAt = token.AccessTokenExpiresAt });
        }).WithTags("Identity").RequireAuthorization().RequireRateLimiting(TenantWritePolicy);

        return app;
    }

    public sealed record SwitchTenantRequest(Guid TenantId);

    public sealed record LookupMemberRequest(string Identifier);

    /// <summary>Maps tenant lifecycle administration at platform scope, on the platform host only.</summary>
    public static IEndpointRouteBuilder MapPlatformTenants(this IEndpointRouteBuilder app, string prefix = "/platform/tenants", string? locationPrefix = null)
    {
        prefix = EndpointRoutes.NormalizePrefix(prefix);
        var createdPath = EndpointRoutes.NormalizePrefix(locationPrefix ?? prefix);
        var tenants = app.MapGroup(prefix).WithTags("Platform.Tenants");
        tenants.MapGet("/", async (string? search, TenantStatus? status, int? page, int? pageSize,
                string? sort, bool? desc, ITenantService s, IStoreResolver stores,
                ITenantMembershipReader members, IUserContactReader contacts,
                IPlatformSubscriptionService subscriptions, CancellationToken ct) =>
            {
                var result = await s.ListAsync(new TenantListQuery
                {
                    Search = search, Status = status, Page = page ?? 1, PageSize = pageSize ?? 20,
                    SortBy = sort, SortDescending = desc ?? false
                }, ct);
                if (result.IsSuccess)
                    await EnrichTenantListAsync(result.Value!.Items, stores, members, contacts, subscriptions, ct);
                return result.ToHttpResult();
            })
            .RequirePlatformScopePermission(TenantPermissionNames.Platform);
        tenants.MapPost("/", async (CreateTenantRequest r, ITenantService s, CancellationToken ct) =>
        {
            var result = await s.CreateAsync(r, ct);
            return result.IsSuccess ? Results.Created($"{createdPath}/{result.Value.Id}", result.Value) : result.ToHttpResult();
        }).RequirePlatformScopePermission(TenantPermissionNames.Create).RequireRateLimiting(TenantWritePolicy);
        tenants.MapPost("/{id:guid}/activate", async (Guid id, ITenantService s, CancellationToken ct) =>
            (await s.ActivateAsync(id, ct)).ToHttpResult())
            .RequirePlatformScopePermission(TenantPermissionNames.ManageStatus).RequireRateLimiting(TenantWritePolicy);
        tenants.MapPost("/{id:guid}/suspend", async (Guid id, ChangeTenantStatusRequest? r, ITenantService s, CancellationToken ct) =>
            (await s.SuspendAsync(id, r ?? new ChangeTenantStatusRequest(), ct)).ToHttpResult())
            .RequirePlatformScopePermission(TenantPermissionNames.ManageStatus).RequireRateLimiting(TenantWritePolicy);
        tenants.MapPost("/{id:guid}/archive", async (Guid id, ChangeTenantStatusRequest? r, ITenantService s, CancellationToken ct) =>
            (await s.ArchiveAsync(id, r ?? new ChangeTenantStatusRequest(), ct)).ToHttpResult())
            .RequirePlatformScopePermission(TenantPermissionNames.ManageStatus).RequireRateLimiting(TenantWritePolicy);
        tenants.MapPost("/{id:guid}/restore", async (Guid id, ITenantService s, CancellationToken ct) =>
            (await s.RestoreAsync(id, ct)).ToHttpResult())
            .RequirePlatformScopePermission(TenantPermissionNames.ManageStatus).RequireRateLimiting(TenantWritePolicy);
        // Optional {reason} body, same shape as suspend/archive: an absent
        // body stays valid (backward compatible) and the reason, when sent,
        // is recorded in the audit detail by the service. DELETE gets no
        // minimal-API body inference (unlike the suspend/archive POSTs), so
        // [FromBody] must be explicit or endpoint creation throws at startup.
        tenants.MapDelete("/{id:guid}", async (Guid id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ChangeTenantStatusRequest? r, ITenantService s, CancellationToken ct) =>
            (await s.DeleteAsync(id, r ?? new ChangeTenantStatusRequest(), ct)).ToHttpResult())
            .RequirePlatformScopePermission(TenantPermissionNames.Delete).RequireRateLimiting(TenantWritePolicy);
        return app;
    }

    /// <summary>
    /// B9 (UX-048): stamps shop slug / owner / plan onto one page of the
    /// platform tenant list so an admin can tell businesses apart
    /// without opening each one. Page-bounded composition over module
    /// contracts (the TenantNameEnricher precedent): slug and owner id
    /// resolve per tenant on the page, owner contacts batch in one
    /// read, and the plan leg goes through the subscription service's
    /// own platform guard — a caller without subscriptions.manage
    /// simply gets no plan name, never a refusal of the whole list.
    /// Every leg is fail-soft: a missing store/owner/plan leaves the
    /// field null and the client shows an honest dash.
    /// </summary>
    private static async Task EnrichTenantListAsync(
        IReadOnlyList<TenantDto> items, IStoreResolver stores,
        ITenantMembershipReader members, IUserContactReader contacts,
        IPlatformSubscriptionService subscriptions, CancellationToken ct)
    {
        if (items.Count == 0) return;
        var ownerByTenant = new Dictionary<Guid, Guid>();
        foreach (var tenant in items)
        {
            var store = await stores.GetStoreByTenantAsync(tenant.Id, ct);
            if (store is not null) tenant.StoreSlug = store.Slug;
            var memberList = await members.ListMembersAsync(tenant.Id, ct);
            var owner = memberList.FirstOrDefault(m => m.IsOwner);
            if (owner.UserId != Guid.Empty) ownerByTenant[tenant.Id] = owner.UserId;
            var episodes = await subscriptions.ListSubscriptionsAsync(tenant.Id, null, 1, 1, ct);
            tenant.PlanName = episodes.Items.FirstOrDefault()?.PlanName;
        }
        if (ownerByTenant.Count == 0) return;
        var ownerContacts = await contacts.GetContactsAsync(ownerByTenant.Values.Distinct().ToList(), ct);
        foreach (var tenant in items)
        {
            if (ownerByTenant.TryGetValue(tenant.Id, out var ownerId)
                && ownerContacts.TryGetValue(ownerId, out var contact))
            {
                tenant.OwnerDisplayName = contact.DisplayName;
                tenant.OwnerEmail = contact.Email;
            }
        }
    }

    public static IServiceCollection AddTenantRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        // Production ceiling: 20 tenant writes/minute per actor. The value
        // is configuration-overridable (RateLimiting:TenantWritePermitLimit)
        // for the same reason Identity's auth limit is: the WebHttp test
        // harness raises it so the shared-fixture tenant's legitimate
        // cross-class write volume cannot 429 whichever class runs late in
        // the window (CI #521/#527 webhttp red). Unset or non-positive
        // keeps the production default — never unlimited, never zero.
        var permitLimit = int.TryParse(
            configuration["RateLimiting:TenantWritePermitLimit"], out var configuredLimit)
            && configuredLimit > 0
                ? configuredLimit
                : 20;
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            limiter.AddPolicy(TenantWritePolicy, httpContext =>
            {
                // Partition by authenticated user id (or IP when anonymous) rather than untrusted
                // route parameters, preventing attackers from bypassing limits or exhausting limiter
                // partitions by sending arbitrary GUIDs in the URL.
                var userId = httpContext.User?.FindFirst("sub")?.Value
                    ?? httpContext.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
                var partitionKey = !string.IsNullOrEmpty(userId) && Guid.TryParse(userId, out _)
                    ? $"tenant-write:user:{userId}"
                    : $"tenant-write:ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey,
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    });
            });
        });

        return services;
    }

    private static void MapTenantRoutes(RouteGroupBuilder tenants, string basePath)
    {
        // The tenant of the current request. Any signed-in member may read it.
        tenants.MapGet("/current", async (ITenantService s, CancellationToken ct) =>
                (await s.GetCurrentAsync(ct)).ToHttpResult())
            .RequireAuthorization()
            .ScopeToClaimTenant()
            .RequireTenant();

        // The signed-in user's own tenants, and which one is their default.
        tenants.MapGet("/me", async (ITenantActor actor, ITenantMembershipService s, CancellationToken ct) =>
        {
            var result = actor.UserId is { } userId
                ? await s.ListForUserAsync(userId, ct)
                : TenantResult.Failure<IReadOnlyList<TenantMembershipDto>>(TenantErrors.NotAuthenticated);

            return result.ToHttpResult();
        }).RequireAuthorization();

        tenants.MapPut("/me/default/{tenantId:guid}", async (
                Guid tenantId, ITenantActor actor, ITenantMembershipService s, CancellationToken ct) =>
        {
            var result = actor.UserId is { } userId
                ? await s.SetDefaultTenantAsync(userId, tenantId, ct)
                : TenantResult.Failure(TenantErrors.NotAuthenticated);

            return result.ToHttpResult();
        }).RequireAuthorization()
          .RequireRateLimiting(TenantWritePolicy);

        tenants.MapGet("/{id:guid}", async (Guid id, ITenantService s, CancellationToken ct) =>
                (await s.GetAsync(id, ct)).ToHttpResult())
            .ScopeToRouteTenant("id")
            .RequireAccessPermission(TenantPermissionNames.Read);

        tenants.MapPut("/{id:guid}", async (Guid id, UpdateTenantRequest r, ITenantService s, CancellationToken ct) =>
                (await s.UpdateAsync(id, r, ct)).ToHttpResult())
            .ScopeToRouteTenant("id")
            .RequireAccessPermission(TenantPermissionNames.Update)
            .RequireRateLimiting(TenantWritePolicy);

    }

    private static void MapSettingRoutes(RouteGroupBuilder settings)
    {
        settings.MapGet("/", async (Guid tenantId, ITenantSettingsService s, CancellationToken ct) =>
                (await s.ListAsync(tenantId, ct)).ToHttpResult())
            .RequireAccessPermission(TenantPermissionNames.SettingsRead);

        settings.MapGet("/{key}", async (Guid tenantId, string key, ITenantSettingsService s, CancellationToken ct) =>
                (await s.GetAsync(tenantId, key, ct)).ToHttpResult())
            .RequireAccessPermission(TenantPermissionNames.SettingsRead);

        settings.MapPut("/{key}", async (
                Guid tenantId, string key, SetTenantSettingRequest r, ITenantSettingsService s, CancellationToken ct) =>
            (await s.SetAsync(tenantId, key, r, ct)).ToHttpResult())
            .RequireAccessPermission(TenantPermissionNames.SettingsUpdate)
            .RequireRateLimiting(TenantWritePolicy);

        settings.MapPut("/", async (
                Guid tenantId, SetTenantSettingsRequest r, ITenantSettingsService s, CancellationToken ct) =>
            (await s.SetManyAsync(tenantId, r, ct)).ToHttpResult())
            .RequireAccessPermission(TenantPermissionNames.SettingsUpdate)
            .RequireRateLimiting(TenantWritePolicy);

        settings.MapDelete("/{key}", async (Guid tenantId, string key, ITenantSettingsService s, CancellationToken ct) =>
                (await s.RemoveAsync(tenantId, key, ct)).ToHttpResult())
            .RequireAccessPermission(TenantPermissionNames.SettingsUpdate)
            .RequireRateLimiting(TenantWritePolicy);
    }

    private static void MapMemberRoutes(RouteGroupBuilder members)
    {
        // D-146A: member DTOs carry display name/email/mobile, enriched here
        // at the composition layer through Identity's contact contract —
        // Tenant itself never reads Identity's tables (module boundary).
        // Before this the team page could only label people "Person {id}".
        members.MapGet("/", async (
                Guid tenantId, ITenantMembershipService s, IUserContactReader contacts,
                IBranchAccessGuard guard, CancellationToken ct) =>
            {
                // FA-BE-01: the whole-tenant member list carries every
                // member's email/mobile, so it is tenant-scope only. The
                // route filter's branch fallback (tenants.members.read is
                // branch-allowable for the branch staff list) must not
                // unlock it: re-check the TENANT grant explicitly before
                // listing or enriching contacts. Branch managers keep the
                // contact-free branch staff / assignable-members surfaces.
                if (!await guard.HasTenantPermissionAsync(
                        TenantPermissionNames.MembersRead, fresh: false, ct))
                    return CanonicalProblem.Create("access", "access.denied",
                        "You do not have permission to do this.",
                        StatusCodes.Status403Forbidden);
                var result = await s.ListMembersAsync(tenantId, ct);
                if (result.IsSuccess)
                    await EnrichMembersAsync(result.Value, contacts, ct);
                return result.ToHttpResult();
            })
            .RequireAccessPermission(TenantPermissionNames.MembersRead);

        // D-153 employee lookup onboarding: exact email/mobile, gated by
        // fresh tenants.members.manage + rate limit (no enumeration surface
        // for anyone else); returns the minimum to confirm identity.
        members.MapPost("/lookup", async (
                Guid tenantId, LookupMemberRequest r, IBranchAccessGuard guard,
                IUserLookupReader lookup, ITenantMembershipReader memberships,
                CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(r?.Identifier))
                    return CanonicalProblem.Create("tenant", "tenant.validation",
                        "An email or mobile number is required.", StatusCodes.Status400BadRequest);
                if (!await guard.HasTenantPermissionAsync(
                        TenantPermissionNames.MembersManage, fresh: true, ct))
                    return CanonicalProblem.Create("access", "access.denied",
                        "You do not have permission to do this.", StatusCodes.Status403Forbidden);
                var found = await lookup.FindByIdentifierAsync(r.Identifier, ct);
                if (found is null)
                    return Results.Ok(new
                    {
                        found = false, userId = (Guid?)null, displayName = (string?)null,
                        emailConfirmed = false, isAlreadyMember = false
                    });
                var isMember = await memberships.FindFreshAsync(tenantId, found.UserId, ct) is not null;
                return Results.Ok(new
                {
                    found = true, userId = (Guid?)found.UserId, displayName = found.DisplayName,
                    emailConfirmed = found.EmailConfirmed, isAlreadyMember = isMember
                });
            })
            .RequireAccessPermission(TenantPermissionNames.MembersManage)
            .RequireRateLimiting(TenantWritePolicy);

        members.MapPost("/", async (
                Guid tenantId, AddTenantMemberRequest r, ITenantMembershipService s,
                IUserContactReader contacts, CancellationToken ct) =>
            {
                var result = await s.AddMemberAsync(tenantId, r, ct);
                if (result.IsSuccess)
                    await EnrichMembersAsync(new[] { result.Value }, contacts, ct);
                return result.ToHttpResult();
            })
            // OB-05: inviting/adding a member requires a verified email.
            .RequireVerifiedEmail()
            .RequireAccessPermission(TenantPermissionNames.MembersManage)
            .RequireRateLimiting(TenantWritePolicy);

        members.MapDelete("/{userId:guid}", async (
                Guid tenantId, Guid userId, ITenantMembershipService s,
                IAccessCurrentUser actor, IAccessService access,
                IBranchAccessGuard guard,
                ITenantMembershipReader memberships, CancellationToken ct) =>
            {
                // Audit F-01 residual: removal is tenant level — the
                // same fresh tenants.members.manage (route permission)
                // AND access.assignments.manage pair the employee
                // remove endpoint requires. Without this leg a custom
                // role holding only members.manage could bypass the
                // employee lifecycle pair rule through this endpoint.
                if (!await guard.HasTenantPermissionAsync(
                        "access.assignments.manage", fresh: true, ct))
                    return CanonicalProblem.Create("access", "access.denied",
                        "You do not have permission to do this.",
                        StatusCodes.Status403Forbidden);
                // Review M3: members.manage (Business Manager) must
                // not remove a peer Business Manager or the owner
                // through this pre-existing endpoint either — same
                // guard as the employee remove endpoint. Owner
                // removal is also guarded inside the Tenant service;
                // peer is judged by permission content.
                if (actor.UserId is { } actorId && actorId != userId
                    && (await memberships.FindFreshAsync(tenantId, actorId, ct))
                        ?.IsOwner != true)
                {
                    var target = (await memberships.ListEmployeeMembersAsync(tenantId, ct))
                        .FirstOrDefault(m => m.UserId == userId);
                    if (target is { IsOwner: true })
                        return CanonicalProblem.Create("access", "access.denied",
                            "You do not have permission to do this.",
                            StatusCodes.Status403Forbidden);
                    var heldIds = (await access.ListScopeAssignmentsAsync(
                            AccessScope.ForTenant(tenantId), ct))
                        .Where(r => r.UserId == userId)
                        .Select(r => r.RoleId).ToHashSet();
                    if (heldIds.Count > 0)
                    {
                        var permissions = (await access.ListRolesAsync(
                                AccessScope.ForTenant(tenantId), ct))
                            .Where(r => heldIds.Contains(r.Id))
                            .SelectMany(r => r.Permissions)
                            .ToHashSet(StringComparer.Ordinal);
                        if (permissions.Contains(TenantPermissionNames.MembersManage)
                            && permissions.Contains("access.assignments.manage"))
                            return CanonicalProblem.Create("access", "access.denied",
                                "You do not have permission to do this.",
                                StatusCodes.Status403Forbidden);
                    }
                }
                return (await s.RemoveMemberAsync(tenantId, userId, ct)).ToHttpResult();
            })
            .RequireAccessPermission(TenantPermissionNames.MembersManage)
            .RequireRateLimiting(TenantWritePolicy);

        members.MapPut("/{userId:guid}/owner", async (
                Guid tenantId, Guid userId, SetTenantOwnerRequest r, ITenantMembershipService s,
                IUserContactReader contacts, CancellationToken ct) =>
            {
                var result = await s.SetOwnerAsync(tenantId, userId, r, ct);
                if (result.IsSuccess)
                    await EnrichMembersAsync(new[] { result.Value }, contacts, ct);
                return result.ToHttpResult();
            })
            .RequireAccessPermission(TenantPermissionNames.MembersManage)
            .RequireRateLimiting(TenantWritePolicy);
    }

    /// <summary>Stamps display name/email/mobile onto member DTOs (D-146A)
    /// with one batch contact lookup. A member whose user row is gone keeps
    /// nulls — the client falls back to its person label.</summary>
    private static async Task EnrichMembersAsync(
        IReadOnlyList<TenantMemberDto> members, IUserContactReader contacts, CancellationToken ct)
    {
        if (members.Count == 0)
            return;
        var byUserId = await contacts.GetContactsAsync(members.Select(m => m.UserId).ToArray(), ct);
        foreach (var member in members)
        {
            if (byUserId.TryGetValue(member.UserId, out var contact))
            {
                member.DisplayName = contact.DisplayName;
                member.Email = contact.Email;
                member.Mobile = contact.PhoneNumber;
            }
        }
    }
}
