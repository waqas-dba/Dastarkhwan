using CoreKit.Access.Endpoints;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Tenant.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// Feature Flags surface (VER-02/VER-03).
///
/// Management lives INSIDE the host-restricted PlatformBearer group
/// (PipelineComposition.MapPlatformRoutes): GET/POST/PUT
/// /platform/feature-flags, tenant overrides and the audit read, every
/// route gated on platform.feature_flags.manage (PlatformOnly,
/// platform-administrator template) and re-checked in-layer by the
/// service. Tenants have no write path — the only tenant-plane route
/// is GET /feature-flags/evaluated, the caller's own evaluated set
/// (presentation only; gated operations re-evaluate server-side).
///
/// The module inventory (VER-03) is the compile-time registration
/// list made visible: name, schema, DbContext and contracts assembly
/// per module. There is no per-module SemVer — compatibility is
/// "ships in release X" (docs/release/deployment-rollback.md).
/// </summary>
public static class FeatureFlagEndpointExtensions
{
    public static IEndpointRouteBuilder MapPlatformFeatureFlags(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/feature-flags").WithTags("Platform.FeatureFlags");
        // The code registry (registered definitions, configured or
        // not). Literal segment wins over /{key} in routing; mapped
        // first so the intent is obvious.
        group.MapGet("/registry", async (IFeatureFlagService service, CancellationToken ct) =>
                ToHttp(await service.ListRegistryAsync(ct)))
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.Manage);
        group.MapGet("/", async (IFeatureFlagService service, CancellationToken ct) =>
                ToHttp(await service.ListAsync(ct)))
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.Manage);
        group.MapGet("/{key}", async (string key, IFeatureFlagService service, CancellationToken ct) =>
                ToHttp(await service.GetAsync(key, ct)))
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.Manage);
        group.MapPost("/", async (CreateFeatureFlagRequest request,
                IFeatureFlagService service, CancellationToken ct) =>
                ToHttp(await service.CreateAsync(request, ct)))
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.Manage);
        group.MapPut("/{key}", async (string key, UpdateFeatureFlagRequest request,
                IFeatureFlagService service, CancellationToken ct) =>
                ToHttp(await service.UpdateAsync(key, request, ct)))
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.Manage);
        group.MapPut("/{key}/tenants/{tenantId:guid}", async (string key, Guid tenantId,
                SetTenantOverrideRequest request, IFeatureFlagService service, CancellationToken ct) =>
                ToHttp(await service.SetTenantOverrideAsync(key, tenantId, request, ct)))
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.Manage);
        group.MapGet("/{key}/tenants", async (string key, Guid? tenantId, int? page, int? pageSize,
                IFeatureFlagService service, CancellationToken ct) =>
                ToHttp(await service.ListTenantOverridesAsync(key, tenantId, page ?? 1, pageSize ?? 25, ct)))
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.Manage);
        group.MapDelete("/{key}/tenants/{tenantId:guid}", async (string key, Guid tenantId,
                string? reason, IFeatureFlagService service, CancellationToken ct) =>
                ToHttp(await service.RemoveTenantOverrideAsync(key, tenantId, reason, ct)))
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.Manage);
        group.MapGet("/audit", async (string? key, int? page, int? pageSize,
                IFeatureFlagService service, CancellationToken ct) =>
                ToHttp(await service.ListAuditAsync(key, page ?? 1, pageSize ?? 50, ct)))
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.Manage);
        return app;
    }

    /// <summary>Tenant-plane evaluated read. Authenticated + resolved
    /// tenant; no permission leg (own-tenant presentation facts).</summary>
    public static IEndpointRouteBuilder MapFeatureFlags(this IEndpointRouteBuilder app)
    {
        app.MapGet("/feature-flags/evaluated",
                async (IFeatureFlagService service, CancellationToken ct) =>
                    ToHttp(await service.GetEvaluatedForCurrentTenantAsync(ct)))
            .WithTags("FeatureFlags")
            .RequireAuthorization().RequireTenant();
        return app;
    }

    /// <summary>VER-03 module inventory under the existing read-only
    /// platform permission. The list mirrors the Web composition
    /// root's first-class registrations; adding a module updates this
    /// list in the same change (module lifecycle checklist in
    /// docs/release/deployment-rollback.md).</summary>
    public static IEndpointRouteBuilder MapPlatformModules(this IEndpointRouteBuilder app)
    {
        app.MapGet("/modules", () => Results.Ok(ModuleInventory))
            .WithTags("Platform.Modules")
            .RequirePlatformScopePermission(FeatureFlagPermissionNames.SupportRead);
        return app;
    }

    private sealed record ModuleInventoryEntry(
        string Module, string Schema, string DbContext, string Contracts);

    private static readonly ModuleInventoryEntry[] ModuleInventory =
    {
        new("Identity", "identity", "IdentityDbContext", "CoreKit.Identity.Contracts"),
        new("Access", "access", "AccessDbContext", "CoreKit.Access.Contracts"),
        new("Tenant", "tenant", "TenantDbContext", "CoreKit.Tenant.Contracts"),
        new("Subscription", "subscription", "SubscriptionDbContext", "CoreKit.Subscription.Contracts"),
        new("Store", "store", "StoreDbContext", "CoreKit.Store.Contracts"),
        new("Catalog", "catalog", "CatalogDbContext", "CoreKit.Catalog.Contracts"),
        new("Orders", "orders", "OrdersDbContext", "CoreKit.Orders.Contracts"),
        new("Delivery", "delivery", "DeliveryDbContext", "CoreKit.Delivery.Contracts"),
        new("Payments", "payments", "PaymentsDbContext", "CoreKit.Payments.Contracts"),
        new("Printing", "printing", "PrintingDbContext", "CoreKit.Printing.Contracts"),
        new("FeatureFlags", "flags", "FeatureFlagsDbContext", "CoreKit.FeatureFlags.Contracts"),
        new("Notifications", "notifications", "NotificationsDbContext", "CoreKit.Notifications.Contracts"),
    };

    private static IResult ToHttp<T>(FeatureFlagResult<T> result)
        => result.IsSuccess
            ? (result.Value is null
                ? Results.Content("null", "application/json")
                : Results.Ok(result.Value))
            : CanonicalProblem.Create(
                "feature_flags", result.Failure!.Code, result.Failure.Message,
                result.Failure.HttpStatus,
                CanonicalProblem.ErrorsExtension(
                    result.Failure.FieldErrors?.Select(e => (e.Field, e.Message))));
}
