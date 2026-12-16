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
        if (await ResolveOwnBranchAsync(scope!, branchId, ct) is null)
            return Fail<CatalogBranchItemOverrideDto>(
                "catalog.not_found", "Branch was not found.", 404);
        // B6: a branch override carries ONE price, but a sized item charges
        // the chosen variant's absolute price at every branch — an override
        // price leg could only display a price checkout never charges. The
        // data model has no per-variant branch price, so the price leg is
        // refused for sized items with the reason named; the availability
        // leg (Price null) stays available, exactly as the menu editor
        // already presents it.
        if (request.Price is not null
            && await _db.ProductVariants.AnyAsync(
                x => x.ProductId == item.ProductId && x.IsActive, ct))
            return Fail<CatalogBranchItemOverrideDto>(
                "catalog.validation",
                "A branch price cannot be set for an item with sizes: each size keeps its own price at every branch. You can still set whether this branch sells it.");

        var row = await _db.BranchItemOverrides.FirstOrDefaultAsync(
            x => x.MenuItemId == item.Id && x.BranchId == branchId, ct);
        // SEC-05: a supplied stamp must match the row being replaced; a
        // stamp supplied for a row that no longer exists is stale too.
        if (request.ConcurrencyStamp is { } suppliedStamp
            && (row is null || suppliedStamp != row.ConcurrencyStamp))
            return ConcurrencyConflict<CatalogBranchItemOverrideDto>();
        // BE-15: identical replace — no revision bump, no audit.
        if (row is not null && row.Price == request.Price && row.IsAvailable == request.IsAvailable)
            return CatalogResult<CatalogBranchItemOverrideDto>.Success(ToOverrideDto(row));
        var priceChanged = row is not null && row.Price != request.Price;
        var oldOverridePrice = row?.Price;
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
        // A freshly created row has never been updated: UpdatedAtUtc stays null
        // until the first replace (the variant/group/modifier creation posture).
        if (!isNew) Touch(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId,
            priceChanged ? "catalog.branch_override_price_changed" : "catalog.branch_override_set",
            "branch_item_override", row.Id,
            priceChanged
                ? $"price {FormatNullableMoney(oldOverridePrice)} -> {FormatNullableMoney(request.Price)}"
                : null);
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
        if (await ResolveOwnBranchAsync(scope!, branchId, ct) is null)
            return Fail<bool>("catalog.not_found", "Branch was not found.", 404);

        var row = await _db.BranchItemOverrides.FirstOrDefaultAsync(
            x => x.MenuItemId == item.Id && x.BranchId == branchId, ct);
        if (row is not null && CheckStamp<bool>(concurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;
        // Clearing an override that does not exist is an idempotent no-op: the
        // branch already falls through to the item and product prices.
        if (row is null) return CatalogResult<bool>.Success(false);
        _db.BranchItemOverrides.Remove(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId, "catalog.branch_override_cleared",
            "branch_item_override", row.Id, null);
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
        row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp);
}
