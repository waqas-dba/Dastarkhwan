using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — branch item overrides (Phase 3, CAT-08). A branch override is
/// the FIRST price fallback and a separate availability leg (D-076 decisions 3
/// and 4): a null Price means "no price override", never "unavailable", and
/// IsAvailable says nothing about price. The branch is validated through Store's
/// IBranchResolver contract — Catalog never reads Store's tables — and a branch
/// that does not belong to the caller's tenant and store answers exactly like a
/// missing one (catalog.not_found). Every mutation bumps the menu's draft
/// revision: an override changes what the next publish produces for that branch.
/// </summary>
public sealed partial class CatalogService
{
    public async Task<CatalogResult<IReadOnlyList<CatalogBranchItemOverrideDto>>> ListBranchOverridesAsync(
        Guid menuId, Guid itemId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<IReadOnlyList<CatalogBranchItemOverrideDto>>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null)
            return Fail<IReadOnlyList<CatalogBranchItemOverrideDto>>(
                "catalog.not_found", "Menu was not found.", 404);
        var item = await ItemRowAsync(menu, itemId, ct);
        if (item is null)
            return Fail<IReadOnlyList<CatalogBranchItemOverrideDto>>(
                "catalog.not_found", "Menu item was not found.", 404);
        var rows = await _db.BranchItemOverrides.AsNoTracking()
            .Where(x => x.MenuItemId == item.Id)
            .OrderBy(x => x.BranchId)
            .ToListAsync(ct);
        // D-153: branch-only viewers see only their branches' overrides.
        if (_branchGuard is not null && !IsSystemCall
            && await _branchGuard.AuthorizedBranchIdsAsync(CatalogPermissionNames.View, ct) is { } authorized)
            rows = rows.Where(x => authorized.Contains(x.BranchId)).ToList();
        return CatalogResult<IReadOnlyList<CatalogBranchItemOverrideDto>>.Success(
            rows.Select(ToOverrideDto).ToArray());
    }

    /// <summary>Every branch override on the menu in one read (Branch
    /// Pricing, 2026-12-16) — the per-item list above, menu-wide.</summary>
    public async Task<CatalogResult<IReadOnlyList<CatalogBranchItemOverrideDto>>>
        ListMenuBranchOverridesAsync(Guid menuId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<IReadOnlyList<CatalogBranchItemOverrideDto>>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null)
            return Fail<IReadOnlyList<CatalogBranchItemOverrideDto>>(
                "catalog.not_found", "Menu was not found.", 404);
        var itemIds = await _db.MenuItems.AsNoTracking()
            .Where(x => x.MenuId == menu.Id).Select(x => x.Id).ToListAsync(ct);
        var rows = await _db.BranchItemOverrides.AsNoTracking()
            .Where(x => itemIds.Contains(x.MenuItemId))
            .OrderBy(x => x.MenuItemId).ThenBy(x => x.BranchId)
            .ToListAsync(ct);
        // D-153: branch-only viewers see only their branches' overrides.
        if (_branchGuard is not null && !IsSystemCall
            && await _branchGuard.AuthorizedBranchIdsAsync(CatalogPermissionNames.View, ct) is { } authorized)
            rows = rows.Where(x => authorized.Contains(x.BranchId)).ToList();
        return CatalogResult<IReadOnlyList<CatalogBranchItemOverrideDto>>.Success(
            rows.Select(ToOverrideDto).ToArray());
    }

    public async Task<CatalogResult<CatalogBranchItemOverrideDto>> SetBranchOverrideAsync(
        Guid menuId, Guid itemId, Guid branchId, SetCatalogBranchOverrideRequest request,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogBranchItemOverrideDto>(
            CatalogPermissionNames.Manage, fresh: true, ct, branchIds: new[] { branchId });
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogBranchItemOverrideDto>(
                "catalog.validation", "Branch override details are required.");
        // Shape validation (FluentValidation Stage 4): SetCatalogBranchOverrideRequestValidator
        // delegates to the lifted ValidateMoney helper under the same label.
        if (await FirstValidationErrorAsync(_setOverrideValidator, request, ct) is { } moneyError)
            return Fail<CatalogBranchItemOverrideDto>("catalog.validation", moneyError);
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogBranchItemOverrideDto>(
            scope!, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        var item = await ItemRowAsync(menu!, itemId, ct);
        if (item is null)
            return Fail<CatalogBranchItemOverrideDto>(
                "catalog.not_found", "Menu item was not found.", 404);
        var branch = await ResolveOwnBranchAsync(scope!, branchId, ct);
        if (branch is null)
            return Fail<CatalogBranchItemOverrideDto>(
                "catalog.not_found", "Branch was not found.", 404);
        if (ValidateSoldOutMode(request.SoldOutMode) is { } modeError)
            return Fail<CatalogBranchItemOverrideDto>("catalog.validation", modeError);
        var soldOutUntil = await SoldOutExpiryAsync(
            scope!, request.IsAvailable, request.SoldOutMode, branchId, ct);
        // B6/Q-09: a branch override carries ONE price, but a sized item
        // charges the chosen size's price — the store size price, or that
        // size's branch price (CatalogBranchVariantOverride) where set. An
        // item-level override price leg could only display a price
        // checkout never charges, so it is refused for sized items with
        // the size-price path named; the availability leg (Price null)
        // stays available.
        if (request.Price is not null
            && await _db.ProductVariants.AnyAsync(
                x => x.ProductId == item.ProductId && x.IsActive, ct))
            return Fail<CatalogBranchItemOverrideDto>(
                "catalog.validation",
                "A single branch price cannot be set for an item with sizes: set each size's price at this branch instead. You can still set whether this branch sells it.");

        var row = await _db.BranchItemOverrides.FirstOrDefaultAsync(
            x => x.MenuItemId == item.Id && x.BranchId == branchId, ct);
        // SEC-05: a supplied stamp must match the row being replaced; a
        // stamp supplied for a row that no longer exists is stale too.
        if (request.ConcurrencyStamp is { } suppliedStamp
            && (row is null || suppliedStamp != row.ConcurrencyStamp))
            return ConcurrencyConflict<CatalogBranchItemOverrideDto>();
        // BE-15: identical replace — no revision bump, no audit.
        if (row is not null && row.Price == request.Price && row.IsAvailable == request.IsAvailable
            && row.SoldOutUntilUtc == soldOutUntil)
            return CatalogResult<CatalogBranchItemOverrideDto>.Success(ToOverrideDto(row));
        var priceChanged = row is null ? request.Price is not null : row.Price != request.Price;
        // Audit vocabulary predates activity: a first set is
        // branch_override_set even when it carries a price; only a
        // replace that moves an existing override price is
        // branch_override_price_changed.
        var auditPriceChanged = row is not null && row.Price != request.Price;
        var soldChanged = row is null
            ? !request.IsAvailable
            : row.IsAvailable != request.IsAvailable || row.SoldOutUntilUtc != soldOutUntil;
        var oldOverridePrice = row?.Price;
        var wasAvailable = row?.IsAvailable ?? true;
        var isNew = row is null;
        if (isNew)
        {
            row = new CatalogBranchItemOverride
            {
                Id = Guid.NewGuid(), MenuItemId = item.Id, BranchId = branchId,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.BranchItemOverrides.Add(row);
        }
        row!.Price = request.Price;
        row.IsAvailable = request.IsAvailable;
        row.SoldOutUntilUtc = soldOutUntil;
        // A freshly created row has never been updated: UpdatedAtUtc stays null
        // until the first replace (the variant/group/modifier creation posture).
        if (!isNew) Touch(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId,
            auditPriceChanged ? "catalog.branch_override_price_changed" : "catalog.branch_override_set",
            "branch_item_override", row.Id,
            auditPriceChanged
                ? $"price {FormatNullableMoney(oldOverridePrice)} -> {FormatNullableMoney(request.Price)}"
                : null);
        if (priceChanged || soldChanged)
        {
            var product = await ProductRowAsync(scope!, item.ProductId, ct);
            var productName = product?.Name ?? "Food";
            if (priceChanged)
                await StageActivityAsync(scope!, "prices",
                    $"{productName} price at {branch!.Name} changed",
                    request.Price is null
                        ? "Back to the menu price at this branch"
                        : "Different price at this branch",
                    Rs(oldOverridePrice ?? item.Price ?? product?.BasePrice),
                    Rs(request.Price), isLive: true,
                    // Risk is judged against the price customers paid
                    // at this branch before: the old override, else
                    // the menu price it replaces.
                    risk: PriceRisk(
                        oldOverridePrice ?? item.Price ?? product?.BasePrice,
                        request.Price),
                    branchId: branchId, branchName: branch.Name,
                    targetKind: "prices", targetQuery: productName, ct);
            if (soldChanged)
                await StageActivityAsync(scope!, "sold",
                    request.IsAvailable
                        ? $"{productName} sold here again at {branch!.Name}"
                        : soldOutUntil is not null
                            ? $"{productName} sold out today at {branch!.Name}"
                            : $"{productName} not sold here at {branch!.Name}",
                    soldOutUntil is not null && !request.IsAvailable
                        ? "Back tomorrow morning by itself" : "Other branches unchanged",
                    wasAvailable ? "Sold here" : "Not sold here",
                    request.IsAvailable ? "Sold here"
                        : soldOutUntil is not null ? "Sold out today" : "Not sold here",
                    isLive: true, risk: false,
                    branchId: branchId, branchName: branch.Name,
                    targetKind: "prices", targetQuery: productName, ct);
        }
        try
        {
            if (await TrySaveAsync<CatalogBranchItemOverrideDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent set won the (MenuItemId, BranchId) unique index; the
            // caller's intent is an upsert, so answer with the winning row.
            _db.ChangeTracker.Clear();
            var winner = await _db.BranchItemOverrides.AsNoTracking().SingleAsync(
                x => x.MenuItemId == item.Id && x.BranchId == branchId, ct);
            return CatalogResult<CatalogBranchItemOverrideDto>.Success(ToOverrideDto(winner));
        }
        return CatalogResult<CatalogBranchItemOverrideDto>.Success(ToOverrideDto(row));
    }

    public async Task<CatalogResult<bool>> ClearBranchOverrideAsync(
        Guid menuId, Guid itemId, Guid branchId, Guid? concurrencyStamp = null, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct, branchIds: new[] { branchId });
        if (failure is not null) return failure;
        var (menuFailure, menu) = await LoadEditableMenuAsync<bool>(scope!, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        var item = await ItemRowAsync(menu!, itemId, ct);
        if (item is null)
            return Fail<bool>("catalog.not_found", "Menu item was not found.", 404);
        var branch = await ResolveOwnBranchAsync(scope!, branchId, ct);
        if (branch is null)
            return Fail<bool>("catalog.not_found", "Branch was not found.", 404);

        var row = await _db.BranchItemOverrides.FirstOrDefaultAsync(
            x => x.MenuItemId == item.Id && x.BranchId == branchId, ct);
        if (row is not null && CheckStamp<bool>(concurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;
        // Clearing an override that does not exist is an idempotent no-op: the
        // branch already falls through to the item and product prices.
        if (row is null) return CatalogResult<bool>.Success(false);
        var clearedPrice = row.Price;
        var clearedAvailable = row.IsAvailable;
        _db.BranchItemOverrides.Remove(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId, "catalog.branch_override_cleared",
            "branch_item_override", row.Id, null);
        {
            var productName = (await ProductRowAsync(scope!, item.ProductId, ct))?.Name ?? "Food";
            await StageActivityAsync(scope!,
                clearedPrice is not null ? "prices" : "sold",
                $"{productName} back to menu price at {branch.Name}",
                clearedAvailable ? "Branch difference removed" : "Branch difference removed — sold here again",
                Rs(clearedPrice), "Menu price", isLive: true, risk: false,
                branchId: branchId, branchName: branch.Name,
                targetKind: "prices", targetQuery: productName, ct);
        }
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    // ---------------------------------------------------------------------------
    // Menu branch assignment (CAT-10)
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogMenuDto>> SetMenuBranchesAsync(
        Guid menuId, SetCatalogMenuBranchesRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDto>(
            CatalogPermissionNames.Manage, fresh: true, ct,
            branchIds: request?.BranchIds?.ToArray() ?? Array.Empty<Guid>());
        if (failure is not null) return failure;
        // Shape validation (FluentValidation Stage 4) at the position the former
        // null guard ran: SetCatalogMenuBranchesRequestValidator lifts it
        // verbatim (a null request answers the same message here first).
        if (request is null)
            return Fail<CatalogMenuDto>("catalog.validation", "The branch assignment is required.");
        if (await FirstValidationErrorAsync(_setMenuBranchesValidator, request, ct) is { } branchError)
            return Fail<CatalogMenuDto>("catalog.validation", branchError);
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogMenuDto>(scope!, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        if (CheckStamp<CatalogMenuDto>(request.ConcurrencyStamp, menu!.ConcurrencyStamp) is { } stale)
            return stale;

        // Every named branch must belong to the caller's own store; one foreign
        // or unknown id fails the whole replace with the generic not-found —
        // the assignment is never partially applied.
        var branchIds = request.BranchIds.Distinct().ToArray();
        foreach (var branchId in branchIds)
            if (await ResolveOwnBranchAsync(scope!, branchId, ct) is null)
                return Fail<CatalogMenuDto>("catalog.not_found", "Branch was not found.", 404);

        var existing = await _db.MenuBranches.Where(x => x.MenuId == menu!.Id).ToListAsync(ct);
        // D-153: removing another branch's assignment needs manage there too.
        if (_branchGuard is not null && !IsSystemCall)
        {
            foreach (var existingBranchId in existing.Select(x => x.BranchId).Distinct())
            {
                if (!await _branchGuard.HasPermissionForBranchAsync(
                        existingBranchId, CatalogPermissionNames.Manage, fresh: true, ct))
                    return Fail<CatalogMenuDto>(ForbiddenCode, ForbiddenMessage, 403);
            }
        }
        // BE-15: the identical assignment set is a no-op — no revision bump,
        // no audit, no row churn.
        if (existing.Select(x => x.BranchId).ToHashSet().SetEquals(branchIds))
            return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(menu, ct));
        _db.MenuBranches.RemoveRange(existing);
        foreach (var branchId in branchIds)
            _db.MenuBranches.Add(new CatalogMenuBranch
            {
                Id = Guid.NewGuid(), MenuId = menu!.Id, BranchId = branchId,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            });
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId, "catalog.menu_branches_set", "menu", menu!.Id, null);
        if (await TrySaveAsync<CatalogMenuDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(menu, ct));
    }


    // ---------------------------------------------------------------------------
    // Branch size prices (Q-09): one branch's different absolute price for
    // one size. The branch choice-price pattern applied to variants: the
    // row replaces the size's store price at that branch only, frozen at
    // publish; clearing returns the size to the one store price.
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<IReadOnlyList<CatalogBranchVariantOverrideDto>>>
        ListBranchVariantOverridesAsync(Guid branchId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<IReadOnlyList<CatalogBranchVariantOverrideDto>>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        if (await ResolveOwnBranchAsync(scope!, branchId, ct) is null)
            return Fail<IReadOnlyList<CatalogBranchVariantOverrideDto>>(
                "catalog.not_found", "Branch was not found.", 404);
        // D-153: a branch-only viewer reads only their branch's prices.
        if (_branchGuard is not null && !IsSystemCall
            && !await _branchGuard.HasPermissionForBranchAsync(
                branchId, CatalogPermissionNames.View, fresh: false, ct))
            return Fail<IReadOnlyList<CatalogBranchVariantOverrideDto>>(
                ForbiddenCode, ForbiddenMessage, 403);
        var rows = await _db.BranchVariantOverrides.AsNoTracking()
            .Where(x => x.BranchId == branchId
                && x.Variant.Product.StoreId == scope!.Store.StoreId)
            .Include(x => x.Variant)
            .OrderBy(x => x.Variant.ProductId).ThenBy(x => x.Variant.DisplayOrder)
            .ThenBy(x => x.VariantId)
            .ToListAsync(ct);
        return CatalogResult<IReadOnlyList<CatalogBranchVariantOverrideDto>>.Success(
            rows.Select(row => ToBranchVariantOverrideDto(row)).ToArray());
    }

    public async Task<CatalogResult<CatalogBranchVariantOverrideDto>> SetBranchVariantPriceAsync(
        Guid branchId, Guid variantId, SetCatalogBranchVariantPriceRequest request,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogBranchVariantOverrideDto>(
            CatalogPermissionNames.Manage, fresh: true, ct, branchIds: new[] { branchId });
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogBranchVariantOverrideDto>(
                "catalog.validation", "Branch size price details are required.");
        if (ValidateMoney(request.Price, "price") is { } moneyError)
            return Fail<CatalogBranchVariantOverrideDto>("catalog.validation", moneyError);
        var branch = await ResolveOwnBranchAsync(scope!, branchId, ct);
        if (branch is null)
            return Fail<CatalogBranchVariantOverrideDto>(
                "catalog.not_found", "Branch was not found.", 404);
        var variant = await _db.ProductVariants
            .Include(x => x.Product)
            .FirstOrDefaultAsync(x => x.Id == variantId
                && x.Product.StoreId == scope!.Store.StoreId, ct);
        if (variant is null)
            return Fail<CatalogBranchVariantOverrideDto>(
                "catalog.not_found", "Size was not found.", 404);

        var row = await _db.BranchVariantOverrides.FirstOrDefaultAsync(
            x => x.VariantId == variantId && x.BranchId == branchId, ct);
        if (request.ConcurrencyStamp is { } suppliedStamp
            && (row is null || suppliedStamp != row.ConcurrencyStamp))
            return ConcurrencyConflict<CatalogBranchVariantOverrideDto>();
        // BE-15: identical replace — no revision bump, no audit.
        if (row is not null && row.Price == request.Price)
            return CatalogResult<CatalogBranchVariantOverrideDto>.Success(
                ToBranchVariantOverrideDto(row, variant.ProductId));
        var priceChanged = row is not null;
        var oldPrice = row?.Price;
        var isNew = row is null;
        if (isNew)
        {
            row = new CatalogBranchVariantOverride
            {
                Id = Guid.NewGuid(), VariantId = variantId, BranchId = branchId,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.BranchVariantOverrides.Add(row);
        }
        row!.Price = request.Price;
        if (!isNew) Touch(row);
        await BumpMenusContainingProductsAsync(new[] { variant.ProductId }, ct);
        StageAudit(scope!.Store.StoreId,
            priceChanged ? "catalog.branch_variant_price_changed" : "catalog.branch_variant_price_set",
            "branch_variant_override", row.Id,
            priceChanged
                ? $"price {FormatNullableMoney(oldPrice)} -> {FormatMoney(request.Price)}"
                : null);
        await StageActivityAsync(scope!, "prices",
            $"{variant.Product.Name} ({variant.Name}) price at {branch!.Name} changed",
            "Different size price at this branch",
            Rs(oldPrice ?? variant.Price), Rs(request.Price), isLive: true,
            risk: PriceRisk(oldPrice ?? variant.Price, request.Price),
            branchId: branchId, branchName: branch.Name,
            targetKind: "prices", targetQuery: variant.Product.Name, ct);
        try
        {
            if (await TrySaveAsync<CatalogBranchVariantOverrideDto>(ct) is { } conflict)
                return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent set won the (VariantId, BranchId) unique index;
            // the caller's intent is an upsert, so answer with the winning row.
            _db.ChangeTracker.Clear();
            var winner = await _db.BranchVariantOverrides.AsNoTracking()
                .Include(x => x.Variant)
                .SingleAsync(x => x.VariantId == variantId && x.BranchId == branchId, ct);
            return CatalogResult<CatalogBranchVariantOverrideDto>.Success(
                ToBranchVariantOverrideDto(winner));
        }
        return CatalogResult<CatalogBranchVariantOverrideDto>.Success(
            ToBranchVariantOverrideDto(row, variant.ProductId));
    }

    public async Task<CatalogResult<bool>> ClearBranchVariantPriceAsync(
        Guid branchId, Guid variantId, Guid? concurrencyStamp = null,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct, branchIds: new[] { branchId });
        if (failure is not null) return failure;
        var branch = await ResolveOwnBranchAsync(scope!, branchId, ct);
        if (branch is null)
            return Fail<bool>("catalog.not_found", "Branch was not found.", 404);
        var variant = await _db.ProductVariants
            .Include(x => x.Product)
            .FirstOrDefaultAsync(x => x.Id == variantId
                && x.Product.StoreId == scope!.Store.StoreId, ct);
        if (variant is null)
            return Fail<bool>("catalog.not_found", "Size was not found.", 404);

        var row = await _db.BranchVariantOverrides.FirstOrDefaultAsync(
            x => x.VariantId == variantId && x.BranchId == branchId, ct);
        if (row is not null && CheckStamp<bool>(concurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;
        // Clearing a price that does not exist is an idempotent no-op: the
        // size already charges the one store price at this branch.
        if (row is null) return CatalogResult<bool>.Success(false);
        var clearedVariantPrice = row.Price;
        _db.BranchVariantOverrides.Remove(row);
        await BumpMenusContainingProductsAsync(new[] { variant.ProductId }, ct);
        StageAudit(scope!.Store.StoreId, "catalog.branch_variant_price_cleared",
            "branch_variant_override", row.Id, null);
        await StageActivityAsync(scope!, "prices",
            $"{variant.Product.Name} ({variant.Name}) back to menu price at {branch!.Name}",
            "Branch size difference removed",
            Rs(clearedVariantPrice), Rs(variant.Price), isLive: true, risk: false,
            branchId: branchId, branchName: branch.Name,
            targetKind: "prices", targetQuery: variant.Product.Name, ct);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    private void Touch(CatalogBranchVariantOverride row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private static CatalogBranchVariantOverrideDto ToBranchVariantOverrideDto(
        CatalogBranchVariantOverride row, Guid? productId = null) => new(
        row.Id, row.VariantId, productId ?? row.Variant.ProductId, row.BranchId,
        row.Price, row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp);

    /// <summary>
    /// Resolves a branch through Store's resolver contract and confirms it belongs
    /// to the caller's own store. A missing resolver, a missing branch, a branch
    /// of another tenant and a branch of another store are indistinguishable:
    /// all answer null, and the caller answers catalog.not_found.
    /// </summary>
    private async Task<CoreKit.Store.Contracts.StoreBranchSummary?> ResolveOwnBranchAsync(
        Scope scope, Guid branchId, CancellationToken ct)
    {
        if (_branches is null) return null;
        var branch = await _branches.GetBranchAsync(scope.TenantId, branchId, ct);
        return branch is not null && branch.StoreId == scope.Store.StoreId ? branch : null;
    }

    private void Touch(CatalogBranchItemOverride row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private static CatalogBranchItemOverrideDto ToOverrideDto(CatalogBranchItemOverride row) => new(
        row.Id, row.MenuItemId, row.BranchId, row.Price, row.IsAvailable,
        row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp, row.SoldOutUntilUtc);
}
