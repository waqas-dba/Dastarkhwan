using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// Single-menu facade (Phase 2): one merged groups+foods read and one
/// atomic publish-all-serving over the legacy multi-menu storage.
/// Legacy menus remain internal rows (their endpoints keep working);
/// the merchant surface reads/writes through this facade. No menu is
/// created, merged in storage, or deleted here — merging is a
/// projection, publishing reuses the exact compose/validate/freeze
/// core of the single-menu publish, so the two paths cannot drift.
/// </summary>
public sealed partial class CatalogService
{
    public async Task<CatalogResult<CatalogMergedMenuDto>> GetMergedMenuAsync(
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMergedMenuDto>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;

        var menus = await _db.Menus.AsNoTracking()
            .Where(x => x.StoreId == scope!.Store.StoreId
                && x.Status != CatalogMenuStatus.Archived)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var menuIds = menus.Select(m => m.Id).ToArray();
        var sections = menuIds.Length == 0
            ? new List<CatalogMenuSection>()
            : await _db.MenuSections.AsNoTracking()
                .Where(x => menuIds.Contains(x.MenuId))
                .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id)
                .ToListAsync(ct);
        var items = menuIds.Length == 0
            ? new List<CatalogMenuItem>()
            : await _db.MenuItems.AsNoTracking()
                .Where(x => menuIds.Contains(x.MenuId))
                .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id)
                .ToListAsync(ct);
        var productIds = items.Select(i => i.ProductId).Distinct().ToArray();
        var products = productIds.Length == 0
            ? new Dictionary<Guid, CatalogProduct>()
            : await _db.Products.AsNoTracking()
                .Where(x => productIds.Contains(x.Id) && x.StoreId == scope!.Store.StoreId)
                .ToDictionaryAsync(x => x.Id, ct);
        var itemIds = items.Select(i => i.Id).ToArray();
        var overrides = itemIds.Length == 0
            ? new List<CatalogBranchItemOverride>()
            : await _db.BranchItemOverrides.AsNoTracking()
                .Where(x => itemIds.Contains(x.MenuItemId))
                .OrderBy(x => x.BranchId).ToListAsync(ct);
        // D-153: branch-only viewers see only their branches' overrides.
        if (_branchGuard is not null && !IsSystemCall
            && await _branchGuard.AuthorizedBranchIdsAsync(CatalogPermissionNames.View, ct) is { } authorized)
            overrides = overrides.Where(x => authorized.Contains(x.BranchId)).ToList();

        var menuById = menus.ToDictionary(m => m.Id);
        var sectionById = sections.ToDictionary(s => s.Id);
        var groups = sections
            .GroupBy(s => s.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var rows = g.ToArray();
                var windows = rows.Select(r => (r.ShowFrom, r.ShowTo)).Distinct().ToArray();
                return new CatalogMergedGroupDto(
                    rows[0].Name, rows.Min(r => r.DisplayOrder),
                    rows.Any(r => r.IsActive),
                    // Widest window when same-name sections disagree.
                    rows.Any(r => r.ShowFrom is null) ? null : rows.Min(r => r.ShowFrom),
                    rows.Any(r => r.ShowTo is null) ? null : rows.Max(r => r.ShowTo),
                    windows.Length == 1,
                    rows.Select(r => r.Id).ToArray(),
                    rows.Select(r => r.MenuId).Distinct().ToArray());
            })
            .OrderBy(g => g.DisplayOrder).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var overridesByItem = overrides.GroupBy(o => o.MenuItemId)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var foods = items
            .Where(i => products.ContainsKey(i.ProductId))
            .GroupBy(i => i.ProductId)
            .Select(g =>
            {
                var placements = g.Select(i => new CatalogMergedPlacementDto(
                    i.Id, i.MenuId, menuById[i.MenuId].Name,
                    i.SectionId,
                    i.SectionId is { } sid && sectionById.TryGetValue(sid, out var section)
                        ? section.Name : null,
                    i.DisplayOrder, i.Price, i.IsAvailable,
                    i.DineIn, i.Takeaway, i.WhatsAppOrdering, i.Delivery)).ToArray();
                var foodOverrides = g
                    .SelectMany(i => overridesByItem.GetValueOrDefault(i.Id)
                        ?? Array.Empty<CatalogBranchItemOverride>())
                    .Select(ToOverrideDto).ToArray();
                return new CatalogMergedFoodDto(
                    ToDto(products[g.Key]), placements, foodOverrides);
            })
            .OrderBy(f => f.Placements.Min(p => p.DisplayOrder))
            .ThenBy(f => f.Product.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var sourceVersions = await PublishedSourceVersionsAsync(
            menus.Where(m => m.PublishedSnapshotId is not null)
                .Select(m => m.PublishedSnapshotId!.Value), ct);
        var legacy = menus.Select(m =>
        {
            var dto = ToDto(m, sourceVersions);
            return new CatalogMergedLegacyMenuDto(
                m.Id, m.Name, m.IsDefault, dto.IsPublished,
                dto.HasUnpublishedChanges, m.PublishedVersion);
        }).ToArray();

        return CatalogResult<CatalogMergedMenuDto>.Success(new CatalogMergedMenuDto(
            groups, foods, legacy,
            legacy.Any(m => m.HasUnpublishedChanges),
            legacy.Any(m => m.IsPublished)));
    }

    public async Task<CatalogResult<CatalogPublishAllResultDto>> PublishAllServingAsync(
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogPublishAllResultDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        // Same media lock as single publish: compose+snapshot for every
        // serving menu under one lock, so a picture cannot be deleted
        // between compose and the atomic flip.
        await using var mediaLock = await AcquireMediaLockAsync(scope!.TenantId, ct);

        var menus = await _db.Menus
            .Where(x => x.StoreId == scope.Store.StoreId
                && x.Status != CatalogMenuStatus.Archived)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        // Serving = default menu + every already-published menu.
        // Never-published non-default legacy menus stay internal
        // drafts: reported skipped, never silently put live.
        var serving = menus.Where(m => m.IsDefault || m.PublishedSnapshotId is not null).ToArray();
        var skipped = menus.Except(serving).ToArray();
        if (serving.Length == 0)
            return Fail<CatalogPublishAllResultDto>(
                "catalog.menu_not_published",
                "There is no menu to put live yet. Add a food first.", 404);

        // Validate EVERY serving menu before changing ANY: one broken
        // menu refuses the whole operation, nothing half-publishes.
        var plans = new List<(CatalogMenu Menu, CatalogPublishedContent? Content,
            IReadOnlyList<string> Warnings, bool Unchanged)>();
        foreach (var menu in serving)
        {
            if (await IsUnchangedLiveAsync(scope, menu, ct))
            {
                plans.Add((menu, null, Array.Empty<string>(), true));
                continue;
            }
            var composed = await ComposeForPublishAsync(scope, menu, ct);
            var problems = composed.Problems
                .DistinctBy(p => (p.Code, p.Message, p.ProductName, p.ProductId, p.MenuItemId, p.GroupId))
                .ToArray();
            if (problems.Length > 0)
                return CatalogResult<CatalogPublishAllResultDto>.FailWithProblems(
                    "catalog.publish_validation_failed",
                    $"The '{menu.Name}' menu cannot be published: "
                    + string.Join("; ", problems.Take(5).Select(p => p.Message))
                    + (problems.Length > 5 ? $"; (+{problems.Length - 5} more)" : string.Empty),
                    422, problems);
            if (await HasUnentitledNewDealAsync(scope, menu, composed.Content!, ct))
                return Fail<CatalogPublishAllResultDto>("catalog.deals_not_entitled",
                    "Your plan does not include deals, so a new deal cannot be put live. Your existing deals keep working; choose a plan under Plan & bills to add new deals.", 403);
            plans.Add((menu, composed.Content,
                composed.Warnings.Distinct(StringComparer.Ordinal).ToArray(), false));
        }

        var now = UtcNow;
        var results = new List<CatalogPublishAllMenuResultDto>();
        var toPublish = plans.Where(p => !p.Unchanged).ToArray();
        if (toPublish.Length > 0)
        {
            // ONE transaction for every snapshot + pointer flip + audit:
            // all serving menus go live together or none does. A
            // concurrent edit/publish loses on a concurrency stamp and
            // answers the standard 409 with nothing applied.
            var strategy = _db.Database.CreateExecutionStrategy();
            try
            {
                await strategy.ExecuteAsync(async () =>
                {
                    await using var tx = await _db.Database.BeginTransactionAsync(ct);
                    foreach (var (menu, content, _, _) in toPublish)
                    {
                        var snapshot = new CatalogPublishedMenu
                        {
                            Id = Guid.NewGuid(), TenantId = scope.TenantId,
                            StoreId = scope.Store.StoreId, MenuId = menu.Id,
                            PublishedVersion = menu.PublishedVersion + 1,
                            SourceDraftVersion = menu.Version,
                            Content = CatalogPublishedContentSerializer.Serialize(content!),
                            PublishedAtUtc = now, PublishedBy = ActorId
                        };
                        _db.PublishedMenus.Add(snapshot);
                        menu.PublishedSnapshotId = snapshot.Id;
                        menu.PublishedVersion = snapshot.PublishedVersion;
                        menu.PublishedAtUtc = now;
                        menu.DraftChangedAtUtc = null;
                        menu.UpdatedAtUtc = now;
                        menu.UpdatedBy = ActorId;
                        menu.ConcurrencyStamp = Guid.NewGuid();
                        StageAudit(scope.Store.StoreId, "catalog.menu_published", "menu", menu.Id,
                            $"published version {snapshot.PublishedVersion} (publish-all-serving)");
                    }
                    await StageActivityAsync(scope, "menu", "Menu put live",
                        toPublish.Length == 1 ? toPublish[0].Menu.Name : $"{toPublish.Length} menus put live together",
                        "Draft", "Live menu", isLive: true, risk: false,
                        branchId: null, branchName: null,
                        targetKind: "menu", targetQuery: null, ct,
                        batchCount: toPublish.Length);
                    await _db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                });
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
                return Fail<CatalogPublishAllResultDto>(ConcurrencyConflictCode, ConcurrencyConflictMessage, 409);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                _db.ChangeTracker.Clear();
                return Fail<CatalogPublishAllResultDto>(ConcurrencyConflictCode, ConcurrencyConflictMessage, 409);
            }
        }

        foreach (var (menu, _, _, unchanged) in plans)
            results.Add(new CatalogPublishAllMenuResultDto(
                menu.Id, menu.Name, unchanged ? "unchanged" : "published",
                menu.PublishedVersion));
        foreach (var menu in skipped)
            results.Add(new CatalogPublishAllMenuResultDto(
                menu.Id, menu.Name, "skipped_not_serving", menu.PublishedVersion));
        var warnings = plans.SelectMany(p => p.Warnings)
            .Distinct(StringComparer.Ordinal).ToArray();
        return CatalogResult<CatalogPublishAllResultDto>.Success(
            new CatalogPublishAllResultDto(results, warnings), warnings);
    }

    /// <summary>The BE-06 no-change test, shared shape with single
    /// publish: live snapshot healthy and captured this exact draft
    /// revision — republishing would only stale order codes.</summary>
    private async Task<bool> IsUnchangedLiveAsync(Scope scope, CatalogMenu menu, CancellationToken ct)
    {
        if (menu.PublishedSnapshotId is not { } liveSnapshotId) return false;
        var live = await _db.PublishedMenus.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == liveSnapshotId, ct);
        var liveContent = live is null
            ? null : CatalogPublishedContentSerializer.Deserialize(live.Content);
        return live is not null && liveContent is not null
            && live.MenuId == menu.Id && live.StoreId == scope.Store.StoreId
            && live.TenantId == scope.TenantId
            && live.SourceDraftVersion == menu.Version
            && liveContent.SourceDraftVersion == menu.Version;
    }
}
