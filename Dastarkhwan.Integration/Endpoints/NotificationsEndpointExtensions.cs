using CoreKit.Notifications.Contracts;
using CoreKit.Tenant.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// Notifications surface (frozen contract). Tenant plane:
/// POST /notifications/devices, /devices/deregister,
/// /push/status, PUT /preferences, POST /devices/test.
/// Platform plane mirrors under /platform/notifications/… inside
/// the host-restricted PlatformBearer group (mapped from
/// PipelineComposition.MapPlatformRoutes).
///
/// No permission leg at the endpoint beyond authentication +
/// resolved tenant / platform membership: registration is allowed
/// for any member (recipient filtering is at dispatch), and the
/// service re-checks membership in-layer. The identifier only ever
/// travels in a POST body, never in a URL. Writes are rate-limited
/// by the existing tenant.write / platform.write policies; the
/// test alert has an additional per-user service limit.
/// </summary>
public static class NotificationsEndpointExtensions
{
    public static IEndpointRouteBuilder MapNotifications(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/notifications").WithTags("Notifications");
        group.MapPost("/devices",
                async (RegisterDeviceRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.RegisterDeviceAsync(request, ct)))
            .RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write");
        group.MapPost("/devices/deregister",
                async (DeregisterDeviceRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.DeregisterDeviceAsync(request, ct)))
            .RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write");
        group.MapPost("/push/status",
                async (PushStatusRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.GetPushStatusAsync(request, ct)))
            .RequireAuthorization().RequireTenant();
        group.MapPut("/preferences",
                async (UpdatePreferenceRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.UpdatePreferenceAsync(request, ct)))
            .RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write");
        group.MapPost("/devices/test",
                async (TestDeviceRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.SendTestAsync(request, ct)))
            .RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write");
        return app;
    }

    /// <summary>Platform plane, mapped inside the /platform group
    /// (host-restricted, PlatformBearer, platform.write rate limit
    /// already applied by the group). Membership is re-checked
    /// in-layer; entitled=true semantics (no plan) are documented
    /// on PushStatusResponse.</summary>
    public static IEndpointRouteBuilder MapPlatformNotifications(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/notifications").WithTags("Platform.Notifications");
        group.MapPost("/devices",
                async (RegisterDeviceRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.RegisterPlatformDeviceAsync(request, ct)));
        group.MapPost("/devices/deregister",
                async (DeregisterDeviceRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.DeregisterPlatformDeviceAsync(request, ct)));
        group.MapPost("/push/status",
                async (PushStatusRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.GetPlatformPushStatusAsync(request, ct)));
        group.MapPut("/preferences",
                async (UpdatePreferenceRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.UpdatePlatformPreferenceAsync(request, ct)));
        group.MapPost("/devices/test",
                async (TestDeviceRequest request, INotificationsService service, CancellationToken ct) =>
                    ToHttp(await service.SendPlatformTestAsync(request, ct)));
        return app;
    }

    private static IResult ToHttp<T>(NotificationResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : CanonicalProblem.Create(
            "notifications", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus,
            CanonicalProblem.ErrorsExtension(
                result.Failure.FieldErrors?.Select(e => (e.Field, e.Message))));
}
