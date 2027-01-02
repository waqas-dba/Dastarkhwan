using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using CoreKit.Access.Contracts;
using CoreKit.Access.Endpoints;
using CoreKit.Catalog.Contracts;
using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Store.Contracts;
using Dastarkhwan.Integration.Authorization;
using Dastarkhwan.Integration.Business;
using CoreKit.Access.Abstractions;
using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Onboarding;
using Dastarkhwan.Integration.Validation;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using QRCoder;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>Composes Store use cases with the host's Access permissions; the module never depends on Access.</summary>
public static class StoreEndpointExtensions
{
    public static IEndpointRouteBuilder MapStore(this IEndpointRouteBuilder app, string prefix = "/store")
    {
        var group = app.MapGroup(prefix).WithTags("Store");
        // OB-05: store creation is an onboarding write — verified email
        // required (403 auth.email_not_confirmed), like business creation.
        group.MapPost("/", async (CreateStoreRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.CreateStoreAsync(request, ct)))
            .RequireAuthorization().RequireVerifiedEmail().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // J-02: resumable onboarding — store + main branch exactly once.
        // Same onboarding-write discipline as store creation above.
        group.MapPost("/onboarding/ensure-store-with-main-branch",
            async (EnsureStoreWithMainBranchRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.EnsureStoreWithMainBranchAsync(request, ct)))
            .RequireAuthorization().RequireVerifiedEmail().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetCurrentStoreAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapGet("/{storeId:guid}", async (Guid storeId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetStoreAsync(storeId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPut("/profile", async (UpdateStoreProfileRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateProfileAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Store primary location (map editor): the main store's ONE pin,
        // separate from branch pins and the boundary — same write
        // discipline as the profile (fresh store.manage in the service).
        group.MapPut("/location", async (UpdateStoreLocationRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateStoreLocationAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branding", async (UpdateStoreBrandingRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBrandingAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Store tax (D-118, F1): the dedicated operation for the store-wide
        // tax rate — same write discipline as every store write.
        // Store/building boundary: one per store, separate from delivery zones.
        group.MapGet("/boundary", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetStoreBoundaryAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPut("/boundary", async (SaveStoreBoundaryRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.SaveStoreBoundaryAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/boundary", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.DeleteStoreBoundaryAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/tax", async (UpdateStoreTaxRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateStoreTaxAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Store service charge (D-133, A-05): the dedicated operation for
        // the store-wide service-charge rate — same write discipline as
        // every store write.
        group.MapPut("/service-charge", async (UpdateStoreServiceChargeRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateStoreServiceChargeAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Discount-approval threshold (D-124, B-03): the dedicated
        // operation for the store-wide threshold — alongside the tax
        // operation, same write discipline as every store write.
        group.MapPut("/discount-threshold", async (UpdateStoreDiscountThresholdRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateStoreDiscountThresholdAsync(request, ct)))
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
            ToHttp(await service.ListAuditAsync(page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        // Business tab "Who changed what" (2027-01-02): unified
        // shop+menu activity, owner-only fresh-checked in the
        // composer; default last 1 month, cursor paging.
        group.MapGet("/business/activity", async (
                string? cursor, string? q, string? kind, Guid? branchId,
                string? range, int? pageSize,
                BusinessActivityService service, ICurrentTenant tenant,
                IAccessCurrentUser actor, CancellationToken ct) =>
            {
                if (!tenant.IsResolved || tenant.Id is not { } tenantId
                    || actor.UserId is not { } actorId)
                    return CanonicalProblem.Create("store", "store.forbidden",
                        "Business activity is owner-only. Ask the owner.", 403);
                var result = await service.GetAsync(
                    tenantId, actorId, cursor, q, kind, branchId, range, pageSize, ct);
                return result.IsSuccess
                    ? Results.Ok(result.Page)
                    : CanonicalProblem.Create("store", result.ErrorCode!,
                        result.ErrorMessage!, result.HttpStatus);
            })
            .RequireAuthorization().RequireAccessPermission("store.view");
        // Storefront theme config (completion program, A5a): draft/publish
        // over the store's one config row. The read is store.view; both
        // writes are store.manage + tenant.write, and the service
        // additionally requires the storefront.customization entitlement
        // (fail closed) before it changes anything. Publish takes no
        // body: it promotes the saved draft verbatim.
        group.MapGet("/storefront-config", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetStorefrontConfigAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPut("/storefront-config/draft", async (SaveStorefrontConfigDraftRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.SaveStorefrontConfigDraftAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/storefront-config/publish", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.PublishStorefrontConfigAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/customer-policies", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetCustomerPoliciesAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPut("/customer-policies/{kind}/draft", async (string kind, SaveCustomerPolicyDraftRequest request,
            IStoreService service, CancellationToken ct) =>
            Enum.TryParse<CustomerPolicyKind>(kind, true, out var parsed) && Enum.IsDefined(parsed)
                ? ToHttp(await service.SaveCustomerPolicyDraftAsync(parsed, request, ct))
                : Results.BadRequest(new { code = "store.validation", message = "Choose Privacy Policy or Ordering Terms." }))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/customer-policies/{kind}/publish", async (string kind, PublishCustomerPolicyRequest? request,
            IStoreService service, CancellationToken ct) =>
            Enum.TryParse<CustomerPolicyKind>(kind, true, out var parsed) && Enum.IsDefined(parsed)
                ? ToHttp(await service.PublishCustomerPolicyAsync(parsed, request, ct))
                : Results.BadRequest(new { code = "store.validation", message = "Choose Privacy Policy or Ordering Terms." }))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Unpublish/restore move only the publication pointer (history is
        // retained); the historical-version read is management-only
        // (store.view + tenant-only guard in the service, like the
        // management GET). Writes stay store.manage + tenant.write.
        group.MapPost("/customer-policies/{kind}/unpublish", async (string kind, IStoreService service, CancellationToken ct) =>
            Enum.TryParse<CustomerPolicyKind>(kind, true, out var parsed) && Enum.IsDefined(parsed)
                ? ToHttp(await service.UnpublishCustomerPolicyAsync(parsed, ct))
                : Results.BadRequest(new { code = "store.validation", message = "Choose Privacy Policy or Ordering Terms." }))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/customer-policies/{kind}/restore", async (string kind, RestoreCustomerPolicyRequest request,
            IStoreService service, CancellationToken ct) =>
            Enum.TryParse<CustomerPolicyKind>(kind, true, out var parsed) && Enum.IsDefined(parsed)
                ? ToHttp(await service.RestoreCustomerPolicyAsync(parsed, request, ct))
                : Results.BadRequest(new { code = "store.validation", message = "Choose Privacy Policy or Ordering Terms." }))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/customer-policies/{kind}/versions/{version:int}", async (string kind, int version,
            IStoreService service, CancellationToken ct) =>
            Enum.TryParse<CustomerPolicyKind>(kind, true, out var parsed) && Enum.IsDefined(parsed)
                ? ToHttp(await service.GetCustomerPolicyVersionAsync(parsed, version, ct))
                : Results.BadRequest(new { code = "store.validation", message = "Choose Privacy Policy or Ordering Terms." }))
            .RequireAuthorization().RequireAccessPermission("store.view");
        // Custom domains (completion program, A5b): the store's own
        // public hostnames. Reads store.view; writes store.manage fresh
        // + tenant.write AND owner-only fresh-checked in the service
        // (2027-01-02: one address for the whole business — only the
        // owner changes it); the registration response is the ONLY
        // response that ever carries a verification token.
        group.MapGet("/domains", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ListDomainsAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPost("/domains", async (CreateStoreDomainRequest request, IStoreService service,
            IConfiguration configuration, CancellationToken ct) =>
            // C-A03/D-150: deployment platform hosts (Platform:Hosts/Host)
            // can never be claimed as a tenant custom domain; the service
            // additionally refuses the static platform denylist.
            IsConfiguredPlatformHost(configuration, request?.Host)
                ? CanonicalProblem.Create("store", "store.domain_reserved",
                    "That domain is reserved for the platform.", StatusCodes.Status409Conflict)
                : ToHttp(await service.CreateDomainAsync(request!, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/domains/{domainId:guid}/verify", async (Guid domainId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.VerifyDomainAsync(domainId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/domains/{domainId:guid}/primary", async (Guid domainId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.SetPrimaryDomainAsync(domainId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/domains/{domainId:guid}", async (Guid domainId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.DeleteDomainAsync(domainId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");

        // Branch surface (ST-03, STR-API-002): same group, same discipline — reads
        // require store.view, writes require store.manage plus the tenant.write
        // rate limit, and the service layer re-checks both (fresh on writes).
        group.MapPost("/branches", async (CreateBranchRequest request, IStoreService service,
                IAccessMaintenance maintenance, CancellationToken ct) =>
            {
                var result = await service.CreateBranchAsync(request, ct);
                if (result.IsSuccess)
                {
                    // D-153: provision branch role templates for the new
                    // branch (idempotent; startup reconciliation + lazy
                    // ensure on the branch-access API are the backstops).
                    try { await maintenance.ProvisionScopeAsync(AccessScope.ForBranch(result.Value!.Id), ct); }
                    catch (Exception) when (!ct.IsCancellationRequested) { /* backstops heal */ }
                }
                return ToHttp(result);
            })
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/branches", async (int? page, int? pageSize, string? search, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ListBranchesAsync(page ?? 1, pageSize ?? 20, search, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        // Branch summaries (B6): slim branch identities for pickers/chips —
        // any of store.view / catalog.view, so a catalog-only manager is not
        // branch-blind; contacts/settings stay on the store.view list above.
        group.MapGet("/branches/summary", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ListBranchSummariesAsync(ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.view", "catalog.view");
        group.MapGet("/branches/{branchId:guid}", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetBranchAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPut("/branches/{branchId:guid}", async (Guid branchId, UpdateBranchRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.manage", "branches.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/address", async (Guid branchId, UpdateBranchAddressRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchAddressAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.manage", "branches.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/location", async (Guid branchId, UpdateBranchLocationRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchLocationAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.manage", "branches.manage").RequireRateLimiting("tenant.write");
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
        // Manual branch pause (OB-14): temporary orders lever on an
        // Active branch (auto-resume at pausedUntilUtc, or indefinite
        // when null) — not a lifecycle transition. Same store.manage
        // + tenant.write discipline as suspend.
        group.MapPost("/branches/{branchId:guid}/pause", async (Guid branchId, PauseBranchRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.PauseBranchAsync(branchId, request ?? new PauseBranchRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/resume", async (Guid branchId, ChangeBranchStatusRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ResumeBranchAsync(branchId, request ?? new ChangeBranchStatusRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Delivery-channel pause (2027-01-02): delivery only, one
        // branch. Branch manager (branches.manage, assigned) or
        // tenant store.manage; the service narrows to the exact
        // branch. No body; answers the branch DTO (deliveryPaused).
        group.MapPost("/branches/{branchId:guid}/delivery/pause", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.PauseDeliveryAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.manage", "branches.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/delivery/resume", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ResumeDeliveryAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.manage", "branches.manage").RequireRateLimiting("tenant.write");
        // Branch hours (ST-06, STR-API-002): the weekly schedule and the
        // special-date override sets, same write discipline as every branch write.
        // The management read (overhaul 2026-12-10): GetBranchHoursAsync was
        // service-level only because no UI needed it yet; the branch-hours
        // editor now does — without this GET the editor opened blank and its
        // full-replace save could wipe hours it never showed. Same read
        // discipline as every branch read (store.view, re-checked in the
        // service); the response is the BranchHoursDto both PUTs answer with.
        group.MapGet("/branches/{branchId:guid}/hours", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetBranchHoursAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPut("/branches/{branchId:guid}/hours", async (Guid branchId, UpdateBranchHoursRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchHoursAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.manage", "branches.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/special-hours", async (Guid branchId, UpdateBranchSpecialHoursRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchSpecialHoursAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.manage", "branches.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/special-hours/range", async (Guid branchId, UpdateBranchSpecialHoursRangeRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchSpecialHoursRangeAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.manage", "branches.manage").RequireRateLimiting("tenant.write");
        // Remove one special date (01 §4.7): the DELETE verb for the PUT
        // clear leg — same store.manage + tenant.write discipline, same
        // BranchHoursDto answer, idempotent when the date has no override.
        // The date rides the route (yyyy-MM-dd) so the call needs no body.
        group.MapDelete("/branches/{branchId:guid}/special-hours/{date}", async (Guid branchId, DateOnly date, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.DeleteBranchSpecialHoursAsync(branchId, date, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Branch channels (ST-07, STR-API-002): the dedicated capability
        // operation. Enables are entitlement-checked inside the service; the
        // endpoint adds nothing but the write discipline every branch write
        // carries.
        group.MapPut("/branches/{branchId:guid}/channels", async (Guid branchId, UpdateBranchChannelsRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchChannelsAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("store.manage", "branches.manage").RequireRateLimiting("tenant.write");
        // Branch payment methods (D-125, B-07): the dedicated operation for
        // the branch's accepted payment methods (cash at counter / COD only, D-149), same write discipline as every branch write.
        group.MapPut("/branches/{branchId:guid}/payment-methods", async (Guid branchId, UpdateBranchPaymentMethodsRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchPaymentMethodsAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Branch session settings (D-126, B-14): the dedicated operation for
        // the branch's dine-in table-session lifetime, same write discipline.
        group.MapPut("/branches/{branchId:guid}/session-settings", async (Guid branchId, UpdateBranchSessionSettingsRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateBranchSessionSettingsAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Branch dine-in verification (table ordering, 2026-12-16): the
        // area + policy a QR guest's phone location is checked against.
        // Same any-of discipline as the table surface (tables.view |
        // store.view reads, tables.manage | store.manage writes); the
        // service re-checks branch scope, Closed freeze and the
        // ordering.dine_in entitlement for enabling a check.
        group.MapGet("/branches/{branchId:guid}/dine-in-verification", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetBranchDineInVerificationAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.view", "store.view");
        group.MapPut("/branches/{branchId:guid}/dine-in-verification", async (Guid branchId, SaveBranchDineInVerificationRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.SaveBranchDineInVerificationAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        // Branch sections & tables (ST-08, STR-API-003): dumb-label sections and
        // furniture tables under the branch. D-146A: reads accept tables.view
        // OR store.view, writes tables.manage OR store.manage (fresh +
        // tenant.write) — tables.* were enforced by no endpoint before, so a
        // Manager holding tables.manage could not set up tables at all. The
        // service layer re-checks the same any-of pair.
        group.MapGet("/branches/{branchId:guid}/sections", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ListSectionsAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.view", "store.view");
        group.MapPost("/branches/{branchId:guid}/sections", async (Guid branchId, CreateBranchSectionRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.CreateSectionAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/sections/{sectionId:guid}", async (Guid branchId, Guid sectionId, UpdateBranchSectionRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateSectionAsync(branchId, sectionId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/sections/{sectionId:guid}/deactivate", async (Guid branchId, Guid sectionId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateSectionAsync(branchId, sectionId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/sections/{sectionId:guid}/activate", async (Guid branchId, Guid sectionId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ActivateSectionAsync(branchId, sectionId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/branches/{branchId:guid}/tables", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ListTablesAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.view", "store.view");
        group.MapPost("/branches/{branchId:guid}/tables", async (Guid branchId, CreateBranchTableRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.CreateTableAsync(branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/branches/{branchId:guid}/tables/{tableId:guid}", async (Guid branchId, Guid tableId, UpdateBranchTableRequest request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.UpdateTableAsync(branchId, tableId, request, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/deactivate", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateTableAsync(branchId, tableId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/activate", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ActivateTableAsync(branchId, tableId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        // Table QR codes (ST-08, STR-API-003; stable QR 2027-01-02): the
        // metadata read exposes no token material. The print POST
        // (…/qr) is print-same/issue — tables.manage | store.manage, it
        // NEVER rotates a live card (same token back; legacy card =
        // plain 409). Replace (…/qr/replace, "Change QR") and revoke
        // are OWNER ONLY (store.manage; the service preamble re-checks
        // fresh store.manage only). Pause/resume guest ordering at the
        // table is the staff lever (tables.manage | store.manage).
        group.MapGet("/branches/{branchId:guid}/tables/{tableId:guid}/qr", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetTableQrAsync(branchId, tableId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.view", "store.view");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/qr", async (Guid branchId, Guid tableId, HttpContext http, IStoreService service, CancellationToken ct) =>
        {
            // The one response carrying a raw token: never cached
            // (2026-12-16 hardening; the image endpoints already are).
            NoStore(http);
            return ToHttp(await service.IssueTableQrAsync(branchId, tableId, ct));
        })
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        // MVP-04 (L5-20): clear the failed-QR signal after a staff check.
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/qr/reset-failed-attempts", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.ResetFailedQrAttemptsAsync(branchId, tableId, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/qr/replace", async (Guid branchId, Guid tableId, HttpContext http, IStoreService service, CancellationToken ct) =>
        {
            NoStore(http); // raw token in the body: never cached
            return ToHttp(await service.ReplaceTableQrAsync(branchId, tableId, ct));
        })
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/qr/revoke", async (Guid branchId, Guid tableId, RevokeBranchTableQrRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.RevokeTableQrAsync(branchId, tableId, request ?? new RevokeBranchTableQrRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/pause-ordering", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.SetTableOrderingPausedAsync(branchId, tableId, paused: true, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/resume-ordering", async (Guid branchId, Guid tableId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.SetTableOrderingPausedAsync(branchId, tableId, paused: false, ct)))
            .RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        // Store/branch QR codes (A-02, PRD §2.2, D-134): the store's and each
        // branch's permanent printed identity. Same discipline as table QR —
        // reads store.view, writes store.manage fresh + tenant.write — plus
        // response shaping at THIS layer (composition above the module): the
        // JSON issue endpoints wrap the service result in
        // StoreQrIssueResponse carrying the composed PayloadUrl, and the
        // image endpoints render that same payload to a downloadable PNG.
        // The service result itself is unchanged and Store never renders.
        group.MapGet("/qr", async (IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetStoreQrAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPost("/qr", async (HttpContext http, PublicStorefrontOptions options, IStoreService service, CancellationToken ct) =>
        {
            NoStore(http); // raw token in the body: never cached
            // M4: validate the payload base BEFORE issuing/rotating — a
            // missing production BaseUrl must fail without killing the
            // printed code already in use.
            var qrBaseUrl = ResolveQrBaseUrl(http, options);
            var result = await service.IssueStoreQrAsync(ct);
            return result.IsSuccess
                ? Results.Ok(new StoreQrIssueResponse(result.Value!.Qr, result.Value.RawToken,
                    $"{qrBaseUrl}/qr/{result.Value.RawToken}"))
                : ToHttp(result);
        }).RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/qr/revoke", async (RevokeStoreQrRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.RevokeStoreQrAsync(request ?? new RevokeStoreQrRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/branches/{branchId:guid}/qr", async (Guid branchId, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.GetBranchQrAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("store.view");
        group.MapPost("/branches/{branchId:guid}/qr", async (Guid branchId, HttpContext http, PublicStorefrontOptions options, IStoreService service, CancellationToken ct) =>
        {
            NoStore(http); // raw token in the body: never cached
            var qrBaseUrl = ResolveQrBaseUrl(http, options); // M4: before rotate
            var result = await service.IssueBranchQrAsync(branchId, ct);
            return result.IsSuccess
                ? Results.Ok(new StoreQrIssueResponse(result.Value!.Qr, result.Value.RawToken,
                    $"{qrBaseUrl}/qr/{result.Value.RawToken}"))
                : ToHttp(result);
        }).RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/qr/revoke", async (Guid branchId, RevokeStoreQrRequest? request, IStoreService service, CancellationToken ct) =>
            ToHttp(await service.RevokeBranchQrAsync(branchId, request ?? new RevokeStoreQrRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // QR images (A-02): because storage is hash-only, the raw token
        // exists exactly once — at issue/rotate — so rendering is
        // inseparable from issuance (the ST-08 lost-token doctrine applied
        // to print: a lost PNG is recovered by rotating and reprinting,
        // never by re-reading). These routes therefore perform
        // issue-or-rotate through the same service methods and then render;
        // on service failure they answer the normal Problem via ToHttp —
        // the handler branches on IsSuccess BEFORE rendering, so no
        // half-rendered success exists.
        group.MapPost("/qr/image", async (HttpContext http, PublicStorefrontOptions options, IStoreService service, CancellationToken ct) =>
        {
            var qrBaseUrl = ResolveQrBaseUrl(http, options); // M4: before rotate
            var result = await service.IssueStoreQrAsync(ct);
            if (!result.IsSuccess) return ToHttp(result);
            var store = await service.GetCurrentStoreAsync(ct);
            var slug = store.IsSuccess ? store.Value!.Slug : result.Value!.Qr.StoreId.ToString("N");
            NoStore(http);
            return Results.File(RenderQrPng($"{qrBaseUrl}/qr/{result.Value!.RawToken}"),
                "image/png", $"dastarkhwan-qr-store-{slug}.png");
        }).RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/branches/{branchId:guid}/qr/image", async (Guid branchId, HttpContext http, PublicStorefrontOptions options, IStoreService service, CancellationToken ct) =>
        {
            var qrBaseUrl = ResolveQrBaseUrl(http, options); // M4: before rotate
            var result = await service.IssueBranchQrAsync(branchId, ct);
            if (!result.IsSuccess) return ToHttp(result);
            var store = await service.GetCurrentStoreAsync(ct);
            var slug = store.IsSuccess ? store.Value!.Slug : result.Value!.Qr.StoreId.ToString("N");
            var branch = await service.GetBranchAsync(branchId, ct);
            var code = branch.IsSuccess ? branch.Value!.Code : branchId.ToString("N");
            NoStore(http);
            return Results.File(RenderQrPng($"{qrBaseUrl}/qr/{result.Value!.RawToken}"),
                "image/png", $"dastarkhwan-qr-branch-{slug}-{code}.png");
        }).RequireAuthorization().RequireAccessPermission("store.manage").RequireRateLimiting("tenant.write");
        // Table QR image (01 §4.8; stable QR 2027-01-02): print-same
        // through IssueTableQrAsync, then render — reprinting a tent
        // card returns the SAME token and never kills the cards
        // already on tables (a legacy card answers the plain 409; the
        // owner Changes QR once). Same any-of write gate as table QR
        // print (tables.manage OR store.manage, fresh in the service).
        // The payload is the guest table page {base}/t/{rawToken},
        // composed on the same PublicStorefront base as store/branch
        // payloads — never the request Host outside Development.
        group.MapPost("/branches/{branchId:guid}/tables/{tableId:guid}/qr/image", async (Guid branchId, Guid tableId, HttpContext http, PublicStorefrontOptions options, IStoreService service, CancellationToken ct) =>
        {
            var qrBaseUrl = ResolveQrBaseUrl(http, options); // M4: before print
            var result = await service.IssueTableQrAsync(branchId, tableId, ct);
            if (!result.IsSuccess) return ToHttp(result);
            var store = await service.GetCurrentStoreAsync(ct);
            var slug = store.IsSuccess ? store.Value!.Slug : branchId.ToString("N");
            var branch = await service.GetBranchAsync(branchId, ct);
            var code = branch.IsSuccess ? branch.Value!.Code : branchId.ToString("N");
            var tables = await service.ListTablesAsync(branchId, ct);
            var tableName = tables.IsSuccess
                ? tables.Value!.FirstOrDefault(t => t.Id == tableId)?.Name
                : null;
            NoStore(http);
            return Results.File(RenderQrPng($"{qrBaseUrl}/t/{result.Value!.RawToken}"),
                "image/png", $"dastarkhwan-qr-table-{slug}-{code}-{FileNamePart(tableName, tableId)}.png");
        }).RequireAuthorization().RequireAccessPermissionAny("tables.manage", "store.manage").RequireRateLimiting("tenant.write");
        return app;
    }

    /// <summary>Resolves (and thereby validates) the absolute base URL
    /// minted into print: PublicStorefront:BaseUrl (absolute, no trailing
    /// slash) — NEVER the request Host, so a request arriving via a
    /// merchant custom domain still mints payloads on the
    /// Dastarkhwan-controlled host (§11). Fallback when unset: the request
    /// scheme + host (development only; production without the config
    /// fails loudly). Callers MUST resolve this BEFORE issuing/rotating a
    /// QR code (M4): issue-or-rotate kills the printed code already in
    /// use, so a missing production base must throw before that, not
    /// after. Payloads are {base}/qr/{rawToken} for store/branch and
    /// {base}/t/{rawToken} for table tents.</summary>
    private static string ResolveQrBaseUrl(HttpContext http, PublicStorefrontOptions options)
    {
        // E-04: a printed QR payload must never mint on a spoofed Host.
        // Configured base wins; the request-host fallback is Development
        // only — production without PublicStorefront:BaseUrl fails loudly
        // at issue time instead of printing attacker-host codes.
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            return options.BaseUrl.TrimEnd('/');
        var env = http.RequestServices.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>();
        if (env is not null && !env.IsDevelopment())
            throw new InvalidOperationException(
                "PublicStorefront:BaseUrl must be configured in production before issuing QR codes.");
        return $"{http.Request.Scheme}://{http.Request.Host.Value}";
    }

    /// <summary>A download-filename-safe table label: letters/digits/-/_ kept,
    /// everything else folded to '-', trimmed; falls back to the table id
    /// when the name carries nothing usable.</summary>
    private static string FileNamePart(string? name, Guid fallbackId)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallbackId.ToString("N");
        var chars = name.Trim().Select(c =>
            char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray();
        var part = new string(chars).Trim('-');
        return part.Length == 0 ? fallbackId.ToString("N") : part;
    }

    /// <summary>Renders a payload to PNG bytes with QRCoder's
    /// PngByteQRCode (pure managed, no System.Drawing dependency — the
    /// decisive property on this Linux-hosted stack), ECC level Q,
    /// 20 px/module. QRCoder is referenced ONLY by Dastarkhwan.Integration
    /// (D-134); CoreKit.Store never renders.</summary>
    private static byte[] RenderQrPng(string payload)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        using var renderer = new PngByteQRCode(data);
        return renderer.GetGraphic(20);
    }

    /// <summary>Registers the PublicStorefront options as a singleton from
    /// Web-composition configuration (section "PublicStorefront", key
    /// "BaseUrl"), consumed by the Integration endpoint layer above. The
    /// production value is launch data; the build ships config + the
    /// development fallback only.</summary>
    public static IServiceCollection AddPublicStorefrontOptions(this IServiceCollection services, IConfiguration configuration)
    {
        var baseUrl = configuration.GetSection("PublicStorefront")["BaseUrl"];
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !string.IsNullOrEmpty(uri.UserInfo)))
            throw new InvalidOperationException(
                "PublicStorefront:BaseUrl must be an absolute http(s) URL without embedded credentials "
                + "(operator PUBLIC_STOREFRONT_BASE_URL), or empty outside production.");
        services.AddSingleton(new PublicStorefrontOptions(
            string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.Trim().TrimEnd('/')));
        return services;
    }

    /// <summary>The rate-limit policy every anonymous Store route carries
    /// (STR-SEC-011): IP-partitioned, with a stricter partition for token
    /// validation. ST-09's storefront routes attach this same policy — the name,
    /// registration and partition scheme are settled here and must not be redone.
    /// It is also the ONE shared public policy for anonymous non-Store routes:
    /// the anonymous subscription catalogue (GET /subscription/plans) attaches
    /// it too (API-1, Deep Independent Review 2026-12-05; D-056) rather than
    /// growing a second, divergent public limiter.</summary>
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
    /// the resolved context: display names, the slug and the (already public)
    /// branch code only — no ids and no entitlement legs (§D.10 /
    /// STR-SEC-010); E-09 adds coarse availability for the resolved
    /// table (open/closed + next opening), which the token holder
    /// experiences either way and placement now names honestly.
    /// </summary>
    public static IEndpointRouteBuilder MapStoreQrValidation(this IEndpointRouteBuilder app)
    {
        app.MapPost("/qr/table/validate", async (HttpContext http, ITableContextResolver resolver,
            IOrderPublicService orders, IBranchOrderingSettingsReader settings,
            IStoreAvailability availability, IStorePublishedOrderingTermsReader policies,
            TimeProvider time, CancellationToken ct) =>
        {
            // SEC-7 (Deep Independent Review 2026-12-05): the same no-store
            // posture the /s routes carry (STR-NFR-004), set FIRST so it
            // rides every return path below — success and the one identical
            // failure alike. The resolver's design is "nothing is cached"; a
            // cached validation answer would keep honouring a rotated or
            // revoked token from an intermediary's cache.
            NoStore(http);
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
            var (tokenParsed, token, freshScan, _) = await ReadTableTokenAsync(http, ct);
            if (!tokenParsed) return QrInvalid();
            // Shape validation (FluentValidation Stage 4):
            // ValidateTableQrRequestValidator is deliberately RULE-FREE
            // (see its doc comment) — this route is oracle-free by design
            // (ST-08), so no FV rule may ever produce a distinguishable
            // failure here. The execution seam exists so that if a rule is
            // ever added, its failure maps to the route's ONE singular
            // result (QrInvalid) exactly like every other rejection above;
            // today the validator passes every token and the resolver's
            // syntactic gate remains the only shape check, as before. The
            // direct-construction fallback mirrors the module services'
            // optional validator injection.
            var qrValidator = http.RequestServices.GetService<IValidator<ValidateTableQrRequest>>()
                ?? new ValidateTableQrRequestValidator();
            if (!(await qrValidator.ValidateAsync(new ValidateTableQrRequest(token), ct)).IsValid)
                return QrInvalid();
            var context = await resolver.ResolveTableContextAsync(token, ct);
            // Honesty fix (2026-12-16): validate enforces the same
            // digital-menu leg placement does — a table whose store
            // lost StoreFeatureKeys.DigitalMenu must not validate into a guest
            // page that can never order. Same identical 404.
            if (context is null || !context.DigitalMenuEnabled) return QrInvalid();
            // B9 + E-01 + S-03: session state (auto-opened by a
            // FRESH scan in scan_and_order mode; freshScan=false is
            // the guest page's join-only poll, which never creates a
            // sitting — staff closing the table is final until a new
            // scan) + rates/fees ride the validate
            // response, so the guest page need not probe the bill for state
            // nor fetch the public profile for rates (which also fails when
            // the store is not public). Ids used here come from the resolved
            // token context, never from request data. Rates are the same
            // ordering-settings values placement snapshots (display only).
            var sessionState = await orders.GetPublicTableSessionStateAsync(token, freshScan, ct);
            // E-09: coarse guest-safe availability for the resolved table
            // only (ids from the token context, never request data):
            // open/closed + next opening in branch time + whether dine-in
            // can take an order now. Entitlement/configuration legs stay
            // collapsed inside DineInAvailable — no plan data travels.
            var dineIn = await availability.GetBranchChannelEligibilityAsync(
                context.TenantId, context.BranchId, BranchChannel.DineIn,
                time.GetUtcNow().UtcDateTime, ct);
            var rates = await settings.GetBranchOrderingSettingsAsync(context.TenantId, context.BranchId, ct);
            var deliverySettings = http.RequestServices.GetService<IDeliveryService>() is { } deliveryService
                ? await deliveryService.GetSettingsForBranchSystemAsync(context.TenantId, context.BranchId, ct)
                : null;
            // Table/QR terms consent: the guest page must know BEFORE
            // placement whether this store has published Ordering Terms
            // (and the exact version + content hash placement will demand
            // acceptance of — orders.terms_changed / acceptance_required)
            // and whether a Privacy Policy is published to link to. Ids
            // come from the token-resolved context only; content itself
            // is fetched from POST /qr/table/policy, never embedded here.
            var orderingTerms = await policies.GetPublishedCustomerPolicyByStoreAsync(
                context.TenantId, context.StoreId, CustomerPolicyKind.OrderingTerms, ct);
            var privacyPolicy = await policies.GetPublishedCustomerPolicyByStoreAsync(
                context.TenantId, context.StoreId, CustomerPolicyKind.PrivacyPolicy, ct);
            return Results.Ok(new TableQrValidationResponse(
                context.StoreName, context.BranchName, context.TableName, context.SectionName, context.StoreSlug,
                context.BranchCode,
                SessionStatus: sessionState?.ToString() ?? "None",
                HasOpenSession: sessionState == TableSessionStatus.Open,
                TaxRatePercent: rates?.TaxRatePercent ?? 0m,
                ServiceChargeRatePercent: rates?.ServiceChargeRatePercent ?? 0m,
                DeliveryFeeAmount: deliverySettings?.DeliveryFeeAmount ?? 0m,
                // Dine-in verification summary (2026-12-16): policy +
                // area mode + accuracy ceiling ONLY — never geometry,
                // so the guest page knows whether to ask for location
                // without learning the area it is judged against.
                Verification: new TableQrVerificationSummary(
                    context.Verification?.Policy ?? DineInVerificationPolicies.QrOnly,
                    context.Verification?.AreaMode ?? DineInVerificationAreaModes.Disabled,
                    context.Verification?.MaxAccuracyMeters ?? 100),
                // E-01: how this branch starts table ordering, so the
                // guest page tells the truth — scan_and_order (default,
                // session auto-opened above) vs waiter_activation
                // (waiting-for-staff state). Not a secret: the token
                // holder experiences the mode either way.
                ActivationMode: context.Verification?.ActivationMode
                    ?? DineInActivationModes.ScanAndOrder,
                // E-09 appended guest-safe availability (see above).
                IsOpen: dineIn?.IsOpen,
                NextOpeningUtc: dineIn?.NextOpeningUtc,
                Timezone: dineIn?.Timezone,
                DineInAvailable: dineIn?.IsEligible,
                // Appended table/QR terms-consent exposure (see above):
                // published-only facts, no ids, no content.
                HasPublishedOrderingTerms: orderingTerms is not null,
                OrderingTermsVersion: orderingTerms?.Version,
                OrderingTermsContentSha256: orderingTerms?.ContentSha256,
                HasPublishedPrivacyPolicy: privacyPolicy is not null,
                // Table ordering pause (2027-01-02): the guest page shows
                // the menu with ordering paused instead of a dead end.
                OrderingPaused: context.OrderingPaused));
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        // The table-token menu (2026-12-16): the same published-menu
        // payload the guest page previously fetched from the public
        // branch menu, addressed by the QR token instead of the slug —
        // so a store that is not publicly listed still serves its
        // seated guests. Token resolution keeps every dine-in leg
        // (QR/branch/table/store active, ordering.dine_in entitled);
        // the digital-menu leg is enforced here and again in Catalog;
        // only public visibility is bypassed. Every failure is the
        // one identical QrInvalid, and the /qr/table path prefix puts
        // it in the same 120/min/IP partition as validate.
        app.MapPost("/qr/table/menu", async (HttpContext http, ITableContextResolver resolver,
            ICatalogPublicMenu menu, CancellationToken ct) =>
        {
            NoStore(http);
            var (tokenParsed, token, _, _) = await ReadTableTokenAsync(http, ct);
            if (!tokenParsed) return QrInvalid();
            var context = await resolver.ResolveTableContextAsync(token, ct);
            if (context is null || !context.DigitalMenuEnabled) return QrInvalid();
            var result = await menu.GetTableTokenMenuAsync(
                context.TenantId, context.StoreId, context.StoreName,
                context.BranchId, context.BranchCode, context.BranchName, ct);
            // FQA-020 payload trim: same null-omitting menu serialization
            // as the two public GET menu routes (PublicMenuJsonOptions).
            // NoStore above and the identical QrInvalid are untouched.
            return result is null
                ? QrInvalid()
                : Results.Content(
                    JsonSerializer.Serialize(result, PublicMenuJsonOptions), "application/json");
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        // The table-token published-policy read (table/QR terms consent):
        // the seated guest reads the store's CURRENT published Ordering
        // Terms / Privacy Policy addressed by the QR token, so a store
        // that is not publicly listed still shows its terms before the
        // guest agrees to them at placement. Oracle-free exactly like
        // validate/menu: malformed/oversized/non-object body, bad token,
        // bad kind, unpublished policy and the digital-menu leg ALL
        // answer the one identical QrInvalid — the response never reveals
        // whether the token, the kind or the publication was the failure.
        // The success projection carries no VersionId or any internal
        // Guid; kind echoes the canonical "terms" | "privacy" word.
        // The /qr/table prefix puts it in the same 120/min/IP partition.
        app.MapPost("/qr/table/policy", async (HttpContext http, ITableContextResolver resolver,
            IStorePublishedOrderingTermsReader policies, CancellationToken ct) =>
        {
            NoStore(http);
            var (tokenParsed, token, _, rawKind) = await ReadTableTokenAsync(http, ct, readKind: true);
            if (!tokenParsed) return QrInvalid();
            var kind = rawKind?.ToLowerInvariant() switch
            {
                "terms" => CustomerPolicyKind.OrderingTerms,
                "privacy" => CustomerPolicyKind.PrivacyPolicy,
                _ => (CustomerPolicyKind?)null,
            };
            if (kind is null) return QrInvalid();
            var context = await resolver.ResolveTableContextAsync(token, ct);
            if (context is null || !context.DigitalMenuEnabled) return QrInvalid();
            var policy = await policies.GetPublishedCustomerPolicyByStoreAsync(
                context.TenantId, context.StoreId, kind.Value, ct);
            if (policy is null) return QrInvalid();
            return Results.Ok(new TableQrPolicyResponse(
                kind.Value == CustomerPolicyKind.OrderingTerms ? "terms" : "privacy",
                policy.Version, policy.Content, policy.ContentSha256, policy.PublishedAtUtc));
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        return app;
    }

    /// <summary>The bounded hand-parse the table-token routes share
    /// (the validate route's original discipline): 4 KB cap, JSON
    /// object, case-insensitive string "token" property, plus the
    /// S-03 optional boolean "freshScan" (validate only: true/absent
    /// = a fresh scan may auto-open, false = join-only poll; absent
    /// defaults true so older guest pages keep scan-and-order) and
    /// the optional string "kind" (read only when the policy route
    /// asks — validate/menu ignore the property entirely, whatever
    /// its type, so their behaviour is byte-identical to before).
    /// Parsed=false for every unreadable/oversized/malformed body — a non-boolean
    /// freshScan or non-string kind included — and the caller answers
    /// its one identical failure; a parsed body without a usable
    /// token yields Token=null and the resolver's syntactic gate
    /// answers the same. A non-object root parses with Token/Kind
    /// null and collapses identically at the caller.</summary>
    private static async Task<(bool Parsed, string? Token, bool FreshScan, string? Kind)> ReadTableTokenAsync(
        HttpContext http, CancellationToken ct, bool readKind = false)
    {
        if (http.Request.ContentLength is > 4096) return (false, null, true, null);
        string? token = null;
        string? kind = null;
        var freshScan = true;
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[1024];
            int read;
            while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > 4096) return (false, null, true, null);
            }
            using var document = JsonDocument.Parse(buffer.ToArray());
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (string.Equals(property.Name, "token", StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.String)
                        token = property.Value.GetString();
                    else if (string.Equals(property.Name, "freshScan", StringComparison.OrdinalIgnoreCase))
                    {
                        if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            return (false, null, true, null);
                        freshScan = property.Value.GetBoolean();
                    }
                    else if (readKind && string.Equals(property.Name, "kind", StringComparison.OrdinalIgnoreCase))
                    {
                        if (property.Value.ValueKind != JsonValueKind.String)
                            return (false, null, true, null);
                        kind = property.Value.GetString();
                    }
                }
            }
        }
        catch (JsonException)
        {
            return (false, null, true, null);
        }
        return (true, token, freshScan, kind);
    }

    /// <summary>
    /// The public storefront surface (ST-09, STR-API-004): a SEPARATE mapping
    /// under <c>/s</c>, API data only — the storefront EXPERIENCE (pages, menu
    /// display, ordering entry) is a future module consuming this surface and
    /// Catalog (owner decision, 2026-12-05); no HTML is served here and the
    /// profile never embeds menu data (STR-FR-025). Anonymous is opted into
    /// PER ENDPOINT; the handlers are handed only IStorePublicProfile — never
    /// IStoreService (its guards need an authenticated tenant context) and
    /// never the id-based trusted resolvers (STR-SEC-017: their inputs must
    /// not be request data, and the slug IS request data). Every route
    /// carries the "store.public" rate-limit policy (STR-SEC-011; the
    /// generous partition is 300/min per store+IP since FQA-018 — the
    /// stricter partitions are the order-credential and /qr/table ones).
    /// No shared/stale caching (STR-NFR-004): a stale open/suspended
    /// answer is a correctness bug, so successes are private + no-cache
    /// with an ETag (Q-15d, L10-04) — the handler and its visibility
    /// check run on EVERY request and only an identical body answers
    /// 304; failures stay no-store. Every non-visible
    /// state — unknown or malformed slug, Draft, Suspended, Closed,
    /// non-public, suspended tenant, unknown or non-Active branch code —
    /// returns ONE identical 404 Problem (STR-FR-027: no existence oracle),
    /// produced by the single StorefrontNotFound() shape below.
    /// </summary>
    public static IEndpointRouteBuilder MapStorefront(this IEndpointRouteBuilder app)
    {
        app.MapGet("/s/{slug}", async (string slug, HttpContext http, IStorePublicProfile profile, TimeProvider time, CancellationToken ct) =>
        {
            NoStore(http);
            var result = await profile.GetPublicProfileAsync(slug, time.GetUtcNow().UtcDateTime, ct);
            return result is null ? StorefrontNotFound() : Revalidatable(http, result);
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        app.MapGet("/s/{slug}/policies/{kind}", async (string slug, string kind, HttpContext http,
            IStorePublicProfile profile, TimeProvider time, CancellationToken ct) =>
        {
            NoStore(http);
            var parsed = kind.ToLowerInvariant() switch
            {
                "privacy" => CustomerPolicyKind.PrivacyPolicy,
                "terms" => CustomerPolicyKind.OrderingTerms,
                _ => (CustomerPolicyKind?)null,
            };
            if (parsed is null) return StorefrontNotFound();
            var result = await profile.GetPublishedCustomerPolicyAsync(slug, parsed.Value, time.GetUtcNow().UtcDateTime, ct);
            return result is null ? StorefrontNotFound() : Revalidatable(http, result);
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        app.MapGet("/s/{slug}/branches", async (string slug, HttpContext http, IStorePublicProfile profile, TimeProvider time, CancellationToken ct) =>
        {
            NoStore(http);
            var result = await profile.GetPublicBranchesAsync(slug, time.GetUtcNow().UtcDateTime, ct);
            return result is null ? StorefrontNotFound() : Revalidatable(http, result);
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        // Q-17 (L12-09): GET /s/{slug}/branches/{code} (single-branch
        // JSON) removed — no FE consumer (the profile embeds branches).
        // Printed branch QRs / shared links to that path still land on
        // the SPA branch route via the share-preview navigation
        // redirect (D-146B); API clients get the plain routing 404,
        // which reveals nothing about the slug. The service method
        // stays for internal composition and its contract tests.
        // The published menu (Catalog CAT-09) rides the same storefront surface
        // and the same discipline: anonymous, store.public rate limit, no-store,
        // and the ONE identical 404 for every non-servable state — hidden store,
        // digital menu not entitled, nothing published, branch not assigned.
        // The handler is handed only ICatalogPublicMenu (Catalog's anonymous
        // surface), never a tenant-plane service.
        // D-125 (B-09): both menu routes accept an optional ?channel= —
        // when supplied, the projection applies the per-channel
        // availability legs, so the customer sees only what that channel
        // can actually order; when absent, the menu is the unchanged
        // channel-agnostic display menu. The value is parsed BY HAND from
        // the query: a present-but-unparseable channel answers the ONE
        // identical 404 like every other non-servable state, never a
        // framework binding 400 with its own shape.
        app.MapGet("/s/{slug}/menu", async (string slug, HttpContext http, ICatalogPublicMenu menu, CancellationToken ct) =>
        {
            NoStore(http);
            if (!TryParseChannel(http, out var channel)) return StorefrontNotFound();
            var result = await menu.GetPublicMenuAsync(slug, channel, ct);
            return result is null ? StorefrontNotFound() : Revalidatable(http, result, PublicMenuJsonOptions);
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        app.MapGet("/s/{slug}/branches/{code}/menu", async (string slug, string code, HttpContext http, ICatalogPublicMenu menu, CancellationToken ct) =>
        {
            NoStore(http);
            if (!TryParseChannel(http, out var channel)) return StorefrontNotFound();
            var result = await menu.GetPublicBranchMenuAsync(slug, code, channel, ct);
            return result is null ? StorefrontNotFound() : Revalidatable(http, result, PublicMenuJsonOptions);
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        return app;
    }

    /// <summary>Parses the optional ?channel= query value (D-125, B-09):
    /// absent (or blank) ⇒ true with a null channel (no filtering); a
    /// defined CatalogChannel name (any case) ⇒ true with that channel;
    /// anything else ⇒ false, and the caller answers the generic 404.</summary>
    private static bool TryParseChannel(HttpContext http, out CatalogChannel? channel)
    {
        channel = null;
        var raw = http.Request.Query["channel"].ToString();
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (Enum.TryParse<CatalogChannel>(raw.Trim(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
        {
            channel = parsed;
            return true;
        }
        return false;
    }

    /// <summary>Pins Cache-Control: no-store on every storefront response,
    /// 200 and 404 alike (STR-NFR-004 made enforceable at the header level,
    /// ST-09 security pass): the platform sets no-store only on auth paths
    /// today, and a browser- or intermediary-cached profile would keep
    /// serving a store after suspension — a stale suspended answer is exactly
    /// the correctness bug the uncached rule exists to prevent.</summary>
    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    private static readonly JsonSerializerOptions PublicJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>FQA-020 scoped payload trim, public MENU responses only
    /// (the two GET menu routes and the table-token menu POST): null
    /// properties are omitted — the FE's PublicMenuItem fields are all
    /// optional-nullable, so absent reads exactly as null, and a large
    /// menu stops shipping a `"field":null,` per unset field per item.
    /// Deliberately NOT applied to profile/branches/policies, where
    /// null-vs-absent carries meaning (e.g. deliveryZones), and NOT
    /// WhenWritingDefault: isAvailable=false and a 0 price are real
    /// values that must ship.</summary>
    private static readonly JsonSerializerOptions PublicMenuJsonOptions =
        new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Q-15d (L10-04): revalidation for public GET successes.
    /// The handler has ALREADY run the visibility/suspension check for
    /// this request; the ETag is a hash of the exact body it produced,
    /// so a suspended store or a changed open verdict can never answer
    /// 304 — only a byte-identical body does. Cache-Control is
    /// private + no-cache: the customer's own browser may store the
    /// body but must revalidate before every use, and no shared/CDN
    /// cache may store it at all (the STR-NFR-004 suspension rule).
    /// Failures never reach here and stay no-store. The optional
    /// options parameter exists for the FQA-020 menu trim: the ETag
    /// hashes the exact serialized body either way, trimmed or not.</summary>
    private static IResult Revalidatable<T>(HttpContext http, T result, JsonSerializerOptions? options = null)
    {
        var json = JsonSerializer.Serialize(result, options ?? PublicJsonOptions);
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(json));
        var etag = $"\"q15-{Convert.ToHexString(hash)[..32].ToLowerInvariant()}\"";
        http.Response.Headers.CacheControl = "private, no-cache";
        http.Response.Headers.ETag = etag;
        var ifNoneMatch = http.Request.Headers.IfNoneMatch.ToString();
        if (ifNoneMatch.Length > 0 && ifNoneMatch.Split(',')
                .Select(v => v.Trim().TrimStart('W', '/').Trim())
                .Any(v => v == "*" || string.Equals(v, etag, StringComparison.Ordinal)))
            return Results.StatusCode(StatusCodes.Status304NotModified);
        return Results.Content(json, "application/json");
    }

    /// <summary>The one generic storefront failure: identical status, code,
    /// message and body shape for every non-visible state (STR-FR-027).</summary>
    private static bool IsConfiguredPlatformHost(IConfiguration configuration, string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var candidate = host.Trim().TrimEnd('.').ToLowerInvariant();
        var colon = candidate.LastIndexOf(':');
        if (colon > 0 && int.TryParse(candidate[(colon + 1)..], out _))
            candidate = candidate[..colon];
        var configured = new List<string>();
        configured.AddRange(configuration.GetSection("Platform:Hosts").Get<string[]>() ?? Array.Empty<string>());
        var single = configuration["Platform:Host"];
        if (!string.IsNullOrWhiteSpace(single))
            configured.AddRange(single.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries));
        return configured.Any(h =>
        {
            var value = h.Trim().TrimEnd('.').ToLowerInvariant();
            var c = value.LastIndexOf(':');
            if (c > 0 && int.TryParse(value[(c + 1)..], out _)) value = value[..c];
            return value == candidate;
        });
    }

    private static IResult StorefrontNotFound() => CanonicalProblem.Create(
        "store", "store.not_found", "The store was not found.", StatusCodes.Status404NotFound);

    /// <summary>
    /// The public store/branch QR resolve route (A-02, PRD §2.2/§11): a
    /// SEPARATE mapping beside MapStoreQrValidation. A store/branch QR is
    /// scanned by a customer's camera app with no Dastarkhwan page loaded
    /// yet, so the payload minted into print is a plain navigable GET URL —
    /// {PublicStorefront:BaseUrl}/qr/{token} — and this route is its
    /// landing. Anonymous is opted into on THIS endpoint only; the handler
    /// is handed only IStoreQrResolver (STR-SEC-017). Every failure answers
    /// one identical 404 Problem (store.qr_invalid, "The QR code is not
    /// valid."); success answers 302 Found — never 301/308, because a
    /// permanent redirect would be cached and would defeat revoke/rotate —
    /// to the RELATIVE clean tenant address (/{slug}, 2027-01-02: one
    /// address for the whole business, no branch links — a branch QR
    /// lands on the same tenant address and the branch is chosen
    /// inside) on whatever host served the request. The
    /// storefront's own visibility gate then decides what the customer
    /// sees; the resolver deliberately does not check IsPublic (D-134).
    /// Cache-Control: no-store rides success and failure alike.
    /// </summary>
    public static IEndpointRouteBuilder MapStoreQrResolution(this IEndpointRouteBuilder app)
    {
        app.MapGet("/qr/{token}", async (string token, HttpContext http, IStoreQrResolver resolver, CancellationToken ct) =>
        {
            NoStore(http);
            var context = await resolver.ResolveStoreQrAsync(token, ct);
            if (context is null) return StoreQrInvalid();
            // One tenant address for store and branch QRs alike.
            return Results.Redirect($"/{Uri.EscapeDataString(context.StoreSlug)}");
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        return app;
    }

    /// <summary>The one generic validation failure: identical status, code,
    /// message and body shape for every rejection reason (unknown, revoked,
    /// rotated, inactive, suspended, unentitled — and malformed input).</summary>
    private static IResult QrInvalid() => CanonicalProblem.Create(
        "store", "store.qr_invalid", "The table QR code is not valid.", StatusCodes.Status404NotFound);

    /// <summary>The one generic store/branch QR resolve failure (A-02):
    /// identical status, code, message and body shape for every rejection
    /// reason (malformed, unknown, revoked, rotated, inactive, suspended —
    /// there is no entitlement leg).</summary>
    private static IResult StoreQrInvalid() => CanonicalProblem.Create(
        "store", "store.qr_invalid", "The QR code is not valid.", StatusCodes.Status404NotFound);

    /// <summary>
    /// The anonymous custom-domain resolution route (completion program,
    /// A5b): GET /domains/resolve?host={host} answers 200 { slug } ONLY
    /// for an Active custom domain; every other state — unknown host,
    /// malformed host, Pending/Verified domain — answers ONE identical
    /// 404 Problem (no existence oracle, the STR-FR-027 discipline).
    /// Anonymous is opted into on THIS endpoint only; the handler is
    /// handed only IStoreDomainResolver (STR-SEC-017). The host comes
    /// from the QUERY, never the Host header: the header is transport
    /// data the caller does not choose on this route, and resolution by
    /// query keeps the lookup explicit, testable and immune to
    /// host-header injection (the resolver additionally matches exactly,
    /// after normalization — no suffix or wildcard matching).
    /// Q-17 (L12-09): no FE consumer today; RETAINED deliberately
    /// (D-150) as the host-integration seam (a reverse proxy / host
    /// process resolving a presented hostname without the SPA boot
    /// flow), oracle-free and rate-limited, pinned by contract tests.
    /// Same
    /// store.public rate limit and no-store posture as the rest of the
    /// anonymous Store surface. Canonical rule (2027-01-02): the free
    /// address is /{slug} (pages /{slug}/menu|checkout|contact|
    /// order/{number}); on an Active primary custom domain the host
    /// root is canonical (/, /menu, … — slug never repeated) and the
    /// serving layer 301s /{slug}/… there to the same page without
    /// the slug. This route only exposes the slug that decision needs.
    /// </summary>
    public static IEndpointRouteBuilder MapStoreDomainResolution(this IEndpointRouteBuilder app)
    {
        app.MapGet("/domains/resolve", async (string? host, HttpContext http, IStoreDomainResolver resolver, CancellationToken ct) =>
        {
            NoStore(http);
            var slug = await resolver.ResolveSlugByHostAsync(host, ct);
            return slug is null
                ? StorefrontNotFound()
                : Results.Ok(new DomainResolveResponse(slug));
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        // D-150 custom-domain SERVING: the SPA on a tenant's own domain
        // asks who it is serving without naming a host — the presented
        // host is Request.Host AFTER forwarded-headers processing, which
        // only honours X-Forwarded-Host from configured trusted proxies
        // (A-16), so a client cannot spoof another tenant's domain.
        // Unknown/unverified/unentitled/hidden all answer the one 404;
        // platform hosts resolve to nothing here and /platform stays
        // host-gated separately, untouched.
        app.MapGet("/domains/current", async (HttpContext http, IStoreDomainResolver resolver, CancellationToken ct) =>
        {
            NoStore(http);
            var slug = await resolver.ResolveSlugByHostAsync(http.Request.Host.Host, ct);
            return slug is null
                ? StorefrontNotFound()
                : Results.Ok(new DomainResolveResponse(slug));
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        // Storefront profile served by custom-domain host directly.
        // Q-17 (L12-09): no FE consumer today (boot uses /domains/current
        // then slug routes); RETAINED as the D-150 host-integration seam
        // on the same terms as /domains/resolve above.
        app.MapGet("/domains/current/storefront", async (HttpContext http,
            IStoreDomainResolver resolver, IStorePublicProfile profile, TimeProvider time, CancellationToken ct) =>
        {
            NoStore(http);
            var slug = await resolver.ResolveSlugByHostAsync(http.Request.Host.Host, ct);
            if (slug is null) return StorefrontNotFound();
            var result = await profile.GetPublicProfileAsync(slug, time.GetUtcNow().UtcDateTime, ct);
            return result is null ? StorefrontNotFound() : Revalidatable(http, result);
        }).AllowAnonymous().RequireRateLimiting(StorePublicPolicy);
        return app;
    }

    /// <summary>FQA-018 sizing, generous partition: 300 permits/min per
    /// store+IP. A storefront page load fans out to ~3-5 public calls
    /// (profile with branches embedded, menu, policies on demand;
    /// checkout revalidates menu+terms), so 300/min ≈ 60-100 page
    /// loads/min from one carrier-NAT egress IP against ONE shop —
    /// versus the old shared 60/min/IP across every store and route,
    /// which 429'd every shop after ~15-20 loads/min from one NAT IP.
    /// A single-IP script is still capped at 5 req/s sustained against
    /// one store, and order placement inside this partition is
    /// separately anti-spam capped per tenant+IP
    /// (AnonymousOrderAntiSpam), so the browsing bucket no longer
    /// doubles as the order-spam wall.</summary>
    public const int StorePublicGenerousPermitLimit = 300;

    /// <summary>S-01 order-credential partition limit — unchanged by
    /// FQA-018 (see ResolveStorePublicPartition).</summary>
    public const int StorePublicOrderCredentialPermitLimit = 30;

    /// <summary>B9 table-QR partition limit — unchanged by FQA-018
    /// (see ResolveStorePublicPartition).</summary>
    public const int StorePublicQrTablePermitLimit = 120;

    /// <summary>
    /// The store.public partition decision, extracted as a pure function
    /// so it is behaviourally testable without a host (public because
    /// Dastarkhwan.Integration has no InternalsVisibleTo grant and none
    /// is added casually; the StorePublicPolicy constant is the
    /// precedent). Inputs are the raw request path, the raw Host header
    /// value (port included) and the caller IP string; no DB lookup
    /// happens in the limiter.
    ///
    /// Partitions, in precedence order:
    /// 1. Order-credential routes (S-01): 30/min, keyed by IP ONLY —
    ///    never slug/order-number/phone/token, which are
    ///    attacker-mintable keys that would let probing rotate buckets.
    ///    A genuine customer polls status every ~30s (2/min) plus a
    ///    receipt/WhatsApp tap, so 30/min covers ~10 customers behind
    ///    one NAT egress while credential guessing and enumeration
    ///    probing throttle independently of menu browsing. UNCHANGED.
    /// 2. Table-token routes /qr/table… (STR-SEC-011, B9): 120/min,
    ///    IP only — never the token or its hash (unbounded,
    ///    attacker-mintable, and token material must not enter limiter
    ///    state). Polling is validate+bill every ~30s per diner
    ///    (2-4/min each); 120/min covers ~30-60 polling diners behind
    ///    one NAT egress, and guessing a 256-bit token stays a
    ///    non-event. UNCHANGED.
    /// 3. Everything else (generous, FQA-018): 300/min keyed by
    ///    store+IP so one shop's crowd behind a NAT egress cannot
    ///    consume another shop's budget from the same IP, while the
    ///    same store+IP is still limited. Store identity comes from
    ///    the path slug (/s/{slug}/…, which also covers order
    ///    placement) or, for the host-resolved custom-domain routes
    ///    (/domains/current[/storefront]), the Host header. Routes
    ///    with no store identity — anonymous /subscription/plans,
    ///    /qr/{token} resolve (A-02: a shop-wall QR scanned by many
    ///    customers behind one NAT egress belongs in the generous
    ///    partition, not the strict one), /domains/resolve (host in
    ///    the query, not the presented host) — stay IP-only.
    ///
    /// Slug/host keys are normalised (lower-cased; host port and one
    /// trailing dot stripped) because routing and DNS are
    /// case-insensitive: rotating case must not reset a bucket. Shape
    /// is validated (slug ≤64 chars of [a-z0-9-]; host ≤253 chars of
    /// DNS labels) and anything malformed falls back to the IP-only
    /// key, so attacker-minted garbage cannot create unbounded
    /// partitions. A WELL-FORMED fake slug/host still mints its own
    /// partition — the accepted tradeoff: it only ever reaches the
    /// cheap identical-404 path (no profile/menu payload is built),
    /// it cannot reset or drain the real store's bucket (a spoofed
    /// slug is a different key; the real slug from the attacker's IP
    /// draws only on that IP's budget for that store), and bounding
    /// cardinality harder would need a DB lookup or a shared IP
    /// ceiling in the limiter — the first is too costly per request,
    /// the second reintroduces the NAT collateral FQA-018 removes.
    /// </summary>
    public static (string PartitionKey, int PermitLimit) ResolveStorePublicPartition(
        string? path, string? host, string ip)
    {
        var segments = path?.Split('/', StringSplitOptions.RemoveEmptyEntries)
            ?? Array.Empty<string>();
        if (IsPublicOrderCredentialPath(segments))
            return ($"store-public:order-access:ip:{ip}", StorePublicOrderCredentialPermitLimit);
        if (segments is [var qr, var table, ..]
            && string.Equals(qr, "qr", StringComparison.OrdinalIgnoreCase)
            && string.Equals(table, "table", StringComparison.OrdinalIgnoreCase))
            return ($"store-public:qr:ip:{ip}", StorePublicQrTablePermitLimit);
        if (segments is [var s, var rawSlug, ..]
            && string.Equals(s, "s", StringComparison.OrdinalIgnoreCase)
            && TryNormalizeSlug(rawSlug, out var slug))
            return ($"store-public:store:{slug}:ip:{ip}", StorePublicGenerousPermitLimit);
        if (IsHostResolvedPath(segments) && TryNormalizeHost(host, out var normalizedHost))
            return ($"store-public:host:{normalizedHost}:ip:{ip}", StorePublicGenerousPermitLimit);
        return ($"store-public:ip:{ip}", StorePublicGenerousPermitLimit);
    }

    /// <summary>The host-resolved custom-domain routes: the presented
    /// Host header (after trusted-proxy forwarded-headers processing)
    /// is the store identity. /domains/resolve is deliberately absent
    /// — its host rides the query string, so it stays IP-only.</summary>
    private static bool IsHostResolvedPath(string[] segments)
        => (segments.Length == 2
                || (segments.Length == 3
                    && string.Equals(segments[2], "storefront", StringComparison.OrdinalIgnoreCase)))
            && string.Equals(segments[0], "domains", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[1], "current", StringComparison.OrdinalIgnoreCase);

    /// <summary>Slug shape gate for partition keys: 1-80 chars of
    /// (the minted-slug range is 3-80 — StoreService.NormalizeSlug)
    /// [a-z0-9-] after lower-casing (routing is case-insensitive, so
    /// case variants share one bucket). Anything else — underscores,
    /// dots, percent-escapes, unicode, overlong — is not a slug this
    /// platform mints and falls back to the IP-only key.</summary>
    private static bool TryNormalizeSlug(string raw, out string slug)
    {
        slug = string.Empty;
        if (raw.Length is 0 or > 80) return false;
        var lowered = raw.ToLowerInvariant();
        foreach (var c in lowered)
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
                return false;
        slug = lowered;
        return true;
    }

    /// <summary>Host shape gate for partition keys: port stripped,
    /// lower-cased, one trailing dot stripped (example.com. is the
    /// same host and must share the bucket), then DNS-label shape —
    /// total ≤253, labels 1-63 of [a-z0-9-], no leading/trailing
    /// hyphen per label (punycode xn--… passes). IP literals, IPv6
    /// brackets, underscores, whitespace and bad ports fall back to
    /// the IP-only key: a custom domain is never any of those.</summary>
    private static bool TryNormalizeHost(string? raw, out string host)
    {
        host = string.Empty;
        if (string.IsNullOrEmpty(raw) || raw.Length > 259) return false;
        var candidate = raw;
        var colon = candidate.LastIndexOf(':');
        if (colon >= 0)
        {
            var port = candidate[(colon + 1)..];
            if (port.Length is 0 or > 5 || port.Any(c => c is < '0' or > '9'))
                return false;
            candidate = candidate[..colon];
            if (candidate.Contains(':')) return false; // IPv6 / garbage
        }
        if (candidate.EndsWith('.')) candidate = candidate[..^1];
        if (candidate.Length is 0 or > 253) return false;
        var lowered = candidate.ToLowerInvariant();
        foreach (var label in lowered.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                return false;
            foreach (var c in label)
                if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
                    return false;
        }
        host = lowered;
        return true;
    }

    /// <summary>Registers the "store.public" policy beside the host's other
    /// rate-limit policies (the AddTenantRateLimiting precedent). The
    /// partition decision itself lives in ResolveStorePublicPartition;
    /// fixed window 1 minute, QueueLimit 0 and the 429 + Retry-After
    /// behaviour are as before.</summary>
    public static IServiceCollection AddStorePublicRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(StorePublicPolicy, httpContext =>
            {
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var (partitionKey, permitLimit) = ResolveStorePublicPartition(
                    httpContext.Request.Path.Value, httpContext.Request.Host.Value, ip);
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey,
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    });
            });
        });
        return services;
    }

    /// <summary>S-01: exactly the four public order credential routes —
    /// /s/{slug}/orders/{orderNumber}/(status|receipt|cancel|whatsapp-link).
    /// Segment-exact, so placement (/s/{slug}/orders,
    /// /s/{slug}/branches/{code}/orders) and every browsing route stay in
    /// the generous partition. The literal segments compare
    /// OrdinalIgnoreCase: routing itself is case-insensitive, so
    /// /S/{slug}/ORDERS/{orderNumber}/STATUS reaches the same handler
    /// and must draw from the same 30/min partition, not slip into the
    /// generous one by capitalisation.</summary>
    private static bool IsPublicOrderCredentialPath(string[] segments)
    {
        return segments is { Length: 5 }
            && string.Equals(segments[0], "s", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "orders", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(segments[4], "status", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[4], "receipt", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[4], "cancel", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[4], "whatsapp-link", StringComparison.OrdinalIgnoreCase));
    }

    private static IResult ToHttp<T>(StoreResult<T> result)
        // A successful null value (e.g. "no shop boundary saved yet") must
        // serialize as an explicit JSON null body. Results.Ok(null) writes
        // an EMPTY body, which clients read as undefined — React Query then
        // errors the query ("Query data cannot be undefined") and the
        // boundary editor showed "could not be loaded" on every branch
        // without a saved boundary (owner live bug, 2026-12-17).
        => result.IsSuccess
            ? result.Value is null
                ? Results.Content("null", "application/json")
                : Results.Ok(result.Value)
            : CanonicalProblem.Create(
                "store", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus,
                CanonicalProblem.ErrorsExtension(
                    result.Failure.FieldErrors?.Select(e => (e.Field, e.Message))));
}

/// <summary>The validate request body SHAPE: the token, and nothing else — the
/// route accepts no slug, branch or table parameter that could be replayed
/// against the resolved chain (ST-08 security ruling). The handler parses this
/// shape manually rather than model-binding it, so a malformed body receives
/// the route's one generic failure instead of a framework 400 (ST-08 P2-1).</summary>
public sealed record ValidateTableQrRequest(string? Token);

/// <summary>The validate success body: only what the customer's phone needs to
/// render the table landing — display names, the store slug and (overhaul
/// 2026-12-10) the branch code, so the guest menu can be the branch menu
/// (GET /s/{slug}/branches/{code}/menu?channel=DineIn) instead of the
/// store-context menu whose prices/availability placement then contradicts.
/// The code is already public — it is the branch's segment in every public
/// branch URL — so this widens the §D.10 allow-list by no new information.
/// Still no ids, no status fields, no entitlement or availability data.</summary>
public sealed record TableQrValidationResponse(string StoreName, string BranchName, string TableName,
    string? SectionName, string StoreSlug, string BranchCode,
    // B9 appended: live session state ("None" | "Open" | "BillRequested"),
    // whether ordering can join now, and the applicable rates/fees
    // placement will snapshot (tax + service charge for dine-in; delivery
    // fee carried for completeness). Display only, server-priced placement.
    string SessionStatus = "None", bool HasOpenSession = false,
    decimal TaxRatePercent = 0m, decimal ServiceChargeRatePercent = 0m,
    decimal DeliveryFeeAmount = 0m,
    // Dine-in verification summary (2026-12-16), appended.
    TableQrVerificationSummary? Verification = null,
    // E-01 appended: scan_and_order (default) | waiter_activation.
    string ActivationMode = DineInActivationModes.ScanAndOrder,
    // E-09 appended: coarse availability for THIS resolved table —
    // IsOpen (hours verdict), NextOpeningUtc while closed, the branch
    // Timezone that opening is read in, and DineInAvailable (the
    // composed entitled ∧ configured ∧ open boolean; legs collapsed).
    // Nulls only when the verdict itself is unavailable.
    bool? IsOpen = null, DateTime? NextOpeningUtc = null,
    string? Timezone = null, bool? DineInAvailable = null,
    // Table/QR terms consent, appended: whether the token-resolved
    // store has published Ordering Terms (with the exact version +
    // content hash placement demands acceptance of) and whether a
    // Privacy Policy is published. Defaults are the unpublished
    // truth, so older constructions stay honest.
    bool HasPublishedOrderingTerms = false,
    int? OrderingTermsVersion = null,
    string? OrderingTermsContentSha256 = null,
    bool HasPublishedPrivacyPolicy = false,
    // Table ordering pause (2027-01-02), appended: guest ordering is
    // paused at this table (menu/bill still visible).
    bool OrderingPaused = false);

/// <summary>The POST /qr/table/policy success body: the current
/// published policy of the requested kind for the token-resolved
/// store — canonical kind word ("terms" | "privacy"), version,
/// content, its SHA-256 and publication instant. Deliberately NO
/// VersionId and no tenant/store/branch Guid: the guest needs the
/// text and the hash placement checks, nothing internal.</summary>
public sealed record TableQrPolicyResponse(string Kind, int Version, string Content,
    string ContentSha256, DateTime PublishedAtUtc);

/// <summary>What the guest page may know about dine-in verification
/// (2026-12-16): the policy, the area mode and the accuracy ceiling
/// — never the geometry. Absent configuration reads
/// qr_only/disabled/100.</summary>
public sealed record TableQrVerificationSummary(string Policy, string AreaMode, int MaxAccuracyMeters);

/// <summary>The Web-composition canonical base for minted QR payloads
/// (A-02, D-134): section "PublicStorefront", key "BaseUrl" — absolute, no
/// trailing slash, on the Dastarkhwan-controlled host. Null when unset, in
/// which case the endpoint layer falls back to the request scheme + host
/// (development only). Registered as a singleton; NOT Store-module config
/// (Store returns tokens; URL composition is a host concern).</summary>
public sealed record PublicStorefrontOptions(string? BaseUrl);

/// <summary>The domain-resolve success body (A5b): the store's canonical
/// slug, and nothing else — no ids, no store data, no business name in
/// the address field (the caller follows to /{slug} on the free address
/// or / on the custom domain for everything else).</summary>
public sealed record DomainResolveResponse(string Slug);

/// <summary>The JSON issue response for a store/branch QR (A-02): the
/// service's IssueStoreQrResult (metadata + the raw token, disclosed exactly
/// once) plus the PayloadUrl composed at this endpoint layer — the absolute
/// resolve URL a client renders into print if it does not use the PNG
/// endpoint. Local to Integration: the service result itself is unchanged.</summary>
public sealed record StoreQrIssueResponse(StoreQrDto Qr, string RawToken, string PayloadUrl);
