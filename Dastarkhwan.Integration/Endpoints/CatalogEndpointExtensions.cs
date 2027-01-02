using CoreKit.Access.Endpoints;
using CoreKit.Catalog.Contracts;
using Dastarkhwan.Integration.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using System.Text.Json;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>Composes Catalog use cases with the host's Access permissions; the module never depends on Access.</summary>
public static class CatalogEndpointExtensions
{
    public static IEndpointRouteBuilder MapCatalog(this IEndpointRouteBuilder app, string prefix = "/catalog")
    {
        var group = app.MapGroup(prefix).WithTags("Catalog");

        // Products: reads require catalog.view, writes require catalog.manage plus
        // the tenant.write rate limit, and the service layer re-checks both (fresh
        // on writes) — the Store endpoint discipline verbatim.
        group.MapPost("/products", async (CreateCatalogProductRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CreateProductAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // OB-08: idempotent first-food composite (ensure group + create +
        // place, one save; replay returns the same ids).
        group.MapPost("/first-food", async (CreateCatalogFirstFoodRequest request, ICatalogFirstFoodService service, CancellationToken ct) =>
            ToHttp(await service.CreateFirstFoodAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/products", async (int? page, int? pageSize, string? search, bool? isActive, string? sort, bool? isDeal, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListProductsAsync(page ?? 1, pageSize ?? 20, search, isActive, sort, isDeal, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        group.MapGet("/products/{productId:guid}", async (Guid productId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.GetProductAsync(productId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        group.MapPut("/products/{productId:guid}", async (Guid productId, UpdateCatalogProductRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.UpdateProductAsync(productId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/products/{productId:guid}/deactivate", async (Guid productId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateProductAsync(productId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/products/{productId:guid}/activate", async (Guid productId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ActivateProductAsync(productId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Copy (B-23, D-128): a deep copy under a new identity that starts
        // INACTIVE — the merchant activates it explicitly when ready.
        group.MapPost("/products/{productId:guid}/copy", async (Guid productId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CopyProductAsync(productId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Permanent delete (B-25(a), D-128; owner reversal 2026-12-16):
        // ordered products delete too — order history is snapshot-based.
        // A product inside a deal answers catalog.product_in_deal (409)
        // naming the deal(s); the deleted food stops selling from the
        // live menu immediately (live existence check, no republish).
        group.MapDelete("/products/{productId:guid}", async (Guid productId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeleteProductAsync(productId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Menus: the default menu read is the lazy-initialization surface (D-076
        // decision 6) — the first Catalog call for a store ensures it exists.
        // Single-menu facade (Phase 2): one merged menu read +
        // atomic publish-all-serving over the legacy menus below.
        group.MapGet("/menu", async (ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.GetMergedMenuAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        // Changes today (2027-01-02): structured menu activity feed.
        // catalog.manage only — cashier/waiter/kitchen hold catalog.view
        // and get no staff-change feed; the service narrows branch-only
        // managers to their assigned branches plus shared changes.
        group.MapGet("/activity/today", async (ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.GetMenuActivityTodayAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage");
        group.MapGet("/activity", async (string? cursor, string? q, string? kind, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListMenuActivityAsync(cursor, q, kind, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage");
        group.MapPost("/activity/seen", async (ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.MarkMenuActivitySeenAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/menu/publish-all", async (ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.PublishAllServingAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/menus/default", async (ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.GetDefaultMenuAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        group.MapGet("/menus", async (int? page, int? pageSize, string? search, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListMenusAsync(page ?? 1, pageSize ?? 20, search, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        // Copy (B-23, D-128): the copy is an unpublished DRAFT with the
        // source's sections, items and branch assignment.
        group.MapPost("/menus/{menuId:guid}/copy", async (Guid menuId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CopyMenuAsync(menuId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/menus", async (CreateCatalogMenuRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CreateMenuAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/menus/{menuId:guid}", async (Guid menuId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.GetMenuAsync(menuId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        group.MapPut("/menus/{menuId:guid}", async (Guid menuId, UpdateCatalogMenuRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.UpdateMenuAsync(menuId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/menus/{menuId:guid}/archive", async (Guid menuId, HttpContext http, ICatalogService service, CancellationToken ct) =>
            await ReadActionStampAsync(http, ct) is var (stamp, malformed) && malformed
                ? StampMalformed()
                : ToHttp(await service.ArchiveMenuAsync(menuId, stamp, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Publish (Phase 5): the explicit, atomic snapshot flip — the only way
        // draft content reaches the public menu. Folds under catalog.manage
        // (D-076 decision 9).
        group.MapPost("/menus/{menuId:guid}/publish", async (Guid menuId, HttpContext http, ICatalogService service, CancellationToken ct) =>
            await ReadActionStampAsync(http, ct) is var (stamp, malformed) && malformed
                ? StampMalformed()
                : ToHttp(await service.PublishMenuAsync(menuId, stamp, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Unpublish (D-146B): take the menu offline without archiving it —
        // the exit for a menu that can no longer re-publish (e.g. its last
        // sellable item was removed) whose stale snapshot would otherwise
        // stay live forever.
        group.MapPost("/menus/{menuId:guid}/unpublish", async (Guid menuId, HttpContext http, ICatalogService service, CancellationToken ct) =>
            await ReadActionStampAsync(http, ct) is var (stamp, malformed) && malformed
                ? StampMalformed()
                : ToHttp(await service.UnpublishMenuAsync(menuId, stamp, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Atomic reorder (P4/QA-04): full ordered section/item ids, one
        // transaction — replaces the builder's N sequential reorder PUTs.
        group.MapPut("/menus/{menuId:guid}/reorder", async (Guid menuId, ReorderCatalogMenuRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ReorderMenuAsync(menuId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Menus containing a product (D-146B): the product editor's
        // republish-exactly-these read.
        group.MapGet("/products/{productId:guid}/menus", async (Guid productId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListMenusContainingProductAsync(productId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");

        // Sections: dumb organization labels on the menu, same write discipline.
        group.MapPost("/menus/{menuId:guid}/sections", async (Guid menuId, CreateCatalogMenuSectionRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CreateSectionAsync(menuId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/menus/{menuId:guid}/sections/{sectionId:guid}", async (Guid menuId, Guid sectionId, UpdateCatalogMenuSectionRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.UpdateSectionAsync(menuId, sectionId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/menus/{menuId:guid}/sections/{sectionId:guid}/deactivate", async (Guid menuId, Guid sectionId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateSectionAsync(menuId, sectionId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/menus/{menuId:guid}/sections/{sectionId:guid}/activate", async (Guid menuId, Guid sectionId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ActivateSectionAsync(menuId, sectionId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Category delete/duplicate (Menu Builder 2026-12-16): delete
        // unsections placements and keeps the foods; copy duplicates the
        // placements and their branch overrides.
        group.MapDelete("/menus/{menuId:guid}/sections/{sectionId:guid}", async (Guid menuId, Guid sectionId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeleteSectionAsync(menuId, sectionId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/menus/{menuId:guid}/sections/{sectionId:guid}/copy", async (Guid menuId, Guid sectionId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CopySectionAsync(menuId, sectionId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Pre-publish check (2026-12-16): problems linked to records,
        // warnings, summary counts — no state change.
        group.MapGet("/menus/{menuId:guid}/publish-check", async (Guid menuId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.GetPublishCheckAsync(menuId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        // Every branch override on the menu in one read (Branch Pricing).
        group.MapGet("/menus/{menuId:guid}/branch-overrides", async (Guid menuId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListMenuBranchOverridesAsync(menuId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        // Prices smart batch (2027-01-02): copy / bulk / reset / restore
        // one branch's differences atomically — catalog.manage +
        // tenant.write like every Catalog write; the service re-checks
        // fresh with branch narrowing on target (and copy source).
        group.MapPost("/menus/{menuId:guid}/branch-differences/batch", async (Guid menuId, BranchDifferencesBatchRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ApplyBranchDifferencesBatchAsync(menuId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Menu items: placements of products on the menu.
        group.MapPost("/menus/{menuId:guid}/items", async (Guid menuId, CreateCatalogMenuItemRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.AddMenuItemAsync(menuId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/menus/{menuId:guid}/items/{itemId:guid}", async (Guid menuId, Guid itemId, UpdateCatalogMenuItemRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.UpdateMenuItemAsync(menuId, itemId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/menus/{menuId:guid}/items/{itemId:guid}", async (Guid menuId, Guid itemId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.RemoveMenuItemAsync(menuId, itemId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Bulk edits (A-08, D-132): all-or-nothing batch availability and
        // price edits over one menu's placements — drafts only, one
        // transaction, catalog.manage + tenant.write like every Catalog
        // write; the service re-checks fresh.
        group.MapPost("/bulk/availability", async (BulkAvailabilityRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.BulkSetAvailabilityAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/bulk/prices", async (BulkPriceRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.BulkAdjustPricesAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Product detail: the product with its variants and modifier groups —
        // the Menu Builder's product editor read (Phase 3).
        group.MapGet("/products/{productId:guid}/detail", async (Guid productId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.GetProductDetailAsync(productId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");

        // Variants: absolute-priced versions of a product (Phase 3).
        group.MapPost("/products/{productId:guid}/variants", async (Guid productId, CreateCatalogVariantRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CreateVariantAsync(productId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/products/{productId:guid}/variants/{variantId:guid}", async (Guid productId, Guid variantId, UpdateCatalogVariantRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.UpdateVariantAsync(productId, variantId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/products/{productId:guid}/variants/{variantId:guid}/deactivate", async (Guid productId, Guid variantId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateVariantAsync(productId, variantId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/products/{productId:guid}/variants/{variantId:guid}/activate", async (Guid productId, Guid variantId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ActivateVariantAsync(productId, variantId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/products/{productId:guid}/variants/{variantId:guid}", async (Guid productId, Guid variantId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeleteVariantAsync(productId, variantId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Modifier groups and their modifiers (Phase 3).
        group.MapPost("/products/{productId:guid}/modifier-groups", async (Guid productId, CreateCatalogModifierGroupRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CreateModifierGroupAsync(productId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/products/{productId:guid}/modifier-groups/{groupId:guid}", async (Guid productId, Guid groupId, UpdateCatalogModifierGroupRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.UpdateModifierGroupAsync(productId, groupId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/products/{productId:guid}/modifier-groups/{groupId:guid}/deactivate", async (Guid productId, Guid groupId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateModifierGroupAsync(productId, groupId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/products/{productId:guid}/modifier-groups/{groupId:guid}/activate", async (Guid productId, Guid groupId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ActivateModifierGroupAsync(productId, groupId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/products/{productId:guid}/modifier-groups/{groupId:guid}", async (Guid productId, Guid groupId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeleteModifierGroupAsync(productId, groupId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/products/{productId:guid}/modifier-groups/{groupId:guid}/modifiers", async (Guid productId, Guid groupId, CreateCatalogModifierRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CreateModifierAsync(productId, groupId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/products/{productId:guid}/modifier-groups/{groupId:guid}/modifiers/{modifierId:guid}", async (Guid productId, Guid groupId, Guid modifierId, UpdateCatalogModifierRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.UpdateModifierAsync(productId, groupId, modifierId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/products/{productId:guid}/modifier-groups/{groupId:guid}/modifiers/{modifierId:guid}/deactivate", async (Guid productId, Guid groupId, Guid modifierId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateModifierAsync(productId, groupId, modifierId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/products/{productId:guid}/modifier-groups/{groupId:guid}/modifiers/{modifierId:guid}/activate", async (Guid productId, Guid groupId, Guid modifierId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ActivateModifierAsync(productId, groupId, modifierId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/products/{productId:guid}/modifier-groups/{groupId:guid}/modifiers/{modifierId:guid}", async (Guid productId, Guid groupId, Guid modifierId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeleteModifierAsync(productId, groupId, modifierId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Store-level reusable add-on groups (Menu Builder 2026-12-16):
        // one group assigned to many foods. Per-product DELETE above is
        // unassign-only; DELETE here deletes the group itself.
        group.MapGet("/modifier-groups", async (string? search, bool? isActive, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListModifierGroupsAsync(search, isActive, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        group.MapPost("/modifier-groups", async (CreateCatalogModifierGroupRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CreateStoreModifierGroupAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/modifier-groups/{groupId:guid}", async (Guid groupId, UpdateCatalogModifierGroupRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.UpdateStoreModifierGroupAsync(groupId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/modifier-groups/{groupId:guid}/deactivate", async (Guid groupId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateStoreModifierGroupAsync(groupId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/modifier-groups/{groupId:guid}/activate", async (Guid groupId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ActivateStoreModifierGroupAsync(groupId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/modifier-groups/{groupId:guid}", async (Guid groupId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeleteStoreModifierGroupAsync(groupId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/modifier-groups/{groupId:guid}/copy", async (Guid groupId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CopyModifierGroupAsync(groupId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/modifier-groups/{groupId:guid}/modifiers", async (Guid groupId, CreateCatalogModifierRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.CreateGroupModifierAsync(groupId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/modifier-groups/{groupId:guid}/modifiers/{modifierId:guid}", async (Guid groupId, Guid modifierId, UpdateCatalogModifierRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.UpdateGroupModifierAsync(groupId, modifierId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/modifier-groups/{groupId:guid}/modifiers/{modifierId:guid}/deactivate", async (Guid groupId, Guid modifierId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeactivateGroupModifierAsync(groupId, modifierId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/modifier-groups/{groupId:guid}/modifiers/{modifierId:guid}/activate", async (Guid groupId, Guid modifierId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ActivateGroupModifierAsync(groupId, modifierId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/modifier-groups/{groupId:guid}/modifiers/{modifierId:guid}", async (Guid groupId, Guid modifierId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.DeleteGroupModifierAsync(groupId, modifierId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Assignment from either side: group -> foods, food -> groups.
        group.MapPut("/modifier-groups/{groupId:guid}/products", async (Guid groupId, SetCatalogModifierGroupProductsRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.SetModifierGroupProductsAsync(groupId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPut("/products/{productId:guid}/modifier-groups", async (Guid productId, SetCatalogProductModifierGroupsRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.SetProductModifierGroupsAsync(productId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Branch add-on choice prices (2026-12-16): branch-scoped
        // catalog.manage on that branch suffices, like branch overrides.
        group.MapGet("/branches/{branchId:guid}/modifier-overrides", async (Guid branchId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListBranchModifierOverridesAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        group.MapPut("/branches/{branchId:guid}/modifiers/{modifierId:guid}/price", async (Guid branchId, Guid modifierId, SetCatalogBranchModifierPriceRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.SetBranchModifierPriceAsync(branchId, modifierId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/branches/{branchId:guid}/modifiers/{modifierId:guid}/price", async (Guid branchId, Guid modifierId, Guid? concurrencyStamp, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ClearBranchModifierPriceAsync(branchId, modifierId, concurrencyStamp, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Branch size prices (Q-09): branch-scoped catalog.manage on that
        // branch suffices, like branch choice prices.
        group.MapGet("/branches/{branchId:guid}/variant-overrides", async (Guid branchId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListBranchVariantOverridesAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        group.MapPut("/branches/{branchId:guid}/variants/{variantId:guid}/price", async (Guid branchId, Guid variantId, SetCatalogBranchVariantPriceRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.SetBranchVariantPriceAsync(branchId, variantId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/branches/{branchId:guid}/variants/{variantId:guid}/price", async (Guid branchId, Guid variantId, Guid? concurrencyStamp, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ClearBranchVariantPriceAsync(branchId, variantId, concurrencyStamp, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Menu branch assignment: replace-set; empty = all branches (Phase 4).
        group.MapPut("/menus/{menuId:guid}/branches", async (Guid menuId, SetCatalogMenuBranchesRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.SetMenuBranchesAsync(menuId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // Branch item overrides: per-branch price and availability (Phase 3).
        group.MapGet("/menus/{menuId:guid}/items/{itemId:guid}/branch-overrides", async (Guid menuId, Guid itemId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListBranchOverridesAsync(menuId, itemId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        group.MapPut("/menus/{menuId:guid}/items/{itemId:guid}/branch-overrides/{branchId:guid}", async (Guid menuId, Guid itemId, Guid branchId, SetCatalogBranchOverrideRequest request, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.SetBranchOverrideAsync(menuId, itemId, branchId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/menus/{menuId:guid}/items/{itemId:guid}/branch-overrides/{branchId:guid}", async (Guid menuId, Guid itemId, Guid branchId, Guid? concurrencyStamp, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ClearBranchOverrideAsync(menuId, itemId, branchId, concurrencyStamp, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");

        // CSV import/export (Phase 6): the staged workflow — stage,
        // review, confirm — plus menu exports. Import/export fold under
        // catalog.manage (D-076 decision 9). There is deliberately NO
        // multipart file-upload route: the binding rule is browser-parsed,
        // the original spreadsheet is never uploaded, so the legacy
        // POST /catalog/import original-file endpoint was removed
        // (2026-12-22 MVP fix stack) and only structured rows arrive.
        // Structured-rows import (D-100): rows the client parsed and mapped
        // itself arrive as JSON — the staged session flow,
        // with no file parsing on the server. CTO-01: a full 10,000-row list
        // is several MB as JSON, over the host's 1 MB request-body ceiling,
        // so the client sends bounded parts — the first part stages the
        // session here, later parts append below. Both routes read the body
        // themselves (bounded) so an oversize part is answered with the real
        // cause in plain words, never a generic transport failure.
        group.MapPost("/import/rows", async (HttpContext http, ICatalogExcelService service, CancellationToken ct) =>
        {
            var (request, error) = await ReadImportRowsRequestAsync(http, ct);
            return error ?? ToHttp(await service.StageImportRowsAsync(request!, ct));
        }).RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/import/{sessionId:guid}/rows", async (Guid sessionId, HttpContext http, ICatalogExcelService service, CancellationToken ct) =>
        {
            var (request, error) = await ReadImportRowsRequestAsync(http, ct);
            return error ?? ToHttp(await service.AppendImportRowsAsync(sessionId, request!, ct));
        }).RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapGet("/import/{sessionId:guid}", async (Guid sessionId, ICatalogExcelService service, CancellationToken ct) =>
            ToHttp(await service.GetImportSessionAsync(sessionId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        group.MapPut("/import/{sessionId:guid}/rows/{rowId:guid}", async (Guid sessionId, Guid rowId, UpdateCatalogImportRowRequest request, ICatalogExcelService service, CancellationToken ct) =>
            ToHttp(await service.UpdateImportRowAsync(sessionId, rowId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/import/{sessionId:guid}/confirm", async (Guid sessionId, ConfirmCatalogImportRequest? request, ICatalogExcelService service, CancellationToken ct) =>
            ToHttp(await service.ConfirmImportAsync(sessionId, request ?? new ConfirmCatalogImportRequest(), ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        group.MapDelete("/import/{sessionId:guid}", async (Guid sessionId, ICatalogExcelService service, CancellationToken ct) =>
            ToHttp(await service.DiscardImportAsync(sessionId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.manage").RequireRateLimiting("tenant.write");
        // Export is a read of view-readable data (section/product/
        // description/price/modifiers/variant prices — no prep notes or
        // other manage-only fields), so it aligns with catalog.view like
        // the import-session read and orders export (01 §4.4). The
        // service still fresh-checks and audits the egress.
        group.MapGet("/export.csv", async (Guid? menuId, ICatalogExcelService service, CancellationToken ct) =>
            ToFile(await service.ExportMenuCsvAsync(menuId, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");

        // Staff published menu (B7): the branch-resolved PUBLISHED menu for
        // order-taking — any of catalog.view / orders.create / orders.update,
        // so a cashier/waiter reads exactly what checkout charges without
        // catalog editing rights. The service re-checks the same set.
        group.MapGet("/published-menu", async (Guid? branchId, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.GetStaffPublishedMenuAsync(branchId, ct)))
            .RequireAuthorization()
            .RequireAccessPermissionAny("catalog.view", "orders.create", "orders.update");

        group.MapGet("/audit", async (int? page, int? pageSize, ICatalogService service, CancellationToken ct) =>
            ToHttp(await service.ListAuditAsync(page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("catalog.view");
        return app;
    }

    /// <summary>Reads the optional concurrency stamp for a menu action
    /// (publish/unpublish/archive, SEC-05): ?concurrencyStamp= wins, else a
    /// JSON body { "concurrencyStamp": "..." } when one was sent. An absent
    /// or empty body (every existing caller) reads as no stamp — the action
    /// stays backward-compatible. A present-but-malformed stamp is a
    /// validation refusal (E-09).</summary>
    /// <summary>The per-part body bound for structured-rows import (CTO-01):
    /// the host's global 1 MB Kestrel ceiling (Program.cs), named here so the
    /// refusal can state it. The client keeps each part well under it.</summary>
    private const long MaxImportRowsRequestBytes = 1_048_576;

    private static IResult ImportPartTooLarge() => CanonicalProblem.Create(
        "catalog", "catalog.import_too_large",
        "This part of the list is too big to send at once (over 1 MB). "
        + "Send the list in smaller parts — the import page does this for you — or split the file into smaller lists.",
        StatusCodes.Status413PayloadTooLarge);

    /// <summary>Reads one structured-rows import part with the body bound
    /// enforced in the open: an oversize part (declared or streamed) and a
    /// malformed body each get a plain, cause-naming refusal instead of the
    /// framework's generic transport/binding failure.</summary>
    private static async Task<(StageCatalogImportRowsRequest? Request, IResult? Error)>
        ReadImportRowsRequestAsync(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength is > MaxImportRowsRequestBytes)
            return (null, ImportPartTooLarge());
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxImportRowsRequestBytes)
                    return (null, ImportPartTooLarge());
            }
            if (buffer.Length == 0)
                return (null, CanonicalProblem.Create("catalog", "catalog.validation",
                    "Import rows are required.", StatusCodes.Status400BadRequest));
            buffer.Position = 0;
            var request = await JsonSerializer.DeserializeAsync<StageCatalogImportRowsRequest>(
                buffer, new JsonSerializerOptions(JsonSerializerDefaults.Web), ct);
            return request is null
                ? (null, CanonicalProblem.Create("catalog", "catalog.validation",
                    "Import rows are required.", StatusCodes.Status400BadRequest))
                : (request, null);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // Kestrel's own ceiling fired while streaming (no Content-Length
            // to pre-check): same plain cause, not the generic envelope.
            return (null, ImportPartTooLarge());
        }
        catch (JsonException)
        {
            return (null, CanonicalProblem.Create("catalog", "catalog.validation",
                "The import rows could not be read. Please send the list again from the import page.",
                StatusCodes.Status400BadRequest));
        }
    }

    private static IResult StampMalformed() => CanonicalProblem.Create(
        "catalog", "catalog.validation",
        "The concurrency stamp is not a valid identifier.", StatusCodes.Status400BadRequest);

    private static async Task<(Guid? Stamp, bool Malformed)> ReadActionStampAsync(HttpContext http, CancellationToken ct)
    {
        // E-09: a PRESENT but malformed stamp is a validation refusal —
        // silently treating it as "no stamp" would drop the caller's
        // optimistic-concurrency protection without telling them.
        var query = http.Request.Query["concurrencyStamp"].ToString();
        if (!string.IsNullOrWhiteSpace(query))
            return Guid.TryParse(query, out var fromQuery) ? (fromQuery, false) : (null, true);
        if (http.Request.ContentLength is not > 0) return (null, false);
        try
        {
            var body = await JsonSerializer.DeserializeAsync<CatalogMenuActionRequest>(
                http.Request.Body,
                new JsonSerializerOptions(JsonSerializerDefaults.Web), ct);
            return (body?.ConcurrencyStamp, false);
        }
        catch (JsonException)
        {
            return (null, true);
        }
    }

    private static IResult ToHttp<T>(CatalogResult<T> result)
    {
        // D-146B: publish warnings are carried on CatalogMenuDto.Warnings by
        // the service, so the success body surfaces them (they were dropped
        // here before — the result-level Warnings never reached the wire).
        // Q-17 (L12-04): explicit JSON null, never an empty success body.
        if (result.IsSuccess)
            return result.Value is null
                ? Results.Content("null", "application/json")
                : Results.Ok(result.Value);
        var extensions = new Dictionary<string, object?>();
        // A-08 (D-132): a whole-batch failure names the offending ids in the
        // problem's extension data — ids only, nothing else about the rows
        // (foreign ≡ missing, reported identically).
        if (result.Failure!.OffendingIds is { Count: > 0 } offending)
            extensions["itemIds"] = offending.Select(id => id.ToString("N")).ToArray();
        // P5/BE-05: structured publish problems ride the "problems"
        // extension; the detail message shape is unchanged.
        // OB-09: field-level validation errors ride the "errors"
        // extension; detail stays the first message.
        if (result.Failure.FieldErrors is { Count: > 0 } fieldErrors)
            extensions["errors"] = fieldErrors
                .Select(e => new { field = e.Field, message = e.Message }).ToArray();
        if (result.Failure.Problems is { Count: > 0 } problems)
            // DTO serializes to the same {code,message,productName} wire
            // shape; the dictionary form tripped the D-059 extension-key scan.
            extensions["problems"] = problems;
        return CanonicalProblem.Create(
            "catalog", result.Failure.Code, result.Failure.Message, result.Failure.HttpStatus,
            extensions.Count > 0 ? extensions : null);
    }

    private static IResult ToFile(CatalogResult<CatalogFileDto> result)
        => result.IsSuccess
            ? Results.File(result.Value!.Content, result.Value.ContentType, result.Value.FileName)
            : CanonicalProblem.Create(
                "catalog", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus,
                CanonicalProblem.ErrorsExtension(
                    result.Failure.FieldErrors?.Select(e => (e.Field, e.Message))));
}
