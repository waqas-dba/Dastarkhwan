using Dastarkhwan.Integration.Authorization;
using CoreKit.Delivery.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>Delivery module surface. Permissions reuse the existing
/// strings for parity: settings read store.manage OR orders.view,
/// settings write store.manage, board/check/detail orders.view,
/// assign/transition orders.update. The service re-checks every
/// permission in-layer (fresh on writes).</summary>
public static class DeliveryEndpointExtensions
{
    public static IEndpointRouteBuilder MapDelivery(this IEndpointRouteBuilder app, string prefix = "/delivery")
    {
        var group = app.MapGroup(prefix).WithTags("Delivery");
        group.MapGet("/branches/{branchId:guid}/settings",
                async (Guid branchId, IDeliveryService service, CancellationToken ct) =>
                    ToHttp(await service.GetSettingsAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny(
                DeliveryPermissionNames.SettingsManage, DeliveryPermissionNames.BoardView);
        group.MapPut("/branches/{branchId:guid}/settings",
                async (Guid branchId, UpdateDeliverySettingsRequest request, IDeliveryService service, CancellationToken ct) =>
                    ToHttp(await service.UpdateSettingsAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission(DeliveryPermissionNames.SettingsManage)
            .RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/check",
                async (Guid branchId, DeliveryCheckRequest request, IDeliveryService service, CancellationToken ct) =>
                    ToHttp(await service.CheckAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission(DeliveryPermissionNames.BoardView);
        group.MapGet("/board",
                async (Guid? branchId, DeliveryStatus? status, HttpContext http, IDeliveryService service, CancellationToken ct) =>
                {
                    var result = await service.GetBoardAsync(branchId, status, ct);
                    if (!result.IsSuccess) return ToHttp(result);
                    // Audit D-04: body stays the bare row array (FE
                    // contract); the cap signal is additive headers.
                    http.Response.Headers["X-Delivery-Board-Total-Active"] =
                        result.Value!.TotalActive.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    http.Response.Headers["X-Delivery-Board-Truncated"] =
                        result.Value.Truncated ? "true" : "false";
                    return Results.Ok(result.Value.Items);
                })
            .RequireAuthorization().RequireAccessPermission(DeliveryPermissionNames.BoardView);
        group.MapGet("/orders/{orderId:guid}",
                async (Guid orderId, IDeliveryService service, CancellationToken ct) =>
                    ToHttp(await service.GetJobAsync(orderId, ct)))
            .RequireAuthorization().RequireAccessPermission(DeliveryPermissionNames.BoardView);
        group.MapPost("/orders/{orderId:guid}/assign",
                async (Guid orderId, AssignDeliveryRiderRequest request, IDeliveryService service, CancellationToken ct) =>
                    ToHttp(await service.AssignRiderAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission(DeliveryPermissionNames.Update)
            .RequireRateLimiting("tenant.write");
        group.MapPost("/orders/{orderId:guid}/transition",
                async (Guid orderId, DeliveryTransitionRequest request, IDeliveryService service, CancellationToken ct) =>
                    ToHttp(await service.TransitionAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission(DeliveryPermissionNames.Update)
            .RequireRateLimiting("tenant.write");
        return app;
    }

    private static IResult ToHttp<T>(DeliveryResult<T> result)
        => result.IsSuccess ? Results.Ok(result.Value) : CanonicalProblem.Create(
            "delivery", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus);
}
