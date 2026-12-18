using CoreKit.Access.Abstractions;
using CoreKit.Access.Constants;
using CoreKit.Access.Models;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using System.Threading.RateLimiting;

namespace CoreKit.Access.Endpoints;

public static class AccessEndpointExtensions
{
    public const string AccessWritePolicy = "access.write";

    /// <summary>
    /// Maps the Access HTTP API under a prefix (default "/access"). Every route needs a signed-in user,
    /// and the services check the permission, so the same rules apply when you call them from code.
    /// </summary>
    public static IEndpointRouteBuilder MapAccess(this IEndpointRouteBuilder app, string prefix = "/access")
    {
        var basePath = EndpointRoutes.NormalizePrefix(prefix);
        var access = app.MapGroup(basePath).WithTags("Access").RequireAuthorization();
        access.AddEndpointFilter(async (context, next) =>
        {
            var scope = context.HttpContext.RequestServices.GetRequiredService<IAccessScopeContext>().Current;
            if (scope is not { Type: AccessScope.TenantType })
                return AccessErrors.ScopeRequired.ToHttpResult();
            return await next(context);
        });

        // What the signed-in user may do right now in this scope.
        access.MapGet("/me", async (IAccessService s, CancellationToken ct) =>
            (await s.GetMyAccessAsync(ct)).ToHttpResult());

        // The permissions the application declared, to build a role from.
        // E-08: endpoint filters mirror the service checks (the platform
        // surface already had them; the tenant surface relied on the
        // service alone).
        access.MapGet("/permissions", async (IAccessRoleService s, CancellationToken ct) =>
            (await s.ListPermissionsAsync(ct)).ToHttpResult())
            .RequireAccess(AccessPermissionNames.RolesRead);

        access.MapGet("/roles", async (IAccessRoleService s, CancellationToken ct) =>
            (await s.ListAsync(ct)).ToHttpResult())
            .RequireAccess(AccessPermissionNames.RolesRead);

        access.MapGet("/roles/{id:guid}", async (Guid id, IAccessRoleService s, CancellationToken ct) =>
            (await s.GetAsync(id, ct)).ToHttpResult())
            .RequireAccess(AccessPermissionNames.RolesRead);

        access.MapPost("/roles", async (CreateAccessRoleRequest r, IAccessRoleService s, CancellationToken ct) =>
        {
            var result = await s.CreateAsync(r, ct);

            return result.IsSuccess
                ? Results.Created($"{basePath}/roles/{result.Value.Id}", result.Value)
                : result.ToHttpResult();
        }).RequireAccess(AccessPermissionNames.RolesManage).RequireRateLimiting(AccessWritePolicy);

        access.MapPut("/roles/{id:guid}", async (Guid id, UpdateAccessRoleRequest r, IAccessRoleService s, CancellationToken ct) =>
            (await s.UpdateAsync(id, r, ct)).ToHttpResult())
            .RequireAccess(AccessPermissionNames.RolesManage).RequireRateLimiting(AccessWritePolicy);

        access.MapPut("/roles/{id:guid}/permissions", async (
                Guid id, SetAccessRolePermissionsRequest r, IAccessRoleService s, CancellationToken ct) =>
            (await s.SetPermissionsAsync(id, r, ct)).ToHttpResult())
            .RequireAccess(AccessPermissionNames.RolesManage).RequireRateLimiting(AccessWritePolicy);

        access.MapDelete("/roles/{id:guid}", async (Guid id, IAccessRoleService s, CancellationToken ct) =>
            (await s.DeleteAsync(id, ct)).ToHttpResult())
            .RequireAccess(AccessPermissionNames.RolesManage).RequireRateLimiting(AccessWritePolicy);

        access.MapGet("/users/{userId:guid}/roles", async (Guid userId, IAccessAssignmentService s, CancellationToken ct) =>
            (await s.GetRolesAsync(userId, ct)).ToHttpResult())
            .RequireAccess(AccessPermissionNames.AssignmentsRead);

        access.MapPut("/users/{userId:guid}/roles", async (
                Guid userId, SetAccessUserRolesRequest r, IAccessAssignmentService s, CancellationToken ct) =>
            (await s.SetRolesAsync(userId, r, ct)).ToHttpResult())
            .RequireAccess(AccessPermissionNames.AssignmentsManage).RequireRateLimiting(AccessWritePolicy);

        access.MapGet("/audit", async (int? page, int? pageSize, string? action, IAccessAuditLog s, CancellationToken ct) =>
            (await s.ListAsync(page ?? 1, pageSize ?? 50, action, ct)).ToHttpResult())
            .RequireAccess(AccessPermissionNames.AuditRead);

        return app;
    }

