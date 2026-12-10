using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — publishing (Phase 5, CAT-12). Publish is the ONLY way draft
/// content reaches customers (D-076 decision 5): it validates the composed menu,
/// freezes it into an immutable JSONB snapshot, and flips the menu's published
/// pointer — snapshot insert, pointer flip and audit in ONE transaction, so no
/// reader can ever observe a pointer without its snapshot or a snapshot half
/// composed. Publication does NOT bump the draft revision: the snapshot records
/// the revision it captured, and equality with the menu's current Version is
/// exactly what makes HasUnpublishedChanges read false afterwards.
/// </summary>
public sealed partial class CatalogService
{
    public async Task<CatalogResult<CatalogMenuDto>> PublishMenuAsync(
        Guid menuId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null)
            return Fail<CatalogMenuDto>("catalog.not_found", "Menu was not found.", 404);
        if (menu.Status == CatalogMenuStatus.Archived)
            return Fail<CatalogMenuDto>("catalog.menu_archived", "An archived menu cannot be published.", 409);

        var composed = await ComposeForPublishAsync(scope!, menu, ct);
        // A product placed in several sections reports each of its problems
        // once per placement; the merchant reads distinct problems.
        var problems = composed.Problems.Distinct(StringComparer.Ordinal).ToArray();
        var publishWarnings = composed.Warnings.Distinct(StringComparer.Ordinal).ToArray();
        if (problems.Length > 0)
            return Fail<CatalogMenuDto>("catalog.publish_validation_failed",
                "The menu cannot be published: " + string.Join("; ", problems.Take(5))
                + (problems.Length > 5 ? $" (+{problems.Length - 5} more)" : string.Empty), 422);

        var now = UtcNow;
        var snapshot = new CatalogPublishedMenu
        {
            Id = Guid.NewGuid(), TenantId = scope!.TenantId, StoreId = scope.Store.StoreId,
            MenuId = menu.Id, PublishedVersion = menu.PublishedVersion + 1,
            SourceDraftVersion = menu.Version,
            Content = CatalogPublishedContentSerializer.Serialize(composed.Content!),
            PublishedAtUtc = now, PublishedBy = ActorId
        };

