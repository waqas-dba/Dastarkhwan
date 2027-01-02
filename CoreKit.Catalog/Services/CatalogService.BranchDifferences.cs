using System.Globalization;
using System.Text.Json;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — Prices smart batch (2027-01-02). One atomic operation
/// over a branch's differences from a menu: Copy another branch's
/// differences, Bulk-adjust this branch's prices, Reset the branch to the
/// menu, or Restore an exact earlier state (Undo). The frontend previews
/// and confirms, then makes THIS one call — never a loop of single-price
/// writes, which could half-apply.
///
/// Scope (the state Previous/Current always carry in full — including
/// each item leg's exact sold-out-today expiry — so Undo is
/// Restore(Previous) exactly): item overrides on this menu's placements,
/// variant overrides for variants of products placed on this menu, and
/// modifier overrides tenant-wide for the branch (choices are store-level).
///
/// Discipline mirrors the existing branch-override writes: catalog.manage
/// re-checked fresh with branch narrowing on the target (and the copy
/// source), the plan's digital-menu entitlement fail-closed inside
/// ResolveScopeAsync, own-store branch resolution (foreign ≡ missing),
/// archived-menu freeze, one audit row per changed leg under the existing
/// operation names, draft-revision bumps for every affected menu, and ONE
/// grouped menu-activity event per batch that changed anything (category
/// "prices", live — branch differences are auto-live — batchCount = the
/// changed legs; an idempotent replay stages none). The whole batch —
/// difference rows, audits, activity, menu bumps and the idempotency
/// record — commits in ONE transaction or not at all.
/// </summary>
public sealed partial class CatalogService
{
    private static readonly JsonSerializerOptions BatchJsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<CatalogResult<BranchDifferencesBatchResultDto>>
        ApplyBranchDifferencesBatchAsync(
            Guid menuId, BranchDifferencesBatchRequest request,
            CancellationToken ct = default)
    {
        // Branch narrowing first (D-153): manage on the target branch —
        // and, for Copy, on the source branch too — or tenant-wide manage.
        var branchIds = new List<Guid>();
        if (request is not null)
        {
            branchIds.Add(request.TargetBranchId);
            if (request.Operation == BranchDifferenceOperation.Copy
                && request.SourceBranchId is { } sourceId)
                branchIds.Add(sourceId);
        }
        var (failure, scope) = await ResolveScopeAsync<BranchDifferencesBatchResultDto>(
            CatalogPermissionNames.Manage, fresh: true, ct, branchIds: branchIds);
        if (failure is not null) return failure;
        if (ValidateBranchDifferencesBatch(request) is { } shapeError)
            return Fail<BranchDifferencesBatchResultDto>("catalog.validation", shapeError);

        var targetBranchId = request!.TargetBranchId;
        if (await ResolveOwnBranchAsync(scope!, targetBranchId, ct) is null)
            return Fail<BranchDifferencesBatchResultDto>(
                "catalog.not_found", "Branch was not found.", 404);
        if (request.Operation == BranchDifferenceOperation.Copy
            && await ResolveOwnBranchAsync(scope!, request.SourceBranchId!.Value, ct) is null)
            return Fail<BranchDifferencesBatchResultDto>(
                "catalog.not_found", "Branch was not found.", 404);

        var idempotencyKey = request.IdempotencyKey.Trim();
        var fingerprint = BranchDifferencesFingerprint(menuId, request);

        // Idempotent replay, answered before any state is read for
        // mutation: authorization, entitlement and branch scope above
        // still ran fresh, so a replay never leaks past a revoked grant.
        if (await ReplayBranchDifferencesBatchAsync(scope!, idempotencyKey, fingerprint, ct)
            is { } replay)
            return replay;

        CatalogResult<BranchDifferencesBatchResultDto>? outcome = null;
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                // A strategy retry re-runs this delegate: start from a
                // clean tracker so a failed attempt's staged rows can
                // never double-apply. Everything the batch mutates is
                // loaded inside the transaction below.
                _db.ChangeTracker.Clear();
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                if (_db.Database.ProviderName == NpgsqlProviderName)
                {
                    // Serialize same-key batches (the EnsureDefaultMenu
                    // advisory-lock precedent): the loser of a concurrent
                    // same-key send replays the winner's stored result
                    // instead of applying twice.
                    var lockKey =
                        $"catalog:branch-differences:{scope!.TenantId:N}:{idempotencyKey}";
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
                }
                if (await ReplayBranchDifferencesBatchAsync(
                        scope!, idempotencyKey, fingerprint, ct) is { } raced)
                {
                    outcome = raced;
                    return;
                }

                var (menuFailure, menu) = await LoadEditableMenuAsync<
                    BranchDifferencesBatchResultDto>(scope!, menuId, ct);
                if (menuFailure is not null) { outcome = menuFailure; return; }
                if (request.Operation == BranchDifferenceOperation.Bulk
                    && request.SectionId is { } sectionId
                    && !await _db.MenuSections.AsNoTracking().AnyAsync(
                        x => x.Id == sectionId && x.MenuId == menu!.Id, ct))
                {
                    outcome = Fail<BranchDifferencesBatchResultDto>(
                        "catalog.not_found", "Section was not found.", 404);
                    return;
                }

                outcome = await ApplyBranchDifferencesBatchCoreAsync(
                    scope!, menu!, request, idempotencyKey, fingerprint, ct);
                if (!outcome.IsSuccess) return; // nothing staged; tx rolls back
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<BranchDifferencesBatchResultDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent batch won a unique index — the idempotency
            // record (replay/conflict decides) or a difference leg (the
            // standard concurrency answer; the caller reloads).
            _db.ChangeTracker.Clear();
            if (await ReplayBranchDifferencesBatchAsync(
                    scope!, idempotencyKey, fingerprint, ct) is { } winner)
                return winner;
            return ConcurrencyConflict<BranchDifferencesBatchResultDto>();
        }
        return outcome!;
    }

    /// <summary>The stored outcome for this key, the conflict failure when
    /// the key was used with a different payload, or null when the key is
    /// new. Tenant-scoped by the query filter and the explicit predicate.</summary>
    private async Task<CatalogResult<BranchDifferencesBatchResultDto>?>
        ReplayBranchDifferencesBatchAsync(
            Scope scope, string idempotencyKey, string fingerprint, CancellationToken ct)
    {
        var existing = await _db.BranchDifferenceBatches.AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == scope.TenantId
                && x.IdempotencyKey == idempotencyKey, ct);
        if (existing is null) return null;
        if (existing.RequestFingerprint != fingerprint)
            return Fail<BranchDifferencesBatchResultDto>(
                "catalog.idempotency_conflict",
                "This idempotency key was already used with different details. "
                + "Use a new key for a different change.", 409);
        var stored = JsonSerializer.Deserialize<BranchDifferencesBatchResultDto>(
            existing.ResultJson, BatchJsonOptions);
        return CatalogResult<BranchDifferencesBatchResultDto>.Success(stored!);
    }

    /// <summary>Loads the batch scope, computes the desired state, stages
    /// the difference diff + audits + menu bumps + idempotency record.
    /// Saves nothing — the caller saves and commits the one transaction.
    /// Every refusal is decided before anything is staged.</summary>
    private async Task<CatalogResult<BranchDifferencesBatchResultDto>>
        ApplyBranchDifferencesBatchCoreAsync(
            Scope scope, CatalogMenu menu, BranchDifferencesBatchRequest request,
            string idempotencyKey, string fingerprint, CancellationToken ct)
    {
        var targetBranchId = request.TargetBranchId;
        var items = await _db.MenuItems.AsNoTracking()
            .Where(x => x.MenuId == menu.Id)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var itemIds = items.Select(x => x.Id).ToArray();
        var productIds = items.Select(x => x.ProductId).Distinct().ToArray();
        var products = await _db.Products.AsNoTracking()
            .Where(x => productIds.Contains(x.Id) && x.StoreId == scope.Store.StoreId)
            .ToDictionaryAsync(x => x.Id, ct);
        var variants = await _db.ProductVariants.AsNoTracking()
            .Where(x => productIds.Contains(x.ProductId))
            .OrderBy(x => x.ProductId).ThenBy(x => x.DisplayOrder).ThenBy(x => x.Id)
            .ToListAsync(ct);
        variants = variants.Where(x => products.ContainsKey(x.ProductId)).ToList();
        var variantIds = variants.Select(x => x.Id).ToArray();
        var modifiers = await _db.Modifiers.AsNoTracking()
            .Where(x => x.Group.StoreId == scope.Store.StoreId)
            .Select(x => new { x.Id, x.GroupId, x.PriceDelta })
            .ToListAsync(ct);
        var modifierIds = modifiers.Select(x => x.Id).ToArray();

        var itemRows = await _db.BranchItemOverrides
            .Where(x => itemIds.Contains(x.MenuItemId) && x.BranchId == targetBranchId)
            .ToDictionaryAsync(x => x.MenuItemId, ct);
        var variantRows = await _db.BranchVariantOverrides
            .Where(x => variantIds.Contains(x.VariantId) && x.BranchId == targetBranchId)
            .ToDictionaryAsync(x => x.VariantId, ct);
        var modifierRows = await _db.BranchModifierOverrides
            .Where(x => modifierIds.Contains(x.ModifierId) && x.BranchId == targetBranchId)
            .ToDictionaryAsync(x => x.ModifierId, ct);

        var previous = new BranchDifferenceState(
            itemRows.Values.OrderBy(x => x.MenuItemId)
                .Select(x => new BranchDifferenceItemState(x.MenuItemId, x.Price, x.IsAvailable, x.SoldOutUntilUtc))
                .ToArray(),
            variantRows.Values.OrderBy(x => x.VariantId)
                .Select(x => new BranchDifferenceVariantState(x.VariantId, x.Price))
                .ToArray(),
            modifierRows.Values.OrderBy(x => x.ModifierId)
                .Select(x => new BranchDifferenceModifierState(x.ModifierId, x.PriceDelta))
                .ToArray());

        // ---- Desired state per operation (validated before staging) ----
        Dictionary<Guid, BranchDifferenceItemState> desiredItems;
        Dictionary<Guid, BranchDifferenceVariantState> desiredVariants;
        Dictionary<Guid, BranchDifferenceModifierState> desiredModifiers;
        switch (request.Operation)
        {
            case BranchDifferenceOperation.Copy:
            {
                var sourceBranchId = request.SourceBranchId!.Value;
                desiredItems = (await _db.BranchItemOverrides.AsNoTracking()
                        .Where(x => itemIds.Contains(x.MenuItemId)
                            && x.BranchId == sourceBranchId)
                        .ToListAsync(ct))
                    .ToDictionary(x => x.MenuItemId,
                        x => new BranchDifferenceItemState(x.MenuItemId, x.Price, x.IsAvailable, x.SoldOutUntilUtc));
                desiredVariants = (await _db.BranchVariantOverrides.AsNoTracking()
                        .Where(x => variantIds.Contains(x.VariantId)
                            && x.BranchId == sourceBranchId)
                        .ToListAsync(ct))
                    .ToDictionary(x => x.VariantId,
                        x => new BranchDifferenceVariantState(x.VariantId, x.Price));
                desiredModifiers = (await _db.BranchModifierOverrides.AsNoTracking()
                        .Where(x => modifierIds.Contains(x.ModifierId)
                            && x.BranchId == sourceBranchId)
                        .ToListAsync(ct))
                    .ToDictionary(x => x.ModifierId,
                        x => new BranchDifferenceModifierState(x.ModifierId, x.PriceDelta));
                break;
            }
            case BranchDifferenceOperation.Reset:
                desiredItems = new();
                desiredVariants = new();
                desiredModifiers = new();
                break;
            case BranchDifferenceOperation.Restore:
            {
                var restore = request.Restore!;
                desiredItems = (restore.Items ?? Array.Empty<BranchDifferenceItemState>())
                    .ToDictionary(x => x.MenuItemId);
                desiredVariants = (restore.Variants ?? Array.Empty<BranchDifferenceVariantState>())
                    .ToDictionary(x => x.VariantId);
                desiredModifiers = (restore.Modifiers ?? Array.Empty<BranchDifferenceModifierState>())
                    .ToDictionary(x => x.ModifierId);
                // Every restored id must be in scope: a foreign/unknown id
                // fails the whole batch, foreign ≡ missing.
                if (desiredItems.Keys.Any(id => !itemIds.Contains(id))
                    || desiredVariants.Keys.Any(id => !variantIds.Contains(id))
                    || desiredModifiers.Keys.Any(id => !modifierIds.Contains(id)))
                    return Fail<BranchDifferencesBatchResultDto>(
                        "catalog.not_found",
                        "One of the differences to restore was not found.", 404);
                break;
            }
            case BranchDifferenceOperation.Bulk:
            {
                desiredItems = previous.Items.ToDictionary(x => x.MenuItemId);
                desiredVariants = previous.Variants.ToDictionary(x => x.VariantId);
                desiredModifiers = previous.Modifiers.ToDictionary(x => x.ModifierId);
                if (ComputeBulkDesired(request, items, products, variants,
                        desiredItems, desiredVariants) is { } bulkError)
                    return Fail<BranchDifferencesBatchResultDto>(
                        "catalog.validation", bulkError);
                break;
            }
            default:
                return Fail<BranchDifferencesBatchResultDto>(
                    "catalog.validation", "The operation is not recognized.");
        }

        // ---- Apply the diff: one audit row per changed leg ----
        var opToken = request.Operation.ToString().ToLowerInvariant();
        var changed = 0;
        var changedItemIds = new HashSet<Guid>();
        var changedVariantProductIds = new HashSet<Guid>();
        var changedModifierGroupIds = new HashSet<Guid>();
        var variantById = variants.ToDictionary(x => x.Id);
        var modifierGroupById = modifiers.ToDictionary(x => x.Id, x => x.GroupId);
        var modifierBaseById = modifiers.ToDictionary(x => x.Id, x => x.PriceDelta);
        var itemById = items.ToDictionary(x => x.Id);
        // Grouped-activity risk leg: any changed leg whose EFFECTIVE
        // price at the target branch (difference leg, else the menu
        // leg it falls through to) lands on Rs 0 or moves more than
        // 50% — the PriceRisk discipline of the single-price writes.
        // A leg whose effective price does not move (availability-only)
        // never raises it.
        var priceRisk = false;

        foreach (var itemId in itemRows.Keys.Union(desiredItems.Keys))
        {
            var row = itemRows.GetValueOrDefault(itemId);
            var desired = desiredItems.GetValueOrDefault(itemId);
            if (row is not null && desired is not null
                && row.Price == desired.Price && row.IsAvailable == desired.IsAvailable
                && row.SoldOutUntilUtc == desired.SoldOutUntilUtc)
                continue;
            changed++;
            changedItemIds.Add(itemId);
            var menuLeg = itemById[itemId].Price
                ?? products.GetValueOrDefault(itemById[itemId].ProductId)?.BasePrice;
            var oldEffective = row?.Price ?? menuLeg;
            var newEffective = desired?.Price ?? menuLeg;
            if (oldEffective != newEffective && PriceRisk(oldEffective, newEffective))
                priceRisk = true;
            if (desired is null)
            {
                _db.BranchItemOverrides.Remove(row!);
                StageAudit(scope.Store.StoreId, "catalog.branch_override_cleared",
                    "branch_item_override", row!.Id, $"batch:{opToken}");
            }
            else if (row is null)
            {
                row = new CatalogBranchItemOverride
                {
                    Id = Guid.NewGuid(), MenuItemId = itemId, BranchId = targetBranchId,
                    Price = desired.Price, IsAvailable = desired.IsAvailable,
                    SoldOutUntilUtc = desired.SoldOutUntilUtc,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.BranchItemOverrides.Add(row);
                StageAudit(scope.Store.StoreId, "catalog.branch_override_set",
                    "branch_item_override", row.Id,
                    $"batch:{opToken};price {FormatNullableMoney(desired.Price)}"
                    + $";available {FormatBool(desired.IsAvailable)}"
                    + $";soldOutUntil {FormatExpiry(desired.SoldOutUntilUtc)}");
            }
            else
            {
                var priceChanged = row.Price != desired.Price;
                var reason = $"batch:{opToken};price {FormatNullableMoney(row.Price)}"
                    + $" -> {FormatNullableMoney(desired.Price)}"
                    + $";available {FormatBool(row.IsAvailable)}"
                    + $" -> {FormatBool(desired.IsAvailable)}"
                    + $";soldOutUntil {FormatExpiry(row.SoldOutUntilUtc)}"
                    + $" -> {FormatExpiry(desired.SoldOutUntilUtc)}";
                row.Price = desired.Price;
                row.IsAvailable = desired.IsAvailable;
                row.SoldOutUntilUtc = desired.SoldOutUntilUtc;
                Touch(row);
                StageAudit(scope.Store.StoreId,
                    priceChanged
                        ? "catalog.branch_override_price_changed"
                        : "catalog.branch_override_set",
                    "branch_item_override", row.Id, reason);
            }
        }

        foreach (var variantId in variantRows.Keys.Union(desiredVariants.Keys))
        {
            var row = variantRows.GetValueOrDefault(variantId);
            var desired = desiredVariants.GetValueOrDefault(variantId);
            if (row is not null && desired is not null && row.Price == desired.Price)
                continue;
            changed++;
            var oldVariantEffective = row?.Price ?? variantById[variantId].Price;
            var newVariantEffective = desired?.Price ?? variantById[variantId].Price;
            if (oldVariantEffective != newVariantEffective
                && PriceRisk(oldVariantEffective, newVariantEffective))
                priceRisk = true;
            changedVariantProductIds.Add(variantById[variantId].ProductId);
            foreach (var item in items.Where(x => x.ProductId == variantById[variantId].ProductId))
                changedItemIds.Add(item.Id);
            if (desired is null)
            {
                _db.BranchVariantOverrides.Remove(row!);
                StageAudit(scope.Store.StoreId, "catalog.branch_variant_price_cleared",
                    "branch_variant_override", row!.Id, $"batch:{opToken}");
            }
            else if (row is null)
            {
                row = new CatalogBranchVariantOverride
                {
                    Id = Guid.NewGuid(), VariantId = variantId, BranchId = targetBranchId,
                    Price = desired.Price, CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.BranchVariantOverrides.Add(row);
                StageAudit(scope.Store.StoreId, "catalog.branch_variant_price_set",
                    "branch_variant_override", row.Id,
                    $"batch:{opToken};price {FormatMoney(desired.Price)}");
            }
            else
            {
                var reason = $"batch:{opToken};price {FormatMoney(row.Price)}"
                    + $" -> {FormatMoney(desired.Price)}";
                row.Price = desired.Price;
                Touch(row);
                StageAudit(scope.Store.StoreId, "catalog.branch_variant_price_changed",
                    "branch_variant_override", row.Id, reason);
            }
        }

        foreach (var modifierId in modifierRows.Keys.Union(desiredModifiers.Keys))
        {
            var row = modifierRows.GetValueOrDefault(modifierId);
            var desired = desiredModifiers.GetValueOrDefault(modifierId);
            if (row is not null && desired is not null && row.PriceDelta == desired.PriceDelta)
                continue;
            changed++;
            var oldModifierEffective = row?.PriceDelta ?? modifierBaseById[modifierId];
            var newModifierEffective = desired?.PriceDelta ?? modifierBaseById[modifierId];
            if (oldModifierEffective != newModifierEffective
                && PriceRisk(oldModifierEffective, newModifierEffective))
                priceRisk = true;
            changedModifierGroupIds.Add(modifierGroupById[modifierId]);
            if (desired is null)
            {
                _db.BranchModifierOverrides.Remove(row!);
                StageAudit(scope.Store.StoreId, "catalog.branch_modifier_price_cleared",
                    "branch_modifier_override", row!.Id, $"batch:{opToken}");
            }
            else if (row is null)
            {
                row = new CatalogBranchModifierOverride
                {
                    Id = Guid.NewGuid(), ModifierId = modifierId, BranchId = targetBranchId,
                    PriceDelta = desired.PriceDelta,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.BranchModifierOverrides.Add(row);
                StageAudit(scope.Store.StoreId, "catalog.branch_modifier_price_set",
                    "branch_modifier_override", row.Id,
                    $"batch:{opToken};price delta {FormatMoney(desired.PriceDelta)}");
            }
            else
            {
                var reason = $"batch:{opToken};price delta {FormatMoney(row.PriceDelta)}"
                    + $" -> {FormatMoney(desired.PriceDelta)}";
                row.PriceDelta = desired.PriceDelta;
                Touch(row);
                StageAudit(scope.Store.StoreId, "catalog.branch_modifier_price_changed",
                    "branch_modifier_override", row.Id, reason);
            }
        }

        if (changed > 0)
        {
            // Draft-revision truthfulness: this menu bumps once; menus
            // placing a changed size's food, or a food using a changed
            // choice's group, bump through the shared helper (which may
            // already bump this menu — the version check avoids a double).
            var bumpProductIds = new HashSet<Guid>(changedVariantProductIds);
            if (changedModifierGroupIds.Count > 0)
            {
                var groupIds = changedModifierGroupIds.ToArray();
                foreach (var productId in await _db.ProductModifierGroups.AsNoTracking()
                             .Where(x => groupIds.Contains(x.GroupId))
                             .Select(x => x.ProductId).Distinct().ToListAsync(ct))
                    bumpProductIds.Add(productId);
                foreach (var origin in await _db.ModifierGroups.AsNoTracking()
                             .Where(x => groupIds.Contains(x.Id) && x.ProductId != null)
                             .Select(x => x.ProductId!.Value).ToListAsync(ct))
                    bumpProductIds.Add(origin);
            }
            var versionBefore = menu.Version;
            await BumpMenusContainingProductsAsync(bumpProductIds, ct);
            if (menu.Version == versionBefore) TouchMenu(menu);

            // ONE grouped activity event for the whole batch (never one
            // per leg), staged on this same unit of work so it commits
            // or rolls back with the differences and the idempotency
            // record. A replay never reaches here, so it can never
            // duplicate the event; a batch that changed nothing stages
            // none. Branch differences are auto-live, hence isLive.
            // Risk: a large Copy/Bulk (>= LargeBulkRiskCount legs) or
            // any leg landing on Rs 0 / moving >50% (priceRisk above);
            // Reset/Restore carry no large-count leg — an undo is not
            // flagged for its size alone.
            var targetBranch = await ResolveOwnBranchAsync(scope, targetBranchId, ct);
            var targetName = targetBranch?.Name ?? "this branch";
            var (title, detail) = request.Operation switch
            {
                BranchDifferenceOperation.Copy => (
                    "Copy differences",
                    $"Copied from {(await ResolveOwnBranchAsync(
                        scope, request.SourceBranchId!.Value, ct))?.Name ?? "another branch"}"
                    + $" to {targetName}"),
                BranchDifferenceOperation.Bulk => (
                    "Bulk price change",
                    $"At {targetName} — {BulkAdjustmentText(request)}"
                    + (request.SectionId is null ? " on all foods" : " on one group")),
                BranchDifferenceOperation.Reset => (
                    "Reset branch differences",
                    $"At {targetName} — back to menu prices and sold here"),
                _ => (
                    "Restore branch differences",
                    $"At {targetName} — earlier differences put back"),
            };
            var risk = priceRisk
                || (request.Operation is BranchDifferenceOperation.Copy
                        or BranchDifferenceOperation.Bulk
                    && changed >= LargeBulkRiskCount);
            await StageActivityAsync(scope, "prices", title, detail,
                null, null, isLive: true, risk: risk,
                branchId: targetBranchId, branchName: targetBranch?.Name,
                targetKind: "prices", targetQuery: null, ct,
                batchCount: changed);
        }

        var current = new BranchDifferenceState(
            desiredItems.Values.OrderBy(x => x.MenuItemId).ToArray(),
            desiredVariants.Values.OrderBy(x => x.VariantId).ToArray(),
            desiredModifiers.Values.OrderBy(x => x.ModifierId).ToArray());
        var result = new BranchDifferencesBatchResultDto(
            changed,
            items.Where(x => changedItemIds.Contains(x.Id)).Select(x => x.Id).ToArray(),
            previous, current);

        // The idempotency record rides the same save/transaction: applied
        // and recorded together, or neither.
        _db.BranchDifferenceBatches.Add(new CatalogBranchDifferenceBatch
        {
            Id = Guid.NewGuid(), TenantId = scope.TenantId, StoreId = scope.Store.StoreId,
            MenuId = menu.Id, TargetBranchId = targetBranchId,
            IdempotencyKey = idempotencyKey, RequestFingerprint = fingerprint,
            ResultJson = JsonSerializer.Serialize(result, BatchJsonOptions),
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        });
        return CatalogResult<BranchDifferencesBatchResultDto>.Success(result);
    }

    /// <summary>
    /// Bulk desired state, mutated into the previous-state dictionaries.
    /// Plain food: the branch's current price (override ?? menu-item ??
    /// product base) adjusted; a result equal to the menu leg clears the
    /// price leg and keeps the availability leg (a row carrying neither
    /// difference is removed). Sized food (active sizes): each size the
    /// same rule against its store size price; the item leg is untouched.
    /// Legs with no price anywhere are skipped, never invented; not-sold
    /// foods are still adjusted. Returns the validation error that fails
    /// the whole batch, or null.
    /// </summary>
    private static string? ComputeBulkDesired(
        BranchDifferencesBatchRequest request,
        IReadOnlyList<CatalogMenuItem> items,
        IReadOnlyDictionary<Guid, CatalogProduct> products,
        IReadOnlyList<CatalogProductVariant> variants,
        Dictionary<Guid, BranchDifferenceItemState> desiredItems,
        Dictionary<Guid, BranchDifferenceVariantState> desiredVariants)
    {
        var activeVariantsByProduct = variants.Where(x => x.IsActive)
            .GroupBy(x => x.ProductId)
            .ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var item in items)
        {
            if (request.SectionId is { } sectionId && item.SectionId != sectionId)
                continue;
            if (!products.TryGetValue(item.ProductId, out var product))
                continue;
            if (activeVariantsByProduct.TryGetValue(item.ProductId, out var sizes))
            {
                foreach (var size in sizes)
                {
                    var currentPrice = desiredVariants.TryGetValue(size.Id, out var leg)
                        ? leg.Price : size.Price;
                    var adjusted = AdjustBranchPrice(
                        currentPrice, request.BulkKind!.Value, request.BulkValue!.Value);
                    if (ValidateMoney(adjusted, "price") is { } sizeError)
                        return sizeError;
                    if (adjusted == size.Price)
                        desiredVariants.Remove(size.Id);
                    else
                        desiredVariants[size.Id] =
                            new BranchDifferenceVariantState(size.Id, adjusted);
                }
                continue;
            }
            var menuLeg = item.Price ?? product.BasePrice;
            var existing = desiredItems.GetValueOrDefault(item.Id);
            var current = existing?.Price ?? menuLeg;
            if (current is null) continue; // no price anywhere: skip the leg
            var newPrice = AdjustBranchPrice(
                current.Value, request.BulkKind!.Value, request.BulkValue!.Value);
            if (ValidateMoney(newPrice, "price") is { } error)
                return error;
            if (newPrice == menuLeg)
            {
                // Back to Same: clear the price leg, keep sold-here. A row
                // that then carries no difference at all is removed.
                if (existing is { IsAvailable: false }
                    || existing is { SoldOutUntilUtc: not null })
                    desiredItems[item.Id] = new BranchDifferenceItemState(
                        item.Id, null, existing!.IsAvailable,
                        existing.SoldOutUntilUtc);
                else
                    desiredItems.Remove(item.Id);
            }
            else
            {
                desiredItems[item.Id] = new BranchDifferenceItemState(
                    item.Id, newPrice, existing?.IsAvailable ?? true,
                    existing?.SoldOutUntilUtc);
            }
        }
        return null;
    }

    /// <summary>Plain-words bulk adjustment for the grouped activity
    /// detail ("+10%", "Rs -50").</summary>
    private static string BulkAdjustmentText(BranchDifferencesBatchRequest request)
        => request.BulkKind == BranchDifferenceBulkKind.Percent
            ? request.BulkValue!.Value.ToString(
                "+0.##;-0.##;0", CultureInfo.InvariantCulture) + "%"
            : Rs(request.BulkValue);

    /// <summary>Percent or rupees adjustment, rounded to the nearest
    /// Rs. 10 (midpoint away from zero), clamped at zero.</summary>
    private static decimal AdjustBranchPrice(
        decimal current, BranchDifferenceBulkKind kind, decimal value)
    {
        var raw = kind == BranchDifferenceBulkKind.Percent
            ? current * (1m + value / 100m)
            : current + value;
        var rounded = decimal.Round(raw / 10m, 0, MidpointRounding.AwayFromZero) * 10m;
        return rounded < 0m ? 0m : rounded;
    }

    private static string? ValidateBranchDifferencesBatch(
        BranchDifferencesBatchRequest? request)
    {
        if (request is null) return "Batch details are required.";
        if (request.TargetBranchId == Guid.Empty)
            return "Pick the branch to change.";
        if (!Enum.IsDefined(request.Operation))
            return "The operation is not recognized.";
        var key = request.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 120)
            return "An idempotency key is required (at most 120 characters).";
        switch (request.Operation)
        {
            case BranchDifferenceOperation.Copy:
                if (request.SourceBranchId is null || request.SourceBranchId == Guid.Empty)
                    return "Pick the branch to copy differences from.";
                if (request.SourceBranchId == request.TargetBranchId)
                    return "Pick a different branch to copy from.";
                break;
            case BranchDifferenceOperation.Bulk:
                if (request.BulkKind is null || !Enum.IsDefined(request.BulkKind.Value)
                    || request.BulkValue is null)
                    return "Pick percent or rupees and enter the amount.";
                if (request.BulkKind == BranchDifferenceBulkKind.Percent
                    && (request.BulkValue <= -100m || request.BulkValue > 1000m))
                    return "Percent must be more than -100 and at most 1000.";
                if (request.BulkKind == BranchDifferenceBulkKind.Rupees
                    && Math.Abs(request.BulkValue.Value) > 1_000_000m)
                    return "Rupees must be within 1,000,000.";
                if (request.SectionId == Guid.Empty)
                    return "Pick a group, or change all foods.";
                break;
            case BranchDifferenceOperation.Restore:
                if (request.Restore is null)
                    return "The differences to restore are required.";
                var restoreItems = request.Restore.Items
                    ?? Array.Empty<BranchDifferenceItemState>();
                var restoreVariants = request.Restore.Variants
                    ?? Array.Empty<BranchDifferenceVariantState>();
                var restoreModifiers = request.Restore.Modifiers
                    ?? Array.Empty<BranchDifferenceModifierState>();
                if (restoreItems.Select(x => x.MenuItemId).Distinct().Count()
                        != restoreItems.Count
                    || restoreVariants.Select(x => x.VariantId).Distinct().Count()
                        != restoreVariants.Count
                    || restoreModifiers.Select(x => x.ModifierId).Distinct().Count()
                        != restoreModifiers.Count)
                    return "Each difference can be restored only once.";
                foreach (var leg in restoreItems)
                    if (ValidateMoney(leg.Price, "price") is { } itemError)
                        return itemError;
                foreach (var leg in restoreVariants)
                    if (ValidateMoney(leg.Price, "price") is { } variantError)
                        return variantError;
                foreach (var leg in restoreModifiers)
                    if (ValidateMoney(leg.PriceDelta, "price") is { } modifierError)
                        return modifierError;
                break;
        }
        return null;
    }

    /// <summary>Canonical payload fingerprint (the money-key discipline):
    /// every field that changes the outcome, restore legs order-insensitive,
    /// decimals normalized so 10 and 10.00 are the same payload.</summary>
    private static string BranchDifferencesFingerprint(
        Guid menuId, BranchDifferencesBatchRequest request)
    {
        var fields = new List<string?>
        {
            "catalog.branch-differences.batch",
            menuId.ToString("N"),
            request.TargetBranchId.ToString("N"),
            ((int)request.Operation).ToString(CultureInfo.InvariantCulture),
            request.SourceBranchId?.ToString("N"),
            request.SectionId?.ToString("N"),
            request.BulkKind is { } kind
                ? ((int)kind).ToString(CultureInfo.InvariantCulture) : null,
            request.BulkValue is { } value ? NormalizeDecimal(value) : null,
        };
        if (request.Restore is { } restore)
        {
            foreach (var leg in (restore.Items
                         ?? Array.Empty<BranchDifferenceItemState>())
                     .OrderBy(x => x.MenuItemId))
                fields.Add($"item:{leg.MenuItemId:N}:"
                    + (leg.Price is { } p ? NormalizeDecimal(p) : "null")
                    + $":{FormatBool(leg.IsAvailable)}"
                    + $":{FormatExpiry(leg.SoldOutUntilUtc)}");
            foreach (var leg in (restore.Variants
                         ?? Array.Empty<BranchDifferenceVariantState>())
                     .OrderBy(x => x.VariantId))
                fields.Add($"variant:{leg.VariantId:N}:{NormalizeDecimal(leg.Price)}");
            foreach (var leg in (restore.Modifiers
                         ?? Array.Empty<BranchDifferenceModifierState>())
                     .OrderBy(x => x.ModifierId))
                fields.Add($"modifier:{leg.ModifierId:N}:{NormalizeDecimal(leg.PriceDelta)}");
        }
        return CoreKit.Shared.IdempotencyFingerprint.Compute(fields.ToArray());
    }

    /// <summary>Canonical sold-out expiry for audit reasons and the
    /// idempotency fingerprint: exact UTC ticks (a Local-kind value is
    /// converted; Unspecified is read as UTC, the stored convention),
    /// so the same instant fingerprints identically however it arrived
    /// and a different expiry is a different payload.</summary>
    private static string FormatExpiry(DateTime? until)
        => until is { } value
            ? (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value)
                .Ticks.ToString(CultureInfo.InvariantCulture)
            : "null";

    private static string NormalizeDecimal(decimal value)
        => value.ToString("0.############################", CultureInfo.InvariantCulture);

}