    /// <summary>Maps platform role and membership administration. Call only from the platform host group.</summary>
    public static IEndpointRouteBuilder MapPlatformAccess(this IEndpointRouteBuilder app, string prefix = "/platform/access", string? locationPrefix = null)
    {
        var basePath = EndpointRoutes.NormalizePrefix(prefix);
        var createdPath = EndpointRoutes.NormalizePrefix(locationPrefix ?? prefix);
        var platform = app.MapGroup(basePath).WithTags("Platform.Access");

        // What the signed-in platform member may do right now (platform
        // counterpart of GET /access/me): the portal needs the caller's own
        // effective permissions to show only their scope — a limited role
        // must not see screens it cannot open. No specific permission is
        // required beyond platform sign-in: the answer describes only the
        // caller, and a revoked member simply gets IsMember=false with no
        // permissions (fail-closed). FA-DB-01 check-then-scope: platform
        // scope is established only after the caller's own platform
        // membership is DB-confirmed (RequirePlatformMembership); a
        // revoked/non-member caller gets IsMember=false with no scope.
        platform.MapGet("/me", async (IAccessService s, CancellationToken ct) =>
            (await s.GetMyAccessAsync(ct)).ToHttpResult())
            .RequirePlatformMembership();

        platform.MapGet("/permissions", async (IAccessRoleService s, CancellationToken ct) =>
            (await s.ListPermissionsAsync(ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.RolesRead);
        platform.MapGet("/roles", async (IAccessRoleService s, CancellationToken ct) =>
            (await s.ListAsync(ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.RolesRead);
        platform.MapGet("/roles/{id:guid}", async (Guid id, IAccessRoleService s, CancellationToken ct) =>
            (await s.GetAsync(id, ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.RolesRead);
        platform.MapPost("/roles", async (CreateAccessRoleRequest r, IAccessRoleService s, CancellationToken ct) =>
        {
            var result = await s.CreateAsync(r, ct);
            return result.IsSuccess ? Results.Created($"{createdPath}/roles/{result.Value.Id}", result.Value) : result.ToHttpResult();
        }).RequirePlatformScopePermission(AccessPermissionNames.RolesManage).RequireRateLimiting(AccessWritePolicy);
        platform.MapPut("/roles/{id:guid}", async (Guid id, UpdateAccessRoleRequest r, IAccessRoleService s, CancellationToken ct) =>
            (await s.UpdateAsync(id, r, ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.RolesManage).RequireRateLimiting(AccessWritePolicy);
        platform.MapPut("/roles/{id:guid}/permissions", async (Guid id, SetAccessRolePermissionsRequest r, IAccessRoleService s, CancellationToken ct) =>
            (await s.SetPermissionsAsync(id, r, ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.RolesManage).RequireRateLimiting(AccessWritePolicy);
        platform.MapDelete("/roles/{id:guid}", async (Guid id, IAccessRoleService s, CancellationToken ct) =>
            (await s.DeleteAsync(id, ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.RolesManage).RequireRateLimiting(AccessWritePolicy);
        platform.MapGet("/users/{userId:guid}/roles", async (Guid userId, IAccessAssignmentService s, CancellationToken ct) =>
            (await s.GetRolesAsync(userId, ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.AssignmentsRead);
        platform.MapPut("/users/{userId:guid}/roles", async (Guid userId, SetAccessUserRolesRequest r, IAccessAssignmentService s, CancellationToken ct) =>
            (await s.SetRolesAsync(userId, r, ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.AssignmentsManage).RequireRateLimiting(AccessWritePolicy);
        platform.MapGet("/audit", async (int? page, int? pageSize, string? action, IAccessAuditLog s, CancellationToken ct) =>
            (await s.ListAsync(page ?? 1, pageSize ?? 50, action, ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.AuditRead);
        var members = platform.MapGroup("/members").WithTags("Platform.Access.Members");
        members.MapPost("", async (AddPlatformMemberRequest req, IPlatformMembershipService s, CancellationToken ct) =>
        {
            var result = await s.AddMemberAsync(req.UserId, ct);
            return result.IsSuccess ? Results.Created($"{basePath}/members/{req.UserId}", result) : result.ToHttpResult();
        }).RequirePlatformScopePermission(AccessPermissionNames.PlatformMembersManage).RequireRateLimiting(AccessWritePolicy);
        members.MapGet("/{userId:guid}", async (Guid userId, IPlatformMembershipService s, CancellationToken ct) =>
        {
            var isMember = await s.IsMemberAsync(userId, ct);
            return isMember ? Results.Ok(new { userId, isMember = true }) : Results.NotFound(new { userId, isMember = false });
        }).RequirePlatformScopePermission(AccessPermissionNames.AssignmentsRead);
        members.MapDelete("/{userId:guid}", async (Guid userId, IPlatformMembershipService s, CancellationToken ct) =>
            (await s.RevokeMemberAsync(userId, ct)).ToHttpResult())
            .RequirePlatformScopePermission(AccessPermissionNames.PlatformMembersManage).RequireRateLimiting(AccessWritePolicy);
        return app;
    }

    public static IServiceCollection AddAccessRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(AccessWritePolicy, httpContext =>
            {
                var partitionKey = ResolvePartitionKey(httpContext);
                return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                });
            });
        });
        return services;
    }

    private static string ResolvePartitionKey(HttpContext httpContext)
    {
        var claimType = httpContext.RequestServices
            .GetRequiredService<IOptions<AccessOptions>>().Value.UserIdClaimType;
        var userId = httpContext.User?.FindFirst(claimType)?.Value;
        if (!string.IsNullOrEmpty(userId) && Guid.TryParse(userId, out _))
            return $"user:{userId}";
        var ip = httpContext.Connection.RemoteIpAddress?.ToString();
        return string.IsNullOrEmpty(ip) ? "anonymous" : $"ip:{ip}";
    }
}
