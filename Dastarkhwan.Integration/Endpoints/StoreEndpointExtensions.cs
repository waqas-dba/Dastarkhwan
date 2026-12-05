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

        // Branch surface (ST-03, STR-API-002): same group, same discipline — reads
        // require store.view, writes require store.manage plus the tenant.write
        // rate limit, and the service layer re-checks both (fresh on writes).
        group.MapPost("/branches", async (CreateBranchRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.CreateBranchAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/branches", async (int? page, int? pageSize, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ListBranchesAsync(page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapGet("/branches/{branchId:guid}", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetBranchAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPut("/branches/{branchId:guid}", async (Guid branchId, UpdateBranchRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/address", async (Guid branchId, UpdateBranchAddressRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchAddressAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/location", async (Guid branchId, UpdateBranchLocationRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchLocationAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/set-main", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.SetMainBranchAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/activate", async (Guid branchId, ChangeBranchStatusRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ActivateBranchAsync(branchId, request ?? new ChangeBranchStatusRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/suspend", async (Guid branchId, ChangeBranchStatusRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.SuspendBranchAsync(branchId, request ?? new ChangeBranchStatusRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/reactivate", async (Guid branchId, ChangeBranchStatusRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ReactivateBranchAsync(branchId, request ?? new ChangeBranchStatusRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/close", async (Guid branchId, ChangeBranchStatusRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.CloseBranchAsync(branchId, request ?? new ChangeBranchStatusRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Branch hours (ST-06, STR-API-002): the weekly schedule and the
        // special-date override sets, same write discipline as every branch write.
        group.MapPut("/branches/{branchId:guid}/hours", async (Guid branchId, UpdateBranchHoursRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchHoursAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/special-hours", async (Guid branchId, UpdateBranchSpecialHoursRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchSpecialHoursAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Branch channels (ST-07, STR-API-002): the dedicated capability
        // operation. Enables are entitlement-checked inside the service; the
        // endpoint adds nothing but the write discipline every branch write
        // carries.
        group.MapPut("/branches/{branchId:guid}/channels", async (Guid branchId, UpdateBranchChannelsRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchChannelsAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        return app;
    }

    private static IResult ToHttp<T>(StoreResult<T> result)
        => result.IsSuccess ? Results.Ok(result.Value) : Results.Problem(
            statusCode: result.Failure!.HttpStatus,
            title: result.Failure.Code,
            detail: result.Failure.Message,
            extensions: new Dictionary<string, object?> { ["code"] = result.Failure.Code });
}
