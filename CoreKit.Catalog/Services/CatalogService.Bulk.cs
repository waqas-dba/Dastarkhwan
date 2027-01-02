using System.Globalization;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — bulk menu edits (A-08, D-132; PRD §3). Two transactional
/// operations over the existing single-item mutation paths: the batch loads
/// its rows in bounded queries, mutates them with the same field-level rules
/// the single-item operations apply (the D-100 money standard via
/// ValidateMoney, Touch/TouchMenu draft-revision discipline, StageAudit),
/// and saves ONCE. B-23's copy operations extracted no shared row-mutation
/// core (they build new rows inline), so the bulk paths compose the shared
/// helpers rather than a per-item core that does not exist.
///
/// Failure semantics are all-or-nothing (the SetMenuBranchesAsync
/// precedent): the ENTIRE batch is validated first — every id resolves
/// inside the caller's store/menu, any foreign/missing id fails the whole
/// request with the single catalog.not_found and the offending ids in the
/// failure's extension data (ids only) — then every new price is computed
/// and money-validated, and only then does anything mutate. A concurrency
/// clash on the one save answers catalog.concurrency_conflict and NONE of
/// the batch lands. Items already in the target state are no-ops
/// (AlreadyInState), never failures and never audited (the
/// SetProductActiveAsync idempotence precedent). Drafts only: the archived
/// freeze is LoadEditableMenuAsync's, and nothing reaches customers until
/// the next explicit publish (D-076 decision 5).
/// </summary>
public sealed partial class CatalogService
{
    /// <summary>The batch cap (D-132): a full menu section reprice is the
    /// real use case, and the operation is one bounded load + one save —
    /// no N+1 — so 200 sits deliberately above the house's 100 page/line
    /// caps.</summary>
    // Internal since FluentValidation Stage 4: the bulk request validators
    // mirror this lifted cap verbatim.
    internal const int MaxBulkBatchSize = 200;

