using Dastarkhwan.Integration.Authorization;
using CoreKit.Payments.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>D-149 COD surface. Reads: orders.view. Ensure/collect/fail:
/// payments.confirm (fresh re-check in the service) — ensure WRITES
/// (materialises/heals the COD row), so a read-only viewer must not
/// trigger it (01 §4.5). No online payment route exists anywhere.</summary>
public static class PaymentsEndpointExtensions
{
    public static IEndpointRouteBuilder MapPayments(this IEndpointRouteBuilder app, string prefix = "/payments")
    {
        var group = app.MapGroup(prefix).WithTags("Payments");
        group.MapGet("/cod",
                async (Guid? branchId, CodPaymentStatus? status, IPaymentsService service,
                    HttpContext http, CancellationToken ct) =>
                {
                    var result = await service.ListCodPageAsync(branchId, status, ct);
                    if (!result.IsSuccess) return ToHttp(result);
                    // M-2 truncation signal (board D-04 pattern): body stays
                    // the bare array, totals ride headers.
                    http.Response.Headers["X-Cod-List-Total"] =
                        result.Value!.Total.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    http.Response.Headers["X-Cod-List-Truncated"] =
                        result.Value.Truncated ? "true" : "false";
                    return Results.Ok(result.Value.Items);
                })
            .RequireAuthorization().RequireAccessPermission(PaymentsPermissionNames.View);
        group.MapGet("/cod/orders/{orderId:guid}",
                async (Guid orderId, IPaymentsService service, CancellationToken ct) =>
                    ToHttp(await service.GetCodAsync(orderId, ct)))
            .RequireAuthorization().RequireAccessPermission(PaymentsPermissionNames.View);
        group.MapPost("/cod/orders/{orderId:guid}/ensure",
                async (Guid orderId, IPaymentsService service, CancellationToken ct) =>
                    ToHttp(await service.EnsureCodAsync(orderId, ct)))
            .RequireAuthorization().RequireAccessPermission(PaymentsPermissionNames.Collect)
            .RequireRateLimiting("tenant.write");
        group.MapPost("/cod/orders/{orderId:guid}/collect",
                async (Guid orderId, CollectCodRequest request, IPaymentsService service, CancellationToken ct) =>
                    ToHttp(await service.CollectAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission(PaymentsPermissionNames.Collect)
            .RequireRateLimiting("tenant.write");
        group.MapPost("/cod/orders/{orderId:guid}/fail",
                async (Guid orderId, FailCodRequest request, IPaymentsService service, CancellationToken ct) =>
                    ToHttp(await service.FailAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission(PaymentsPermissionNames.Collect)
            .RequireRateLimiting("tenant.write");
        return app;
    }

    private static IResult ToHttp<T>(PaymentsResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : CanonicalProblem.Create(
            "payments", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus);
}
