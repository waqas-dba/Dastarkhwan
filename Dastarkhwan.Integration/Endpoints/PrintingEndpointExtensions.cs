using Dastarkhwan.Integration.Authorization;
using CoreKit.Printing.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>Printing module surface (D-173). Permissions reuse the
/// existing strings for parity — no new permission: settings read
/// store.view | orders.view | kitchen.view (cashier/kitchen honour
/// the enabled flags), settings write store.manage | branches.manage
/// own-branch, receipt document orders.view, kitchen document
/// kitchen.view | orders.view (a kitchen-only holder works). The
/// service re-checks every permission in-layer, own-branch included
/// (fresh on the write).</summary>
public static class PrintingEndpointExtensions
{
    public static IEndpointRouteBuilder MapPrinting(this IEndpointRouteBuilder app, string prefix = "/printing")
    {
        var group = app.MapGroup(prefix).WithTags("Printing");
        group.MapGet("/branches/{branchId:guid}/settings",
                async (Guid branchId, IPrintingService service, CancellationToken ct) =>
                    ToHttp(await service.GetSettingsAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny(
                PrintingPermissionNames.StoreView, PrintingPermissionNames.OrdersView,
                PrintingPermissionNames.KitchenView);
        group.MapPut("/branches/{branchId:guid}/settings",
                async (Guid branchId, UpdateBranchPrintSettingsRequest request, IPrintingService service, CancellationToken ct) =>
                    ToHttp(await service.UpdateSettingsAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny(
                PrintingPermissionNames.StoreManage, PrintingPermissionNames.BranchManage)
            .RequireRateLimiting("tenant.write");
        group.MapGet("/orders/{orderId:guid}/receipt-document",
                async (Guid orderId, IPrintingService service, CancellationToken ct) =>
                    ToHttp(await service.GetReceiptDocumentAsync(orderId, ct)))
            .RequireAuthorization().RequireAccessPermission(PrintingPermissionNames.OrdersView);
        group.MapGet("/orders/{orderId:guid}/kitchen-document",
                async (Guid orderId, IPrintingService service, CancellationToken ct) =>
                    ToHttp(await service.GetKitchenDocumentAsync(orderId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny(
                PrintingPermissionNames.KitchenView, PrintingPermissionNames.OrdersView);
        return app;
    }

    private static IResult ToHttp<T>(PrintingResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : CanonicalProblem.Create(
            "printing", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus,
            CanonicalProblem.ErrorsExtension(
                result.Failure.FieldErrors?.Select(e => (e.Field, e.Message))));
}