    // ---------------------------------------------------------------------------
    // Bulk availability
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<BulkOperationResultDto>> BulkSetAvailabilityAsync(
        BulkAvailabilityRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<BulkOperationResultDto>(
            CatalogPermissionNames.Manage, fresh: true, ct,
            branchIds: request is { Target: BulkAvailabilityTarget.BranchOverride, BranchId: { } bid }
                ? new[] { bid } : null);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<BulkOperationResultDto>("catalog.validation", "Bulk availability details are required.");
        if (ValidateSoldOutMode(request.SoldOutMode) is { } modeError)
            return Fail<BulkOperationResultDto>("catalog.validation", modeError);
        // Shape validation (FluentValidation Stage 4) at the position the former
        // inline checks ran: BulkAvailabilityRequestValidator lifts the target,
        // branch-id and id-list rules (including ValidateBulkIds' empty/cap
        // rules) verbatim, in the same order.
        if (await FirstValidationErrorAsync(_bulkAvailabilityValidator, request, ct) is { } shapeError)
            return Fail<BulkOperationResultDto>("catalog.validation", shapeError);
        var branchTarget = request.Target == BulkAvailabilityTarget.BranchOverride;
        // De-duplicated BEFORE counting/use (the former ValidateBulkIds rule):
        // a duplicated id is one row, not two.
        var ids = request.MenuItemIds.Distinct().ToArray();
        var (menuFailure, menu) = await LoadEditableMenuAsync<BulkOperationResultDto>(scope!, request.MenuId, ct);
        if (menuFailure is not null) return menuFailure;
        var (itemsFailure, items) = await LoadBulkItemsAsync(menu!, ids, ct);
        if (itemsFailure is not null) return itemsFailure;

        var changed = 0;
        var alreadyInState = 0;
        var overallSoldOutUntil = request.Target == BulkAvailabilityTarget.Overall
            ? await SoldOutExpiryAsync(scope!, request.IsAvailable, request.SoldOutMode, branchId: null, ct)
            : null;
        if (!branchTarget)
        {
            foreach (var item in items!)
            {
                var current = GetAvailabilityLeg(item, request.Target);
                if (current == request.IsAvailable
                    && (request.Target != BulkAvailabilityTarget.Overall
                        || item.SoldOutUntilUtc == overallSoldOutUntil))
                { alreadyInState++; continue; }
                SetAvailabilityLeg(item, request.Target, request.IsAvailable);
                if (request.Target == BulkAvailabilityTarget.Overall)
                    item.SoldOutUntilUtc = overallSoldOutUntil;
                Touch(item);
                changed++;
                StageAudit(scope!.Store.StoreId, "catalog.bulk_availability_set", "menu_item", item.Id,
                    AvailabilityReason(request.Target, current, request.IsAvailable));
            }
        }
        else
        {
            var branchId = request.BranchId!.Value;
            var branch = await ResolveOwnBranchAsync(scope!, branchId, ct);
            if (branch is null)
                return Fail<BulkOperationResultDto>("catalog.not_found", "Branch was not found.", 404,
                    new[] { branchId });
            var branchSoldOutUntil = await SoldOutExpiryAsync(
                scope!, request.IsAvailable, request.SoldOutMode, branchId, ct);
            var itemIds = items!.Select(x => x.Id).ToArray();
            var overrides = await _db.BranchItemOverrides
                .Where(x => itemIds.Contains(x.MenuItemId) && x.BranchId == branchId)
                .ToDictionaryAsync(x => x.MenuItemId, ct);
            foreach (var item in items!)
            {
                if (overrides.TryGetValue(item.Id, out var row))
                {
                    if (row.IsAvailable == request.IsAvailable
                        && row.SoldOutUntilUtc == branchSoldOutUntil)
                    { alreadyInState++; continue; }
                    var old = row.IsAvailable;
                    row.IsAvailable = request.IsAvailable;
                    row.SoldOutUntilUtc = branchSoldOutUntil;
                    Touch(row);
                    changed++;
                    StageAudit(scope!.Store.StoreId, "catalog.bulk_availability_set",
                        "branch_item_override", row.Id,
                        $"bulk:branch_override;old:{FormatBool(old)};new:{FormatBool(request.IsAvailable)}");
                }
                else
                {
                    // Upsert (the SetBranchOverrideAsync path): creating the
                    // row with Price = null is correct — null price = fall
                    // through; the availability leg is independent
                    // (D-076 decisions 3/4).
                    var created = new CatalogBranchItemOverride
                    {
                        Id = Guid.NewGuid(), MenuItemId = item.Id, BranchId = branchId,
                        Price = null, IsAvailable = request.IsAvailable,
                        SoldOutUntilUtc = branchSoldOutUntil,
                        CreatedAtUtc = UtcNow, CreatedBy = ActorId
                    };
                    _db.BranchItemOverrides.Add(created);
                    changed++;
                    StageAudit(scope!.Store.StoreId, "catalog.bulk_availability_set",
                        "branch_item_override", created.Id,
                        $"bulk:branch_override;old:none;new:{FormatBool(request.IsAvailable)}");
                }
            }
        }

        if (changed > 0)
        {
            TouchMenu(menu!);
            var branchForActivity = branchTarget && request.BranchId is { } activityBranchId
                ? await ResolveOwnBranchAsync(scope!, activityBranchId, ct)
                : null;
            await StageActivityAsync(scope!, "sold",
                request.IsAvailable
                    ? $"{changed} foods selling again"
                    : request.SoldOutMode == CatalogSoldOutModes.Today
                        && request.Target != BulkAvailabilityTarget.DineIn
                        && request.Target != BulkAvailabilityTarget.Takeaway
                        && request.Target != BulkAvailabilityTarget.WhatsAppOrdering
                        && request.Target != BulkAvailabilityTarget.Delivery
                        ? $"{changed} foods sold out today"
                        : $"{changed} foods sold out",
                branchForActivity is null ? "Changed together" : $"At {branchForActivity.Name}, changed together",
                // Truthful live leg: only the branch-override target is
                // auto-live; overall/channel legs are draft placements
                // customers see only after the next publish.
                null, null, isLive: branchTarget, risk: changed >= LargeBulkRiskCount,
                branchId: branchForActivity?.BranchId, branchName: branchForActivity?.Name,
                targetKind: "foods", targetQuery: null, ct, batchCount: changed);
            if (await TrySaveAsync<BulkOperationResultDto>(ct) is { } conflict) return conflict;
        }
        return CatalogResult<BulkOperationResultDto>.Success(new BulkOperationResultDto(
            ids.Length, changed, alreadyInState, Array.Empty<BulkPriceChangeDto>()));
    }

