using CoreKit.Access.Endpoints;
using CoreKit.Store.Contracts;
using Dastarkhwan.Integration.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>Composes Store use cases with the host's Access permissions; the module never depends on Access.</summary>
public static class StoreEndpointExtensions
{
    public static IEndpointRouteBuilder MapStore(this IEndpointRouteBuilder app, string prefix = "/store")
    {
        var group = app.MapGroup(prefix).WithTags("Store");
        group.MapPost("/", async (CreateStoreRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.CreateStoreAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetCurrentStoreAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapGet("/{storeId:guid}", async (Guid storeId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetStoreAsync(storeId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPut("/profile", async (UpdateStoreProfileRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateProfileAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branding", async (UpdateStoreBrandingRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBrandingAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/slug", async (ChangeStoreSlugRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ChangeSlugAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/activate", async (ChangeStoreStatusRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ActivateAsync(request ?? new ChangeStoreStatusRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/suspend", async (ChangeStoreStatusRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.SuspendAsync(request ?? new ChangeStoreStatusRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/reactivate", async (ChangeStoreStatusRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ReactivateAsync(request ?? new ChangeStoreStatusRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/close", async (ChangeStoreStatusRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.CloseAsync(request ?? new ChangeStoreStatusRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/audit", async (int? page, int? pageSize, IStoreService service, CancellationToken ct) =>
            Results.Ok(await service.ListAuditAsync(page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        return app;
    }

    private static IResult ToHttp<T>(StoreResult<T> result)
        => result.IsSuccess ? Results.Ok(result.Value) : Results.Problem(
            statusCode: result.Failure!.HttpStatus,
            title: result.Failure.Code,
            detail: result.Failure.Message,
            extensions: new Dictionary<string, object?> { ["code"] = result.Failure.Code });
}
