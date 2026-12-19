using CoreKit.Access.Endpoints;
using CoreKit.Orders.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Endpoints;
using CoreKit.Tenant.Models;
using Dastarkhwan.Integration.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// Platform support reads (D-127, B-17): the read-only cross-tenant surface
/// a support operator needs to answer "what does this tenant's shop look
/// like and what happened to their orders" without tenant membership.
/// Mapped INSIDE the host-restricted PlatformBearer group (see
/// PipelineComposition.MapPlatformRoutes), every route gated on the
/// platform.support.read permission (platform-admin template only), and
/// every request audited by the platform request-audit middleware that
/// wraps all /platform traffic. READ-ONLY BY CONSTRUCTION: only GET routes
/// exist here — no write route, and NO impersonation (a recorded non-goal,
/// D-127): support can SEE a tenant's store and orders, never act as them.
///
/// Composition follows the Subscription platform precedent: each leg is an
/// existing module contract (Tenant's ITenantService, Subscription's
/// platform list, Store's cross-module resolvers, Orders'
/// IPlatformOrderReadService) — this layer composes, it never reaches a
/// module DbContext.
/// </summary>
public static class PlatformSupportEndpointExtensions
{
    public const string SupportReadPermission = "platform.support.read";

    public static IEndpointRouteBuilder MapPlatformSupport(this IEndpointRouteBuilder app)
    {
        // Tenant detail: tenant + most recent subscription episode + store
        // summary (with branches), composed from the module contracts.
        app.MapGet("/tenants/{id:guid}", async (Guid id, ITenantService tenants,
                IPlatformSubscriptionService subscriptions, IStoreResolver stores,
                IBranchResolver branches, CancellationToken ct) =>
            {
                var tenant = await tenants.GetAsync(id, ct);
                if (!tenant.IsSuccess) return tenant.ToHttpResult();
                var episodes = await subscriptions.ListSubscriptionsAsync(id, null, 1, 50, ct);
                var store = await ComposeStoreAsync(id, stores, branches, ct);
                // D-146C: the subscription leg carries the tenant's name,
                // composed here where the tenant row is already loaded.
                var episode = episodes.Items.FirstOrDefault();
                return Results.Ok(new PlatformTenantDetailDto(
                    tenant.Value!,
                    episode is null ? null : episode with { TenantName = tenant.Value!.Name },
                    store));
            })
            .WithTags("Platform.Support")
            .RequirePlatformScopePermission(SupportReadPermission);

        // The tenant's store on its own route (same composed shape as the
        // detail leg): a tenant with no store answers store.not_found.
        app.MapGet("/tenants/{id:guid}/store", async (Guid id, IStoreResolver stores,
                IBranchResolver branches, CancellationToken ct) =>
            {
                var store = await ComposeStoreAsync(id, stores, branches, ct);
                return store is null
                    ? CanonicalProblem.Create("store", "store.not_found", "The store was not found.", StatusCodes.Status404NotFound)
                    : Results.Ok(store);
            })
            .WithTags("Platform.Support")
            .RequirePlatformScopePermission(SupportReadPermission);

        // The tenant's orders: the tenant plane's own list filters, read
        // through Orders' platform contract (which re-checks
        // platform.support.read in-layer).
        app.MapGet("/tenants/{id:guid}/orders", async (Guid id, int? page, int? pageSize,
                OrderStatus? status, OrderChannel? channel, OrderType? orderType, Guid? branchId,
                DateTime? fromUtc, DateTime? toUtc, string? search,
                IPlatformOrderReadService orders, CancellationToken ct) =>
            Results.Ok(await orders.ListOrdersForTenantAsync(id,
                new OrderListQuery(Status: status, Channel: channel, OrderType: orderType, BranchId: branchId,
                    FromUtc: fromUtc, ToUtc: toUtc, Search: search, Page: page ?? 1, PageSize: pageSize ?? 20), ct)))
            .WithTags("Platform.Support")
            .RequirePlatformScopePermission(SupportReadPermission);

        app.MapGet("/tenants/{id:guid}/orders/{orderId:guid}", async (Guid id, Guid orderId,
                IPlatformOrderReadService orders, CancellationToken ct) =>
            ToOrdersHttp(await orders.GetOrderForTenantAsync(id, orderId, ct)))
            .WithTags("Platform.Support")
            .RequirePlatformScopePermission(SupportReadPermission);

        return app;
    }

    /// <summary>
    /// Platform oversight for custom domains (completion program, A5b):
    /// GET /platform/domains — every registered domain across tenants
    /// with its store/tenant/status, read through Store's platform
    /// contract (IPlatformStoreDomainReader) under the same
    /// platform.support.read gate as the rest of this surface.
    /// READ-ONLY, like the whole file: no verify/promote/delete route
    /// exists on the platform plane — domain lifecycle stays the
    /// tenant's own act.
    /// </summary>
    public static IEndpointRouteBuilder MapPlatformStoreDomains(this IEndpointRouteBuilder app)
    {
        app.MapGet("/domains", async (Guid? tenantId, int? page, int? pageSize,
                IPlatformStoreDomainReader domains, ITenantService tenants, CancellationToken ct) =>
            Results.Ok(await TenantNameEnricher.EnrichAsync(
                await domains.ListAllDomainsAsync(tenantId, page ?? 1, pageSize ?? 50, ct), tenants, ct)))
            .WithTags("Platform.Support")
            .RequirePlatformScopePermission(SupportReadPermission);
        return app;
    }

    private static async Task<PlatformTenantStoreDto?> ComposeStoreAsync(
        Guid tenantId, IStoreResolver stores, IBranchResolver branches, CancellationToken ct)
    {
        var store = await stores.GetStoreByTenantAsync(tenantId, ct);
        if (store is null) return null;
        var branchList = await branches.ListBranchesAsync(tenantId, ct);
        return new PlatformTenantStoreDto(store.StoreId, store.Slug, store.Status.ToString(), store.IsPublic,
            branchList.Select(b => new PlatformTenantBranchDto(
                b.BranchId, b.Code, b.Name, b.Status.ToString(), b.IsMain)).ToArray());
    }

    private static IResult ToOrdersHttp<T>(OrdersResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : CanonicalProblem.Create(
            "orders", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus);
}

/// <summary>The composed platform tenant detail (D-127, B-17): the tenant
/// record itself, its most recent subscription episode (the current one
/// whenever one is current — Subscription's list is newest-first), and the
/// store summary; either composed leg is null when the tenant has none.</summary>
public sealed record PlatformTenantDetailDto(TenantDto Tenant, SubscriptionSummaryDto? Subscription,
    PlatformTenantStoreDto? Store);

/// <summary>The support view of a tenant's store: identity, lifecycle and
/// branches only — the cross-module resolver projections (no contact or
/// configuration data crosses to the platform surface).</summary>
public sealed record PlatformTenantStoreDto(Guid StoreId, string Slug, string Status, bool IsPublic,
    IReadOnlyList<PlatformTenantBranchDto> Branches);

public sealed record PlatformTenantBranchDto(Guid BranchId, string Code, string Name, string Status, bool IsMain);