    private static bool GetAvailabilityLeg(CatalogMenuItem item, BulkAvailabilityTarget target) => target switch
    {
        BulkAvailabilityTarget.Overall => item.IsAvailable,
        BulkAvailabilityTarget.DineIn => item.DineIn,
        BulkAvailabilityTarget.Takeaway => item.Takeaway,
        BulkAvailabilityTarget.WhatsAppOrdering => item.WhatsAppOrdering,
        BulkAvailabilityTarget.Delivery => item.Delivery,
        _ => throw new ArgumentOutOfRangeException(nameof(target))
    };

    private static void SetAvailabilityLeg(CatalogMenuItem item, BulkAvailabilityTarget target, bool value)
    {
        switch (target)
        {
            case BulkAvailabilityTarget.Overall: item.IsAvailable = value; break;
            case BulkAvailabilityTarget.DineIn: item.DineIn = value; break;
            case BulkAvailabilityTarget.Takeaway: item.Takeaway = value; break;
            case BulkAvailabilityTarget.WhatsAppOrdering: item.WhatsAppOrdering = value; break;
            case BulkAvailabilityTarget.Delivery: item.Delivery = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(target));
        }
    }

    private static string AvailabilityReason(BulkAvailabilityTarget target, bool oldValue, bool newValue)
        => target == BulkAvailabilityTarget.Overall
            ? $"bulk:overall;old:{FormatBool(oldValue)};new:{FormatBool(newValue)}"
            : $"bulk:channel:{target};old:{FormatBool(oldValue)};new:{FormatBool(newValue)}";

    // ---------------------------------------------------------------------------
    // Bulk prices
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<BulkOperationResultDto>> BulkAdjustPricesAsync(
        BulkPriceRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<BulkOperationResultDto>(
            CatalogPermissionNames.Manage, fresh: true, ct,
            branchIds: request is { Target: BulkPriceTarget.BranchOverridePrice, BranchId: { } bid }
                ? new[] { bid } : null);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<BulkOperationResultDto>("catalog.validation", "Bulk price details are required.");
        // Shape validation (FluentValidation Stage 4) at the position the former
        // inline checks ran: BulkPriceRequestValidator lifts the target/mode,
        // branch-id, percent-range and id-list rules (including ValidateBulkIds'
        // empty/cap rules) verbatim, in the same order.
        if (await FirstValidationErrorAsync(_bulkPriceValidator, request, ct) is { } shapeError)
            return Fail<BulkOperationResultDto>("catalog.validation", shapeError);
        var branchTarget = request.Target == BulkPriceTarget.BranchOverridePrice;
        // De-duplicated BEFORE counting/use (the former ValidateBulkIds rule).
        var ids = request.MenuItemIds.Distinct().ToArray();
        var (menuFailure, menu) = await LoadEditableMenuAsync<BulkOperationResultDto>(scope!, request.MenuId, ct);
        if (menuFailure is not null) return menuFailure;
        var (itemsFailure, items) = await LoadBulkItemsAsync(menu!, ids, ct);
        if (itemsFailure is not null) return itemsFailure;

        var changes = new List<BulkPriceChangeDto>();
        var changed = 0;
        var alreadyInState = 0;
        int requested;
        var touchedMenuIds = new HashSet<Guid>();

        void TouchMenuOnce(CatalogMenu target)
        {
            if (touchedMenuIds.Add(target.Id)) TouchMenu(target);
        }

        switch (request.Target)
        {
            case BulkPriceTarget.MenuItemPrice:
            {
                requested = ids.Length;
                // Compute + validate the WHOLE batch before mutating any row.
                var planned = new List<(CatalogMenuItem Item, decimal? Old, decimal New)>();
                foreach (var item in items!)
                {
                    if (TryComputeBulkPrice(item.Price, request, out var newPrice) is { } error)
                        return Fail<BulkOperationResultDto>("catalog.validation", error, 400, new[] { item.Id });
                    if (newPrice == item.Price) { alreadyInState++; continue; }
                    planned.Add((item, item.Price, newPrice));
                }
                foreach (var (item, old, newPrice) in planned)
                {
                    item.Price = newPrice;
                    Touch(item);
                    changed++;
                    StageAudit(scope!.Store.StoreId, "catalog.bulk_price_changed", "menu_item", item.Id,
                        PriceReason(request, old, newPrice));
                    changes.Add(new BulkPriceChangeDto(item.Id, old, newPrice));
                }
                if (changed > 0) TouchMenuOnce(menu!);
                break;
            }

            case BulkPriceTarget.ProductBasePrice:
            {
                // The selection handle is the item; the mutation target is
                // the DISTINCT product behind it (D-132): Requested reports
                // distinct affected products.
                var productIds = items!.Select(x => x.ProductId).Distinct().ToArray();
                requested = productIds.Length;
                var products = await _db.Products
                    .Where(x => productIds.Contains(x.Id) && x.StoreId == scope!.Store.StoreId)
                    .ToDictionaryAsync(x => x.Id, ct);
                if (products.Count != productIds.Length)
                {
                    var missing = items!.Where(x => !products.ContainsKey(x.ProductId))
                        .Select(x => x.Id).Distinct().ToArray();
                    return Fail<BulkOperationResultDto>("catalog.not_found", "Product was not found.", 404, missing);
                }
                var orderedProducts = items!.Select(x => products[x.ProductId]).DistinctBy(x => x.Id).ToArray();
                var planned = new List<(CatalogProduct Product, decimal? Old, decimal New)>();
                foreach (var product in orderedProducts)
                {
                    if (TryComputeBulkPrice(product.BasePrice, request, out var newPrice) is { } error)
                    {
                        var blame = items!.Where(x => x.ProductId == product.Id).Select(x => x.Id).ToArray();
                        return Fail<BulkOperationResultDto>("catalog.validation", error, 400, blame);
                    }
                    if (newPrice == product.BasePrice) { alreadyInState++; continue; }
                    planned.Add((product, product.BasePrice, newPrice));
                }
                if (planned.Count > 0)
                {
                    // Batched bump (D-132 §7 discipline): ONE placement query
                    // and ONE menu load for every planned product — the
                    // per-product BumpMenusContainingProductAsync loop would
                    // be two queries per product. The per-product count of
                    // OTHER menus bumped rides the same placement load, so
                    // the cross-menu effect is reported, not hidden.
                    var plannedIds = planned.Select(x => x.Product.Id).ToArray();
                    var placements = await _db.MenuItems.AsNoTracking()
                        .Where(x => plannedIds.Contains(x.ProductId))
                        .Select(x => new { x.ProductId, x.MenuId })
                        .ToListAsync(ct);
                    var menuIds = placements.Select(x => x.MenuId).Distinct().ToArray();
                    var menus = await _db.Menus.Where(x => menuIds.Contains(x.Id)).ToListAsync(ct);
                    foreach (var affected in menus) TouchMenuOnce(affected);
                    foreach (var (product, old, newPrice) in planned)
                    {
                        var otherMenus = placements.Where(x => x.ProductId == product.Id)
                            .Select(x => x.MenuId).Distinct().Count(id => id != menu!.Id);
                        product.BasePrice = newPrice;
                        Touch(product);
                        changed++;
                        StageAudit(scope!.Store.StoreId, "catalog.bulk_price_changed", "product", product.Id,
                            PriceReason(request, old, newPrice));
                        changes.Add(new BulkPriceChangeDto(product.Id, old, newPrice, otherMenus));
                    }
                }
                break;
            }

            case BulkPriceTarget.BranchOverridePrice:
            {
                requested = ids.Length;
                var branchId = request.BranchId!.Value;
                if (await ResolveOwnBranchAsync(scope!, branchId, ct) is null)
                    return Fail<BulkOperationResultDto>("catalog.not_found", "Branch was not found.", 404,
                        new[] { branchId });
                var itemIds = items!.Select(x => x.Id).ToArray();
                // B6: the SetBranchOverrideAsync rule in bulk form — a sized
                // item charges its variant price at every branch, so a bulk
                // branch-price edit naming one fails the whole batch (the
                // all-or-nothing discipline) naming the sized placements.
                var bulkProductIds = items!.Select(x => x.ProductId).Distinct().ToArray();
                var sizedProductIds = await _db.ProductVariants.AsNoTracking()
                    .Where(x => bulkProductIds.Contains(x.ProductId) && x.IsActive)
                    .Select(x => x.ProductId).Distinct().ToListAsync(ct);
                if (sizedProductIds.Count > 0)
                    return Fail<BulkOperationResultDto>("catalog.validation",
                        "A branch price cannot be set for items with sizes: each size keeps its own price at every branch.",
                        400, items!.Where(x => sizedProductIds.Contains(x.ProductId)).Select(x => x.Id).ToArray());
                var overrides = await _db.BranchItemOverrides
                    .Where(x => itemIds.Contains(x.MenuItemId) && x.BranchId == branchId)
                    .ToDictionaryAsync(x => x.MenuItemId, ct);
                var planned = new List<(CatalogMenuItem Item, CatalogBranchItemOverride? Row, decimal? Old, decimal New)>();
                foreach (var item in items!)
                {
                    var row = overrides.GetValueOrDefault(item.Id);
                    if (TryComputeBulkPrice(row?.Price, request, out var newPrice) is { } error)
                        return Fail<BulkOperationResultDto>("catalog.validation", error, 400, new[] { item.Id });
                    if (row is not null && newPrice == row.Price) { alreadyInState++; continue; }
                    planned.Add((item, row, row?.Price, newPrice));
                }
                foreach (var (item, row, old, newPrice) in planned)
                {
                    var target = row;
                    if (target is null)
                    {
                        target = new CatalogBranchItemOverride
                        {
                            Id = Guid.NewGuid(), MenuItemId = item.Id, BranchId = branchId,
                            CreatedAtUtc = UtcNow, CreatedBy = ActorId
                        };
                        _db.BranchItemOverrides.Add(target);
                    }
                    else Touch(target);
                    target.Price = newPrice;
                    changed++;
                    StageAudit(scope!.Store.StoreId, "catalog.bulk_price_changed",
                        "branch_item_override", target.Id, PriceReason(request, old, newPrice));
                    changes.Add(new BulkPriceChangeDto(item.Id, old, newPrice));
                }
                if (changed > 0) TouchMenuOnce(menu!);
                break;
            }

            default:
                return Fail<BulkOperationResultDto>("catalog.validation", "The bulk price target is not recognized.");
        }

        if (changed > 0)
        {
            var branchForActivity = request.Target == BulkPriceTarget.BranchOverridePrice
                && request.BranchId is { } activityBranchId
                    ? await ResolveOwnBranchAsync(scope!, activityBranchId, ct)
                    : null;
            await StageActivityAsync(scope!, "prices",
                $"{changed} prices changed together",
                branchForActivity is null
                    ? "Shared menu prices, changed together"
                    : $"At {branchForActivity.Name}, changed together",
                null, null, isLive: branchForActivity is not null,
                risk: changed >= LargeBulkRiskCount
                    || changes.Any(c => PriceRisk(c.OldPrice, c.NewPrice)),
                branchId: branchForActivity?.BranchId, branchName: branchForActivity?.Name,
                targetKind: "prices", targetQuery: null, ct, batchCount: changed);
            if (await TrySaveAsync<BulkOperationResultDto>(ct) is { } conflict) return conflict;
        }
        return CatalogResult<BulkOperationResultDto>.Success(new BulkOperationResultDto(
            requested, changed, alreadyInState, changes));
    }

    /// <summary>
    /// Computes one bulk price, or returns the validation error that fails
    /// the WHOLE batch. A delta against a null leg is an error, never a
    /// skip and never an invented base (inventing one would silently
    /// change which fallback leg prices the item); SetFixed on a null leg
    /// is allowed — it CREATES that leg's price, the explicit intent of
    /// "set". Percent results are COMPUTED values, not entered ones, so
    /// they round to 2 dp AwayFromZero (the Orders money-composition
    /// precedent) and must then pass the D-100 standard exactly like an
    /// entered value — out-of-range fails the batch.
    /// </summary>
    private static string? TryComputeBulkPrice(decimal? oldPrice, BulkPriceRequest request, out decimal newPrice)
    {
        newPrice = 0m;
        switch (request.Mode)
        {
            case BulkPriceMode.SetFixed:
                newPrice = request.Value;
                break;
            case BulkPriceMode.FixedDelta:
                if (oldPrice is null)
                    return "A price delta cannot be applied where the target price leg is empty; set a fixed price instead.";
                newPrice = oldPrice.Value + request.Value;
                break;
            case BulkPriceMode.PercentDelta:
                if (oldPrice is null)
                    return "A price delta cannot be applied where the target price leg is empty; set a fixed price instead.";
                newPrice = decimal.Round(oldPrice.Value * (1m + request.Value / 100m), 2,
                    MidpointRounding.AwayFromZero);
                break;
            default:
                return "The bulk price mode is not recognized.";
        }
        return ValidateMoney(newPrice, "price");
    }

    private static string PriceReason(BulkPriceRequest request, decimal? oldPrice, decimal newPrice)
    {
        var (token, value) = request.Mode switch
        {
            BulkPriceMode.PercentDelta => ("percent", FormatSigned(request.Value)),
            BulkPriceMode.FixedDelta => ("fixed", FormatSigned(request.Value)),
            _ => ("set", FormatMoney(request.Value))
        };
        var old = oldPrice is { } o ? FormatMoney(o) : "null";
        return $"bulk:{token}:{value};old:{old};new:{FormatMoney(newPrice)}";
    }

    // ---------------------------------------------------------------------------
    // Shared batch plumbing
    // ---------------------------------------------------------------------------

    /// <summary>The bulk failure shape that names the offending ids (ids
    /// only — foreign ≡ missing, reported identically): the ids ride the
    /// failure into the problem's extension data at the endpoint.</summary>
    private static CatalogResult<T> Fail<T>(string code, string message, int status, IReadOnlyList<Guid> offendingIds)
        => CatalogResult<T>.Fail(code, message, status, offendingIds);

    // The former ValidateBulkIds helper (empty-list and de-duplicated-cap
    // rules) was removed in FluentValidation Stage 4: BulkAvailabilityRequestValidator
    // and BulkPriceRequestValidator lift those rules verbatim, and both
    // operations de-duplicate the validated list before use.

    /// <summary>Loads the batch's placements of the menu in ONE query. Any
    /// id that does not resolve — foreign and missing are indistinguishable
    /// — fails the whole batch with the single catalog.not_found, the
    /// offending ids named (ids only).</summary>
    private async Task<(CatalogResult<BulkOperationResultDto>? Failure, CatalogMenuItem[]? Items)>
        LoadBulkItemsAsync(CatalogMenu menu, Guid[] ids, CancellationToken ct)
    {
        var rows = await _db.MenuItems.Where(x => x.MenuId == menu.Id && ids.Contains(x.Id)).ToListAsync(ct);
        if (rows.Count != ids.Length)
        {
            var found = rows.Select(x => x.Id).ToHashSet();
            var missing = ids.Where(id => !found.Contains(id)).ToArray();
            return (Fail<BulkOperationResultDto>("catalog.not_found",
                "One or more menu items were not found.", 404, missing), null);
        }
        var byId = rows.ToDictionary(x => x.Id);
        return (null, ids.Select(id => byId[id]).ToArray());
    }

    private static string FormatMoney(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string FormatSigned(decimal value) => value.ToString("+0.00;-0.00", CultureInfo.InvariantCulture);

    private static string FormatBool(bool value) => value ? "true" : "false";
}
