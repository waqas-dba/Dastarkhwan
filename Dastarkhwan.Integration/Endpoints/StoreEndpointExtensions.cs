using System.Text.Json;
using System.Threading.RateLimiting;
using CoreKit.Access.Endpoints;
using CoreKit.Store.Contracts;
using Dastarkhwan.Integration.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
        // Branch sections & tables (ST-08, STR-API-003): dumb-label sections and
        // furniture tables under the branch, same discipline as every branch
        // surface — reads store.view, writes store.manage fresh + tenant.write,
        // and the service layer re-checks both.
        group.MapGet("/branches/{branchId:guid}/sections", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ListSectionsAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPost("/branches/{branchId:guid}/sections", async (Guid branchId, CreateBranchSectionRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.CreateSectionAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/sections/{sectionId:guid}", async (Guid branchId, Guid sectionId, UpdateBranchSectionRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateSectionAsync(branchId, sectionId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/sections/{sectionId:guid}/deactivate", async (Guid branchId, Guid sectionId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateSectionAsync(branchId, sectionId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/sections/{sectionId:guid}/activate", async (Guid branchId, Guid sectionId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ActivateSectionAsync(branchId, sectionId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/branches/{branchId:guid}/tables", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ListTablesAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPost("/branches/{branchId:guid}/tables", async (Guid branchId, CreateBranchTableRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.CreateTableAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/tables/{tableId:guid}", async (Guid branchId, Guid tableId, UpdateBranchTableRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateTableAsync(branchId, tableId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/deactivate", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateTableAsync(branchId, tableId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/activate", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ActivateTableAsync(branchId, tableId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Table QR codes (ST-08, STR-API-003): the metadata read exposes no token
        // material; the issue POST is issue-or-rotate as one operation and is the
        // ONLY response that ever carries a raw token; revoke is the kill switch.
        group.MapGet("/branches/{branchId:guid}/tables/{tableId:guid}/qr", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetTableQrAsync(branchId, tableId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/qr", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.IssueTableQrAsync(branchId, tableId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/qr/revoke", async (Guid branchId, Guid tableId, RevokeBranchTableQrRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.RevokeTableQrAsync(branchId, tableId, request ?? new RevokeBranchTableQrRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        return app;
    }

    /// <summary>The rate-limit policy every anonymous Store route carries
    /// (STR-SEC-011): IP-partitioned, with a stricter partition for token
    /// validation. ST-09's storefront routes attach this same policy — the name,
    /// registration and partition scheme are settled here and must not be redone.</summary>
    public const string StorePublicPolicy = "store.public";

    /// <summary>
    /// The public table-QR validation route (ST-08, STR-API-004's POST): a
    /// SEPARATE mapping from both the tenant-plane group above and ST-09's
    /// MapStorefront — the token carries the entire context, so the route has no
    /// slug segment (a slug would falsely imply slug↔token linkage; a token
    /// replayed under another store's slug must fail identically, which the bare
    /// route makes structural). Anonymous is opted into on THIS endpoint only;
    /// the handler is handed only ITableContextResolver — never IStoreService
    /// or the id-based resolvers (STR-SEC-017) — and every failure, whatever its
    /// reason, returns one identical 404 Problem (OD-10 ruling (a): no oracle,
    /// no 410, no reason field). The success body is a minimal projection of
    /// the resolved context: display names and the slug only — no ids, no
    /// status, no entitlement or availability data (§D.10 / STR-SEC-010).
    /// </summary>
    public static IEndpointRouteBuilder MapStoreQrValidation(this IEndpointRouteBuilder app)
    {
        app.MapPost("/qr/table/validate", async (HttpContext http, ITableContextResolver resolver, CancellationToken ct) =>
        {
            // The body is read and parsed BY HAND, defensively (independent
            // review, ST-08 P2-1): framework model binding would answer a
            // malformed or wrong-typed body with its own 400 shape before the
            // handler ever ran, splitting the one identical failure this route
            // exists to guarantee. Here, EVERY failure to produce a token —
            // unreadable body, invalid JSON, wrong shape, wrong type — falls
            // into the same QrInvalid() as an unknown or revoked code. The read
            // is bounded at 4 KB (the legitimate body is ~60 bytes): a declared
            // ContentLength above the cap is refused up front, and the bounded
            // copy enforces the same cap for chunked bodies, so an absurd
            // "token" costs a few KB of memory at most. The resolver's own
            // syntactic gate then rejects anything that is not exactly a token,
            // at zero query cost.
            if (http.Request.ContentLength is > 4096) return QrInvalid();
            string? token = null;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int read;
                while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > 4096) return QrInvalid();
                }
                using var document = JsonDocument.Parse(buffer.ToArray());
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (string.Equals(property.Name, "token", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.String)
                            token = property.Value.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                return QrInvalid();
            }
            var context = await resolver.ResolveTableContextAsync(token, ct);
            return context is null
                ? QrInvalid()
                : Results.Ok(new TableQrValidationResponse(
                    context.StoreName, context.BranchName, context.TableName, context.SectionName, context.StoreSlug));
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        return app;
    }

    /// <summary>The one generic validation failure: identical status, code,
    /// message and body shape for every rejection reason (unknown, revoked,
    /// rotated, inactive, suspended, unentitled — and malformed input).</summary>
    private static IResult QrInvalid() => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "store.qr_invalid",
        detail: "The table QR code is not valid.",
        extensions: new Dictionary<string, object?> { ["code"] = "store.qr_invalid" });

    /// <summary>Registers the "store.public" policy beside the host's other
    /// rate-limit policies (the AddTenantRateLimiting precedent).</summary>
    public static IServiceCollection AddStorePublicRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(StorePublicPolicy, httpContext =>
            {
                // Partition by caller IP only — never by the token or its hash:
                // token-keyed partitions are unbounded and attacker-mintable,
                // and would write token material into limiter state.
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                // Token validation gets the stricter partition (STR-SEC-011): a
                // real diner scans once and retries a handful of times, so
                // 20/min is an order of magnitude above human need while making
                // online guessing of a 256-bit space a non-event. All other
                // anonymous Store routes share the generous partition (a
                // storefront page legitimately fans out).
                return httpContext.Request.Path.StartsWithSegments("/qr")
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        $"store-public:qr:ip:{ip}",
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
                    : RateLimitPartition.GetFixedWindowLimiter(
                        $"store-public:ip:{ip}",
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
        });
        return services;
    }

    private static IResult ToHttp<T>(StoreResult<T> result)
        => result.IsSuccess ? Results.Ok(result.Value) : Results.Problem(
            statusCode: result.Failure!.HttpStatus,
            title: result.Failure.Code,
            detail: result.Failure.Message,
            extensions: new Dictionary<string, object?> { ["code"] = result.Failure.Code });
}

/// <summary>The validate request body SHAPE: the token, and nothing else — the
/// route accepts no slug, branch or table parameter that could be replayed
/// against the resolved chain (ST-08 security ruling). The handler parses this
/// shape manually rather than model-binding it, so a malformed body receives
/// the route's one generic failure instead of a framework 400 (ST-08 P2-1).</summary>
public sealed record ValidateTableQrRequest(string? Token);

/// <summary>The validate success body: only what the customer's phone needs to
/// render the table landing — display names and the store slug. No ids, no
/// status fields, no entitlement or availability data (§D.10 allow-list).</summary>
public sealed record TableQrValidationResponse(string StoreName, string BranchName, string TableName,
    string? SectionName, string StoreSlug);