        // The atomic flip: snapshot row + pointer + audit commit together or
        // not at all (execution strategy + explicit transaction, the
        // EnsureDefaultMenu pattern). A concurrent publish loses on the menu's
        // concurrency stamp and answers the standard 409.
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                _db.PublishedMenus.Add(snapshot);
                menu.PublishedSnapshotId = snapshot.Id;
                menu.PublishedVersion = snapshot.PublishedVersion;
                menu.PublishedAtUtc = now;
                menu.UpdatedAtUtc = now;
                menu.UpdatedBy = ActorId;
                menu.ConcurrencyStamp = Guid.NewGuid();
                StageAudit(scope.Store.StoreId, "catalog.menu_published", "menu", menu.Id,
                    $"published version {snapshot.PublishedVersion}");
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<CatalogMenuDto>(ConcurrencyConflictCode, ConcurrencyConflictMessage, 409);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // The same race lost on the (MenuId, PublishedVersion) unique index
            // instead of the menu's concurrency stamp — EF's batch order decides
            // which the database reports first. Same outcome: a concurrent
            // publish won; this one is a conflict, not a server fault.
            _db.ChangeTracker.Clear();
            return Fail<CatalogMenuDto>(ConcurrencyConflictCode, ConcurrencyConflictMessage, 409);
        }
        _logger?.LogInformation("Catalog menu {MenuId} published as version {PublishedVersion} in store {StoreId}.",
            menu.Id, snapshot.PublishedVersion, scope.Store.StoreId);
        if (publishWarnings.Length > 0)
            _logger?.LogWarning("Catalog menu {MenuId} published with {WarningCount} zero-price warning(s): {Warnings}",
                menu.Id, publishWarnings.Length, string.Join("; ", publishWarnings));
        // D-146B: warnings ride BOTH channels — the result-level list for
        // in-process callers and the DTO field the HTTP response serializes
        // (ToHttp previously dropped them, so a zero-priced food went live
        // free with no word to the operator).
        var dto = await ToDtoAsync(menu, ct);
        return CatalogResult<CatalogMenuDto>.Success(
            publishWarnings.Length > 0 ? dto with { Warnings = publishWarnings } : dto,
            publishWarnings);
    }

    /// <summary>
    /// Unpublish (D-146B): clears the published pointer (and PublishedAtUtc)
    /// so the resolver stops serving this menu, keeping the snapshot rows and
    /// the monotonic PublishedVersion as history — the next publish continues
    /// the sequence and can never collide with an old snapshot's version.
    /// The draft (Version included) is untouched: unpublishing is not an
    /// edit, and HasUnpublishedChanges reads false afterwards because there
    /// is no live snapshot to differ from. Idempotent when already
    /// unpublished; an archived menu is already offline and answers success
    /// unchanged too (its pointer is meaningless — the resolver excludes
    /// archived menus regardless).
    /// </summary>
    public async Task<CatalogResult<CatalogMenuDto>> UnpublishMenuAsync(
        Guid menuId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null)
            return Fail<CatalogMenuDto>("catalog.not_found", "Menu was not found.", 404);
        if (menu.PublishedSnapshotId is null)
            return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(menu, ct));

        menu.PublishedSnapshotId = null;
        menu.PublishedAtUtc = null;
        menu.UpdatedAtUtc = UtcNow;
        menu.UpdatedBy = ActorId;
        menu.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(scope!.Store.StoreId, "catalog.menu_unpublished", "menu", menu.Id,
            $"was published version {menu.PublishedVersion}");
        if (await TrySaveAsync<CatalogMenuDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Catalog menu {MenuId} unpublished in store {StoreId}.",
            menu.Id, scope.Store.StoreId);
        return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(menu, ct));
    }

    /// <summary>Menus containing a product (D-146B): the distinct menus with
    /// a placement of this product, in menu-list order (default first, then
    /// display order), projected through the same DTO path as the list.</summary>
    public async Task<CatalogResult<IReadOnlyList<CatalogMenuDto>>> ListMenusContainingProductAsync(
        Guid productId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<IReadOnlyList<CatalogMenuDto>>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        if (await ProductRowAsync(scope!, productId, ct) is null)
            return Fail<IReadOnlyList<CatalogMenuDto>>("catalog.not_found", "Product was not found.", 404);
        var menuIds = await _db.MenuItems.AsNoTracking()
            .Where(x => x.ProductId == productId)
            .Select(x => x.MenuId).Distinct().ToListAsync(ct);
        if (menuIds.Count == 0)
            return CatalogResult<IReadOnlyList<CatalogMenuDto>>.Success(Array.Empty<CatalogMenuDto>());
        var menus = await _db.Menus.AsNoTracking()
            .Where(x => menuIds.Contains(x.Id) && x.StoreId == scope!.Store.StoreId)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var sourceVersions = await PublishedSourceVersionsAsync(
            menus.Where(x => x.PublishedSnapshotId is not null)
                .Select(x => x.PublishedSnapshotId!.Value), ct);
        return CatalogResult<IReadOnlyList<CatalogMenuDto>>.Success(
            menus.Select(m => ToDto(m, sourceVersions)).ToArray());
    }

    /// <summary>
    /// Composes the publishable menu and collects EVERY validation problem
    /// (publish reports them together, not one round-trip per mistake):
    /// the menu must contain at least one sellable item; every sellable item
    /// must be priceable (a resolved price somewhere, or an active variant to
    /// price it); every active modifier group on a sellable product must offer
    /// at least one active modifier and be satisfiable (its minimum cannot
    /// exceed its active choices). Inactive products, inactive sections and
    /// inactive variants/groups/modifiers are EXCLUDED from the snapshot —
    /// exclusion is composition, not a problem. Separately, zero-priced
    /// price legs are collected as WARNINGS (N-19): they never block the
    /// publish, they are surfaced on the result so a price-not-entered is
    /// distinguishable from a deliberately free item only by the operator
    /// confirming it.
    /// </summary>
    private async Task<(CatalogPublishedContent? Content, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings)> ComposeForPublishAsync(
        Scope scope, CatalogMenu menu, CancellationToken ct)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        var sections = await _db.MenuSections.AsNoTracking().Where(x => x.MenuId == menu.Id)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct);
        var items = await _db.MenuItems.AsNoTracking().Where(x => x.MenuId == menu.Id)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id).ToListAsync(ct);
        var productIds = items.Select(x => x.ProductId).Distinct().ToArray();
        var products = await _db.Products.AsNoTracking()
            .Where(x => productIds.Contains(x.Id) && x.StoreId == scope.Store.StoreId)
            .ToDictionaryAsync(x => x.Id, ct);
        var variants = await _db.ProductVariants.AsNoTracking()
            .Where(x => productIds.Contains(x.ProductId) && x.IsActive)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct);
        var groups = await _db.ModifierGroups.AsNoTracking()
            .Where(x => productIds.Contains(x.ProductId) && x.IsActive)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id)
            .Include(x => x.Modifiers).ToListAsync(ct);
        var itemIds = items.Select(x => x.Id).ToArray();
        var overrides = await _db.BranchItemOverrides.AsNoTracking()
            .Where(x => itemIds.Contains(x.MenuItemId)).ToListAsync(ct);
        var branchIds = await MenuBranchIdsAsync(menu.Id, ct);

        var variantsByProduct = variants.GroupBy(v => v.ProductId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CatalogProductVariant>)g.ToArray());
        var groupsByProduct = groups.GroupBy(g => g.ProductId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CatalogModifierGroup>)g.ToArray());
        var overridesByItem = overrides.GroupBy(o => o.MenuItemId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CatalogBranchItemOverride>)g.ToArray());

        CatalogPublishedItem? ComposeItem(CatalogMenuItem item)
        {
            if (!products.TryGetValue(item.ProductId, out var product) || !product.IsActive)
                return null;
            var productVariants = variantsByProduct.GetValueOrDefault(item.ProductId)
                ?? Array.Empty<CatalogProductVariant>();
            var productGroups = groupsByProduct.GetValueOrDefault(item.ProductId)
                ?? Array.Empty<CatalogModifierGroup>();

            // Priceability: some leg prices the item — a branch override counts
            // only for its branch, so the store-level legs or a variant must
            // carry a price for the item to be sellable at all. Deliberate
            // divergence (D-078/N-1): an item priced ONLY by a branch override
            // can never publish, even though the resolver would price it for
            // that branch — publish is the gate, and it requires a store-level
            // leg or a variant; the failure direction is closed, never open.
            var hasPrice = item.Price is not null || product.BasePrice is not null
                || productVariants.Count > 0;
            if (!hasPrice)
                problems.Add($"'{product.Name}' has no price — set a product, menu-item or variant price before publishing.");

            // Zero-price WARNING (N-19): a zero-priced variant counts as a price
            // leg above, so an item can publish orderable at 0.00 — sometimes
            // genuinely free, sometimes a price not yet entered. The gate does
            // NOT block on it; it warns, so the operator confirms which case it
            // is. The same applies to an explicitly zero store-level price when
            // the item has no variants to price it.
            foreach (var variant in productVariants.Where(v => v.Price == 0m))
                warnings.Add($"'{product.Name}' variant '{variant.Name}' is priced at 0 — it will be orderable for free. Confirm the price was entered.");
            if (productVariants.Count == 0 && (item.Price ?? product.BasePrice) == 0m)
                warnings.Add($"'{product.Name}' is priced at 0 — it will be orderable for free. Confirm the price was entered.");

            var frozenGroups = new List<CatalogPublishedModifierGroup>();
            foreach (var group in productGroups)
            {
                var activeModifiers = group.Modifiers.Where(m => m.IsActive)
                    .OrderBy(m => m.DisplayOrder).ThenBy(m => m.Name).ThenBy(m => m.Id).ToArray();
                if (activeModifiers.Length == 0)
                {
                    problems.Add($"'{product.Name}' modifier group '{group.Name}' has no active choices.");
                    continue;
                }
                if (group.MinSelections > activeModifiers.Length)
                    problems.Add($"'{product.Name}' modifier group '{group.Name}' requires at least {group.MinSelections} selections but offers only {activeModifiers.Length} active choices.");
                frozenGroups.Add(new CatalogPublishedModifierGroup(
                    group.Id, group.Name, group.NameUrdu, group.IsRequired,
                    group.MinSelections, group.MaxSelections,
                    activeModifiers.Select(m => new CatalogPublishedModifier(
                        m.Id, m.Name, m.NameUrdu, m.PriceDelta)).ToArray()));
            }

            return new CatalogPublishedItem(
                item.Id, product.Id, product.Name, product.NameUrdu,
                item.Description ?? product.Description, item.DescriptionUrdu ?? product.DescriptionUrdu,
                product.ImageUrl,
                item.Price, product.BasePrice, product.Currency,
                item.IsAvailable, item.DineIn, item.Takeaway, item.WhatsAppOrdering, item.Delivery,
                productVariants.Select(v => new CatalogPublishedVariant(
                    v.Id, v.Name, v.NameUrdu, v.Price)).ToArray(),
                frozenGroups,
                (overridesByItem.GetValueOrDefault(item.Id) ?? Array.Empty<CatalogBranchItemOverride>())
                    .Select(o => new CatalogPublishedBranchOverride(o.BranchId, o.Price, o.IsAvailable)).ToArray(),
                // B-24: the product's prep notes freeze with the snapshot so
                // the kitchen projection of a placed order never reads live
                // draft state.
                product.PrepNotes);
        }

        var frozenSections = new List<CatalogPublishedSection>();
        var sectionIds = sections.Select(s => s.Id).ToHashSet();
        foreach (var section in sections.Where(s => s.IsActive))
        {
            var frozenItems = items.Where(i => i.SectionId == section.Id)
                .Select(ComposeItem).OfType<CatalogPublishedItem>().ToArray();
            if (frozenItems.Length > 0)
                frozenSections.Add(new CatalogPublishedSection(
                    section.Id, section.Name, section.NameUrdu, section.DisplayOrder, frozenItems));
        }
        var unsectioned = items.Where(i => i.SectionId is null || !sectionIds.Contains(i.SectionId.Value))
            .Select(ComposeItem).OfType<CatalogPublishedItem>().ToArray();
        // Items in INACTIVE sections are excluded from the snapshot entirely
        // (composition, decision 4): they are in neither list above — the
        // sectioned loop only walks active sections. (An item whose section id
        // names no section of this menu cannot exist through the service; the
        // unsectioned predicate's second leg is defensive only.)

        // D-076(5) requires "≥1 available item": counting every frozen item let a menu whose
        // only item is unavailable publish, and the resolver then served an empty menu.
        var sellable = frozenSections.Sum(s => s.Items.Count(i => i.IsAvailable))
            + unsectioned.Count(i => i.IsAvailable);
        if (sellable == 0)
            problems.Add("The menu has no sellable items — place at least one active product before publishing.");

        var content = new CatalogPublishedContent(
            menu.Version, frozenSections, unsectioned, branchIds);
        return (content, problems, warnings);
    }
}
