using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Store.Contracts;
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
        Guid menuId, Guid? concurrencyStamp = null, CancellationToken ct = default)
    {
        // Branch-manager auto-live (owner 2027-01-01): a caller whose
        // catalog.manage is branch-scoped (no tenant-scope manage) may
        // republish an already-live menu only when the draft differs
        // from the live snapshot solely in their own branches' exception
        // legs — checked below against the composed draft. Everyone
        // else keeps the tenant-only publish path unchanged.
        IReadOnlyList<Guid>? branchScoped = null;
        if (_branchGuard is not null && !IsSystemCall && ActorId is not null
            && !await _branchGuard.HasTenantPermissionAsync(
                CatalogPermissionNames.Manage, fresh: true, ct))
        {
            var authorized = await _branchGuard.AuthorizedBranchIdsAsync(
                CatalogPermissionNames.Manage, ct);
            if (authorized is { Count: > 0 })
                branchScoped = authorized.Distinct().ToArray();
        }
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDto>(
            CatalogPermissionNames.Manage, fresh: true, ct, branchIds: branchScoped);
        if (failure is not null) return failure;
        // Assign/delete race lock: publishing freezes the draft's
        // picture URLs into the live snapshot, so compose + snapshot
        // save run under the same per-tenant media lock the delete
        // path scans under — a picture cannot be deleted between
        // compose reading it and the snapshot landing.
        await using var mediaLock = await AcquireMediaLockAsync(scope!.TenantId, ct);
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null)
            return Fail<CatalogMenuDto>("catalog.not_found", "Menu was not found.", 404);
        if (CheckStamp<CatalogMenuDto>(concurrencyStamp, menu.ConcurrencyStamp) is { } stale)
            return stale;
        if (menu.Status == CatalogMenuStatus.Archived)
            return Fail<CatalogMenuDto>("catalog.menu_archived", "An archived menu cannot be published.", 409);

        // BE-06 no-change shortcut: the live snapshot already captured this
        // exact draft revision (and is healthy) — republishing would mint a
        // new PublishedVersion, staling every outstanding public order code,
        // for byte-identical content. Answer the current state instead: no
        // snapshot row, no version bump, no audit. The serving warning is
        // still computed — shadowing honesty does not depend on new content.
        CatalogPublishedContent? liveContent = null;
        if (menu.PublishedSnapshotId is { } liveSnapshotId)
        {
            var live = await _db.PublishedMenus.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == liveSnapshotId, ct);
            liveContent = live is null ? null
                : CatalogPublishedContentSerializer.Deserialize(live.Content);
            if (live is not null && liveContent is not null
                && live.MenuId == menu.Id && live.StoreId == scope!.Store.StoreId
                && live.TenantId == scope.TenantId
                && live.SourceDraftVersion == menu.Version
                && liveContent.SourceDraftVersion == menu.Version)
            {
                var serving = await ServingWarningAsync(scope, menu, liveContent.BranchIds, ct);
                var current = await ToDtoAsync(menu, ct);
                return CatalogResult<CatalogMenuDto>.Success(
                    current with { ServingWarning = serving },
                    serving is null ? Array.Empty<string>() : new[] { serving });
            }
        }

        if (branchScoped is not null
            && (liveContent is null
                || (liveContent.BranchIds.Count > 0
                    && !liveContent.BranchIds.Intersect(branchScoped).Any())))
            return Fail<CatalogMenuDto>(ForbiddenCode, ForbiddenMessage, 403);

        var composed = await ComposeForPublishAsync(scope!, menu, ct);
        if (branchScoped is not null
            && (composed.Content is null
                || !OnlyOwnBranchExceptionsChanged(liveContent!, composed.Content, branchScoped)))
            return Fail<CatalogMenuDto>(ForbiddenCode, ForbiddenMessage, 403);
        // A product placed in several sections reports each of its problems
        // once per placement; the merchant reads distinct problems.
        var problems = composed.Problems
            .DistinctBy(problem => (problem.Code, problem.Message, problem.ProductName, problem.ProductId, problem.MenuItemId, problem.GroupId))
            .ToArray();
        var publishWarnings = composed.Warnings.Distinct(StringComparer.Ordinal).ToArray();
        if (problems.Length > 0)
            return CatalogResult<CatalogMenuDto>.FailWithProblems(
                "catalog.publish_validation_failed",
                "The menu cannot be published: "
                + string.Join("; ", problems.Take(5).Select(problem => problem.Message))
                + (problems.Length > 5 ? $"; (+{problems.Length - 5} more)" : string.Empty),
                422, problems);

        // catalog.deals (owner 2026-12-20): publishing a deal that is
        // not already in the live snapshot is publishing a NEW deal
        // and needs the entitlement. A menu whose deals are all
        // already live republishes freely (grandfathered), so a
        // downgrade never blocks ordinary menu edits.
        if (await HasUnentitledNewDealAsync(scope!, menu, composed.Content!, ct))
            return Fail<CatalogMenuDto>("catalog.deals_not_entitled",
                "Your plan does not include deals, so a new deal cannot be put live. Your existing deals keep working; choose a plan under Plan & bills to add new deals.", 403);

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
                // Phase 4 (D5d): the draft now IS what is live — the
                // divergence stamp (or legacy unknown-age sentinel) clears
                // in the same transaction as the pointer flip, so the next
                // edit stamps a fresh, true age.
                menu.DraftChangedAtUtc = null;
                menu.UpdatedAtUtc = now;
                menu.UpdatedBy = ActorId;
                menu.ConcurrencyStamp = Guid.NewGuid();
                StageAudit(scope.Store.StoreId, "catalog.menu_published", "menu", menu.Id,
                    $"published version {snapshot.PublishedVersion}");
                await StageActivityAsync(scope, "menu", "Menu put live",
                    menu.Name, "Draft", "Live menu", isLive: true, risk: false,
                    branchId: null, branchName: null,
                    targetKind: "menu", targetQuery: null, ct);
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
        // BE-01: say plainly when this publish will not be what customers
        // see (another published menu wins primary selection). The warning
        // rides its own DTO field; Warnings keeps the zero-price/dead-override
        // advisories, and the result-level list carries both.
        var servingWarning = await ServingWarningAsync(
            scope, menu, composed.Content!.BranchIds, ct);
        var resultWarnings = servingWarning is null
            ? publishWarnings
            : publishWarnings.Append(servingWarning).ToArray();
        return CatalogResult<CatalogMenuDto>.Success(
            dto with
            {
                Warnings = publishWarnings.Length > 0 ? publishWarnings : null,
                ServingWarning = servingWarning
            },
            resultWarnings);
    }

    /// <summary>Branch-manager publish guard: true only when the composed
    /// draft equals the live snapshot once the caller's own branches'
    /// exception legs (item override, size price, choice price) are
    /// stripped from both. Any structure change, another branch's
    /// pending exception, or an assignment change survives the strip
    /// and answers false. SourceDraftVersion is the one ignored field —
    /// the manager's own exception saves bumped it.</summary>
    private static bool OnlyOwnBranchExceptionsChanged(
        CatalogPublishedContent live, CatalogPublishedContent draft,
        IReadOnlyCollection<Guid> ownBranchIds)
    {
        CatalogPublishedItem Strip(CatalogPublishedItem item) => item with
        {
            BranchOverrides = item.BranchOverrides
                .Where(x => !ownBranchIds.Contains(x.BranchId)).ToArray(),
            Variants = item.Variants.Select(v => v with
            {
                BranchPrices = (v.BranchPrices ?? Array.Empty<CatalogPublishedBranchPrice>())
                    .Where(x => !ownBranchIds.Contains(x.BranchId)).ToArray()
            }).ToArray(),
            ModifierGroups = item.ModifierGroups.Select(g => g with
            {
                Modifiers = g.Modifiers.Select(m => m with
                {
                    BranchPriceDeltas = (m.BranchPriceDeltas
                            ?? Array.Empty<CatalogPublishedBranchPriceDelta>())
                        .Where(x => !ownBranchIds.Contains(x.BranchId)).ToArray()
                }).ToArray()
            }).ToArray()
        };
        string Normalized(CatalogPublishedContent content)
            => CatalogPublishedContentSerializer.Serialize(content with
            {
                SourceDraftVersion = 0,
                Sections = content.Sections.Select(s => s with
                {
                    Items = s.Items.Select(Strip).ToArray()
                }).ToArray(),
                UnsectionedItems = content.UnsectionedItems.Select(Strip).ToArray()
            });
        return Normalized(live) == Normalized(draft);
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
        Guid menuId, Guid? concurrencyStamp = null, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null)
            return Fail<CatalogMenuDto>("catalog.not_found", "Menu was not found.", 404);
        if (CheckStamp<CatalogMenuDto>(concurrencyStamp, menu.ConcurrencyStamp) is { } stale)
            return stale;
        if (menu.PublishedSnapshotId is null)
            return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(menu, ct));

        menu.PublishedSnapshotId = null;
        menu.PublishedAtUtc = null;
        // Phase 4 (D5d): taking the menu offline makes the whole draft
        // unpublished, so a clean menu stamps the moment it went offline
        // (how long the not-yet-live menu has been waiting). A menu that
        // already carried unpublished changes keeps its earlier stamp —
        // those changes are still unpublished — and the legacy
        // unknown-age sentinel is preserved, never replaced by a younger
        // invented age.
        menu.DraftChangedAtUtc ??= UtcNow;
        menu.UpdatedAtUtc = UtcNow;
        menu.UpdatedBy = ActorId;
        menu.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(scope!.Store.StoreId, "catalog.menu_unpublished", "menu", menu.Id,
            $"was published version {menu.PublishedVersion}");
        await StageActivityAsync(scope!, "menu", "Menu taken offline",
            menu.Name, "Live menu", "Offline", isLive: false, risk: true,
            branchId: null, branchName: null,
            targetKind: "menu", targetQuery: null, ct);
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
    /// BE-01 serving honesty: will THIS menu be the primary serving menu —
    /// the resolver's selection (default first, then display order, branch
    /// assignment honoured per branch) — in every branch context, or is it
    /// shadowed by another published menu? Null when it serves everywhere it
    /// applies; otherwise a plain-words warning naming the shadowing menu.
    /// This changes NO serving behaviour (the multi-menu model is an owner
    /// decision, held) — it only stops a publish (M-4: or a later detail /
    /// list read) from silently changing nothing for customers.
    /// Corrupt/missing snapshots of other menus do not shadow (the resolver
    /// skips them too). <paramref name="menuBranchIds"/> is the branch
    /// assignment of the snapshot being judged (the just-composed content on
    /// publish, the live snapshot's on a read) — never the draft assignment,
    /// which customers do not see until a republish.
    /// </summary>
    private async Task<string?> ServingWarningAsync(
        Scope scope, CatalogMenu menu, IReadOnlyList<Guid> menuBranchIds, CancellationToken ct)
    {
        var warnings = await ServingWarningsAsync(scope, ct,
            new Dictionary<Guid, (CatalogMenu Menu, IReadOnlyList<Guid> BranchIds)>
            {
                [menu.Id] = (menu, menuBranchIds)
            });
        return warnings.GetValueOrDefault(menu.Id);
    }

    /// <summary>M-4 read path: the serving warning for one published menu,
    /// judged from its LIVE snapshot. Null when the menu is unpublished,
    /// archived, or its snapshot is missing/corrupt/foreign (it then does
    /// not read as published at all — BE-07 — so there is nothing serving
    /// to warn about).</summary>
    private async Task<string?> ServingWarningForReadAsync(
        Scope scope, CatalogMenu menu, CancellationToken ct)
    {
        if (menu.PublishedSnapshotId is not { } snapshotId
            || menu.Status != CatalogMenuStatus.Draft)
            return null;
        var snapshot = await _db.PublishedMenus.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == snapshotId
                && x.TenantId == scope.TenantId && x.StoreId == scope.Store.StoreId, ct);
        if (snapshot is null || snapshot.MenuId != menu.Id) return null;
        var content = CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
        if (content is null || content.SourceDraftVersion != snapshot.SourceDraftVersion)
            return null;
        return await ServingWarningAsync(scope, menu, content.BranchIds, ct);
    }

    private static readonly IReadOnlyDictionary<Guid, string?> EmptyServingWarnings
        = new Dictionary<Guid, string?>();

    /// <summary>The batched core behind every serving warning (publish,
    /// detail, list): ONE candidate query, ONE snapshot batch, ONE branch
    /// list, then the warning for every usable published menu — the list
    /// read never pays a per-menu round trip. Overrides pin a menu's branch
    /// assignment (and include a just-published menu the candidate query
    /// might not see yet) exactly as the single-menu path always did.</summary>
    private async Task<IReadOnlyDictionary<Guid, string?>> ServingWarningsAsync(
        Scope scope, CancellationToken ct,
        IReadOnlyDictionary<Guid, (CatalogMenu Menu, IReadOnlyList<Guid> BranchIds)>? overrides = null)
    {
        var candidates = await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.StoreId == scope.Store.StoreId
                && x.PublishedSnapshotId != null && x.Status == CatalogMenuStatus.Draft)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        if (overrides is not null)
            foreach (var (id, pinned) in overrides)
                if (candidates.All(x => x.Id != id)) candidates.Add(pinned.Menu);
        var snapshotIds = candidates
            .Where(x => x.PublishedSnapshotId is not null)
            .Select(x => x.PublishedSnapshotId!.Value).Distinct().ToArray();
        var snapshots = snapshotIds.Length == 0
            ? new Dictionary<Guid, CatalogPublishedMenu>()
            : await _db.PublishedMenus.IgnoreQueryFilters().AsNoTracking()
                .Where(x => snapshotIds.Contains(x.Id)
                    && x.TenantId == scope.TenantId && x.StoreId == scope.Store.StoreId)
                .ToDictionaryAsync(x => x.Id, ct);
        var usable = new List<(CatalogMenu Menu, IReadOnlyList<Guid> BranchIds)>();
        foreach (var candidate in candidates)
        {
            if (overrides is not null && overrides.TryGetValue(candidate.Id, out var pinned))
            {
                usable.Add((candidate, pinned.BranchIds));
                continue;
            }
            if (candidate.PublishedSnapshotId is not { } candidateSnapshotId
                || !snapshots.TryGetValue(candidateSnapshotId, out var snapshot)
                || snapshot.MenuId != candidate.Id)
                continue;
            var content = CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
            if (content is null) continue;
            usable.Add((candidate, content.BranchIds));
        }
        // Re-sort: a guard-appended override may have disturbed selection order.
        usable = usable.OrderByDescending(x => x.Menu.IsDefault)
            .ThenBy(x => x.Menu.DisplayOrder).ThenBy(x => x.Menu.CreatedAtUtc)
            .ThenBy(x => x.Menu.Id).ToList();

        var branches = _branches is null
            ? Array.Empty<CoreKit.Store.Contracts.StoreBranchSummary>()
            : (await _branches.ListBranchesAsync(scope.TenantId, ct))
                .Where(b => b.StoreId == scope.Store.StoreId
                    && b.Status == CoreKit.Store.Contracts.StoreBranchStatus.Active).ToArray();

        CatalogMenu? PrimaryFor(Guid? branchId) => usable
            .FirstOrDefault(x => branchId is null
                || x.BranchIds.Count == 0 || x.BranchIds.Contains(branchId.Value)).Menu;

        var warnings = new Dictionary<Guid, string?>();
        foreach (var (menu, _) in usable)
        {
            if (branches.Length == 0)
            {
                var primary = PrimaryFor(null);
                warnings[menu.Id] = primary is not null && primary.Id != menu.Id
                    ? $"Customers mainly see the '{primary.Name}' menu — this menu is published but is not the main menu customers are shown."
                    : null;
                continue;
            }
            var servedBranches = branches.Count(b => PrimaryFor(b.BranchId)?.Id == menu.Id);
            if (servedBranches == branches.Length)
            {
                warnings[menu.Id] = null;
                continue;
            }
            var shadow = branches
                .Select(b => PrimaryFor(b.BranchId))
                .FirstOrDefault(m => m is not null && m.Id != menu.Id);
            warnings[menu.Id] = servedBranches == 0
                ? shadow is not null
                    ? $"Customers mainly see the '{shadow.Name}' menu — this menu is published but customers are not shown it at any branch."
                    : "This menu is published but customers are not shown it at any branch."
                : shadow is not null
                    ? $"Customers at some branches mainly see the '{shadow.Name}' menu — this menu is shown only at {servedBranches} of {branches.Length} branches."
                    : $"This menu is shown only at {servedBranches} of {branches.Length} branches.";
        }
        return warnings;
    }

    /// <summary>
    /// The pre-publish check (Menu Builder 2026-12-16): composes exactly
    /// what a publish would compose and answers its problems (linked to
    /// the records to fix), warnings and summary counts — with NO state
    /// change. Publish remains the explicit operation; its failure keeps
    /// the previous live snapshot, which the dialog states plainly.
    /// Counts are the draft's plain totals (labelled as such in the
    /// contract), not sellable totals: categories on the menu including
    /// turned-off ones, every placement, and distinct deal foods placed
    /// including turned-off deals.
    /// </summary>
    public async Task<CatalogResult<CatalogPublishCheckDto>> GetPublishCheckAsync(
        Guid menuId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogPublishCheckDto>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null)
            return Fail<CatalogPublishCheckDto>("catalog.not_found", "Menu was not found.", 404);
        if (menu.Status == CatalogMenuStatus.Archived)
            return Fail<CatalogPublishCheckDto>(
                "catalog.menu_archived", "An archived menu cannot be published.", 409);

        var composed = await ComposeForPublishAsync(scope!, menu, ct);
        var problems = composed.Problems
            .DistinctBy(problem => (problem.Code, problem.Message, problem.ProductName,
                problem.ProductId, problem.MenuItemId, problem.GroupId))
            .ToList();
        // catalog.deals: warn in the check exactly where publish
        // would refuse — a not-yet-live deal without the entitlement.
        if (composed.Content is not null
            && await HasUnentitledNewDealAsync(scope!, menu, composed.Content, ct))
            problems.Add(new CatalogPublishProblemDto(
                "catalog.deals_not_entitled",
                "Your plan does not include deals, so a new deal on this menu cannot be put live. Your existing deals keep working."));
        var warnings = composed.Warnings.Distinct(StringComparer.Ordinal).ToArray();
        var sectionCount = await _db.MenuSections.CountAsync(x => x.MenuId == menu.Id, ct);
        var itemProductIds = await _db.MenuItems.AsNoTracking()
            .Where(x => x.MenuId == menu.Id).Select(x => x.ProductId).ToListAsync(ct);
        var distinctProductIds = itemProductIds.Distinct().ToArray();
        var dealCount = distinctProductIds.Length == 0
            ? 0
            : await _db.Products.AsNoTracking()
                .CountAsync(x => distinctProductIds.Contains(x.Id) && x.IsDeal, ct);
        var dto = await ToDtoAsync(menu, ct);
        // Phase 4 (D5d): the change-summary — the composed draft diffed
        // against the live snapshot under this same View permission and
        // tenant/store scope. No usable live snapshot = every composed
        // food/group Added (customers see nothing from this menu yet).
        var (changes, totalChanges) = composed.Content is null
            ? (Array.Empty<CatalogPublishChangeDto>(), 0)
            : DiffForPublish(composed.Content,
                await LiveContentForDiffAsync(scope!, menu, ct),
                await BranchNamesForDiffAsync(scope!, ct));
        return CatalogResult<CatalogPublishCheckDto>.Success(new CatalogPublishCheckDto(
            problems, warnings, sectionCount, itemProductIds.Count, dealCount,
            dto.HasUnpublishedChanges, dto.IsPublished,
            changes, totalChanges, dto.DraftChangedAtUtc));
    }

    /// <summary>True when the composed menu would put a deal live
    /// that is not already in the menu's live snapshot AND the plan
    /// lacks catalog.deals. Deals already live are grandfathered;
    /// a first publish (no live snapshot) treats every deal as new.
    /// An unreadable live snapshot proves nothing, so its deals count
    /// as new (fail closed).</summary>
    private async Task<bool> HasUnentitledNewDealAsync(
        Scope scope, CatalogMenu menu, CatalogPublishedContent composed, CancellationToken ct)
    {
        var composedDealIds = composed.Sections.SelectMany(x => x.Items)
            .Concat(composed.UnsectionedItems)
            .Where(x => x.IsDeal).Select(x => x.ProductId).Distinct().ToArray();
        if (composedDealIds.Length == 0) return false;
        var liveDealIds = new HashSet<Guid>();
        if (menu.PublishedSnapshotId is { } liveSnapshotId)
        {
            var live = await _db.PublishedMenus.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == liveSnapshotId
                    && x.MenuId == menu.Id && x.StoreId == scope.Store.StoreId
                    && x.TenantId == scope.TenantId, ct);
            var liveContent = live is null
                ? null
                : CatalogPublishedContentSerializer.Deserialize(live.Content);
            if (liveContent is not null)
                liveDealIds = liveContent.Sections.SelectMany(x => x.Items)
                    .Concat(liveContent.UnsectionedItems)
                    .Where(x => x.IsDeal).Select(x => x.ProductId).ToHashSet();
        }
        if (composedDealIds.All(liveDealIds.Contains)) return false;
        return !await HasEntitlementAsync(StoreFeatureKeys.CatalogDeals, ct);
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
    private async Task<(CatalogPublishedContent? Content, IReadOnlyList<CatalogPublishProblemDto> Problems, IReadOnlyList<string> Warnings)> ComposeForPublishAsync(
        Scope scope, CatalogMenu menu, CancellationToken ct)
    {
        var problems = new List<CatalogPublishProblemDto>();
        var warnings = new List<string>();
        // OB-02: the tenant-filtered sets below (Products, ModifierGroups
        // via GroupsByProductAsync) opt out of the ambient tenant filter —
        // every predicate already scopes by this menu/store/product ids,
        // and the explicit-tenant menu-summary read composes through here
        // before any tenant claim exists. Ambient callers see no change.
        var sections = await _db.MenuSections.AsNoTracking().Where(x => x.MenuId == menu.Id)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct);
        var items = await _db.MenuItems.AsNoTracking().Where(x => x.MenuId == menu.Id)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id).ToListAsync(ct);
        var productIds = items.Select(x => x.ProductId).Distinct().ToArray();
        var products = await _db.Products.IgnoreQueryFilters().AsNoTracking()
            .Where(x => productIds.Contains(x.Id) && x.StoreId == scope.Store.StoreId)
            .ToDictionaryAsync(x => x.Id, ct);
        var variants = await _db.ProductVariants.AsNoTracking()
            .Where(x => productIds.Contains(x.ProductId) && x.IsActive)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct);
        // Reusable groups (2026-12-16): composition through assignments
        // (+ legacy origin fallback), active groups only.
        var groupsByProduct = await GroupsByProductAsync(productIds, activeOnly: true, ct);
        var groups = groupsByProduct.Values.SelectMany(x => x)
            .GroupBy(g => g.Id).Select(g => g.First()).ToArray();
        // Branch choice prices freeze per choice (2026-12-16): every
        // branch override for the included choices, one batched query.
        var modifierIds = groups.SelectMany(g => g.Modifiers)
            .Where(m => m.IsActive).Select(m => m.Id).Distinct().ToArray();
        var branchPriceDeltas = modifierIds.Length == 0
            ? new Dictionary<Guid, IReadOnlyList<CatalogPublishedBranchPriceDelta>>()
            : (await _db.BranchModifierOverrides.AsNoTracking()
                .Where(x => modifierIds.Contains(x.ModifierId))
                .OrderBy(x => x.BranchId).ToListAsync(ct))
                .GroupBy(x => x.ModifierId)
                .ToDictionary(g => g.Key,
                    g => (IReadOnlyList<CatalogPublishedBranchPriceDelta>)g
                        .Select(x => new CatalogPublishedBranchPriceDelta(
                            x.BranchId, x.PriceDelta)).ToArray());
        // Branch size prices freeze per size (Q-09): every branch override
        // for the included sizes, one batched query.
        var variantIds = variants.Select(v => v.Id).ToArray();
        var branchVariantPrices = variantIds.Length == 0
            ? new Dictionary<Guid, IReadOnlyList<CatalogPublishedBranchPrice>>()
            : (await _db.BranchVariantOverrides.AsNoTracking()
                .Where(x => variantIds.Contains(x.VariantId))
                .OrderBy(x => x.BranchId).ToListAsync(ct))
                .GroupBy(x => x.VariantId)
                .ToDictionary(g => g.Key,
                    g => (IReadOnlyList<CatalogPublishedBranchPrice>)g
                        .Select(x => new CatalogPublishedBranchPrice(
                            x.BranchId, x.Price)).ToArray());
        var itemIds = items.Select(x => x.Id).ToArray();
        var overrides = await _db.BranchItemOverrides.AsNoTracking()
            .Where(x => itemIds.Contains(x.MenuItemId)).ToListAsync(ct);
        var branchIds = await MenuBranchIdsAsync(menu.Id, ct);
        // The branches this menu could serve: its assignment when narrowed,
        // else every branch of the store (through Store's resolver — Catalog
        // never reads Store tables). Unknown/empty means branch reality
        // cannot be proven, and sellable judgement stays permissive there.
        var storeBranches = _branches is null
            ? Array.Empty<CoreKit.Store.Contracts.StoreBranchSummary>()
            : (await _branches.ListBranchesAsync(scope.TenantId, ct))
                .Where(b => b.StoreId == scope.Store.StoreId).ToArray();
        var branchNames = storeBranches.ToDictionary(b => b.BranchId, b => b.Name);
        var relevantBranchIds = branchIds.Count > 0
            ? branchIds
            : storeBranches
                .Where(b => b.Status == CoreKit.Store.Contracts.StoreBranchStatus.Active)
                .Select(b => b.BranchId).ToArray();

        // Deal (2026-12-15): compositions of the menu's deal products,
        // the component products themselves (they need not be placed on
        // this menu), and their active variants for the publish-frozen
        // payable component price (FQA-016: the cheapest variant leg is
        // only the fallback when the component has no base price).
        // Three batched queries, only when a deal is placed.
        var dealProductIds = products.Values.Where(x => x.IsDeal).Select(x => x.Id).ToArray();
        var dealComponentRows = dealProductIds.Length == 0
            ? new List<CatalogDealComponent>()
            : await _db.DealComponents.AsNoTracking()
                .Where(x => dealProductIds.Contains(x.DealProductId))
                .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id).ToListAsync(ct);
        var componentIds = dealComponentRows.Select(x => x.ComponentProductId).Distinct().ToArray();
        var componentProducts = componentIds.Length == 0
            ? new Dictionary<Guid, CatalogProduct>()
            : await _db.Products.IgnoreQueryFilters().AsNoTracking()
                .Where(x => componentIds.Contains(x.Id) && x.StoreId == scope.Store.StoreId)
                .ToDictionaryAsync(x => x.Id, ct);
        var componentVariantPrices = componentIds.Length == 0
            ? new Dictionary<Guid, decimal>()
            : (await _db.ProductVariants.AsNoTracking()
                .Where(x => componentIds.Contains(x.ProductId) && x.IsActive)
                .Select(x => new { x.ProductId, x.Price }).ToListAsync(ct))
                .GroupBy(x => x.ProductId)
                .ToDictionary(g => g.Key, g => g.Min(x => x.Price));
        var componentsByDeal = dealComponentRows.GroupBy(x => x.DealProductId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CatalogDealComponent>)g.ToArray());

        var variantsByProduct = variants.GroupBy(v => v.ProductId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CatalogProductVariant>)g.ToArray());
        // (groupsByProduct already composed through assignments above.)
        var overridesByItem = overrides.GroupBy(o => o.MenuItemId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<CatalogBranchItemOverride>)g.ToArray());

        var sellableCount = 0;
        CatalogPublishedItem? ComposeItem(CatalogMenuItem item)
        {
            if (!products.TryGetValue(item.ProductId, out var product) || !product.IsActive)
                return null;
            var productVariants = variantsByProduct.GetValueOrDefault(item.ProductId)
                ?? Array.Empty<CatalogProductVariant>();
            var productGroups = groupsByProduct.GetValueOrDefault(item.ProductId)
                ?? Array.Empty<CatalogModifierGroup>();
            var itemOverrides = overridesByItem.GetValueOrDefault(item.Id)
                ?? Array.Empty<CatalogBranchItemOverride>();

            // BE-05/QA-05 sellable definition: available, offered on at least
            // one channel, and not branch-unavailable at every branch this
            // menu could serve. Only SELLABLE items can block the publish
            // (missing price, unsatisfiable modifiers) — one sold-out
            // unpriced dish must not block every republish of the menu. A
            // non-sellable item still freezes into the snapshot (flagged as
            // it is); making it sellable is a draft edit + republish, which
            // validates then.
            var branchUnavailableEverywhere = relevantBranchIds.Count > 0
                && relevantBranchIds.All(branchId => itemOverrides.Any(
                    o => o.BranchId == branchId && !o.IsAvailable));
            var sellable = item.IsAvailable
                && (item.DineIn || item.Takeaway || item.WhatsAppOrdering || item.Delivery)
                && !branchUnavailableEverywhere;
            if (sellable) sellableCount++;

            // Deal (2026-12-15; FQA-016): freeze the composition with
            // each component's PAYABLE unit price — the admin preview's
            // semantics, conservative so savings never overstate: the
            // the lower of the base price and the lowest active variant price,
            // then the component's own product discount applied (null
            // leg = unknown, savings then read unknown). Preferring the
            // variant leg and ignoring the discount froze Rs700 for a
            // Rs500-base/10%-off component and claimed "Save Rs350"
            // where the genuine saving was Rs100. A deal
            // never freezes sizes/add-on groups. Structural problems
            // (composition missing/short, a component gone or itself a
            // deal) block publish outright — the snapshot must never
            // carry a bundle that does not add up. An INACTIVE component
            // blocks only a sellable deal (the BE-05 definition above: a
            // sold-out deal must not block every republish; it freezes
            // flagged unavailable and the live check keeps it Finished).
            IReadOnlyList<CatalogPublishedDealComponent>? frozenComponents = null;
            if (product.IsDeal)
            {
                var rows = componentsByDeal.GetValueOrDefault(item.ProductId)
                    ?? Array.Empty<CatalogDealComponent>();
                var frozen = new List<CatalogPublishedDealComponent>();
                foreach (var row in rows)
                {
                    if (!componentProducts.TryGetValue(row.ComponentProductId, out var component))
                    {
                        problems.Add(new CatalogPublishProblemDto(
                            "catalog.publish_deal_component_missing",
                            $"'{product.Name}' is a deal containing a food that no longer exists in this store — fix the deal before publishing.",
                            product.Name, product.Id, item.Id));
                        continue;
                    }
                    if (component.IsDeal)
                    {
                        problems.Add(new CatalogPublishProblemDto(
                            "catalog.publish_deal_component_is_deal",
                            $"'{product.Name}' contains '{component.Name}', which is itself a deal — a deal can only contain regular foods.",
                            product.Name, product.Id, item.Id));
                        continue;
                    }
                    if (sellable && !component.IsActive)
                        problems.Add(new CatalogPublishProblemDto(
                            "catalog.publish_deal_component_unavailable",
                            $"'{product.Name}' contains '{component.Name}', which is turned off — turn it back on, take it out of the deal, or mark the deal sold out before publishing.",
                            product.Name, product.Id, item.Id));
                    // Lower of base and cheapest variant: a sized
                    // component charges the variant leg (base ignored),
                    // an unsized one the base — the lower of the two
                    // never overstates either way (base 700 / Small 500
                    // must freeze 500, base 500 / Large 700 freezes 500).
                    decimal? componentLeg = component.BasePrice;
                    if (componentVariantPrices.TryGetValue(component.Id, out var cheapestVariant)
                        && (componentLeg is null || cheapestVariant < componentLeg))
                        componentLeg = cheapestVariant;
                    frozen.Add(new CatalogPublishedDealComponent(
                        component.Id, component.Name, row.Quantity,
                        componentLeg is { } leg
                            ? CatalogPricing.ApplyDiscount(leg, component.DiscountEnabled,
                                component.DiscountType, component.DiscountValue)
                            : null));
                }
                if (frozen.Sum(c => c.Quantity) < MinDealTotalQuantity)
                    problems.Add(new CatalogPublishProblemDto(
                        "catalog.publish_deal_too_small",
                        $"'{product.Name}' is a deal with fewer than 2 items inside — add foods to the deal before publishing.",
                        product.Name, product.Id, item.Id));
                if (sellable && (productVariants.Count > 0 || productGroups.Count > 0))
                    problems.Add(new CatalogPublishProblemDto(
                        "catalog.publish_deal_has_sizes_or_extras",
                        $"'{product.Name}' is a deal but has sizes or add-on groups — deals have none. Remove them before publishing.",
                        product.Name, product.Id, item.Id));
                frozenComponents = frozen;
            }

            // Priceability: some leg prices the item — a branch override counts
            // only for its branch, so the store-level legs or a variant must
            // carry a price for the item to be sellable at all. Deliberate
            // divergence (D-078/N-1): an item priced ONLY by a branch override
            // can never publish, even though the resolver would price it for
            // that branch — publish is the gate, and it requires a store-level
            // leg or a variant; the failure direction is closed, never open.
            var hasPrice = item.Price is not null || product.BasePrice is not null
                || productVariants.Count > 0;
            if (sellable && !hasPrice)
                problems.Add(new CatalogPublishProblemDto(
                    "catalog.publish_item_no_price",
                    $"'{product.Name}' has no price — set a product, menu-item or variant price before publishing.",
                    product.Name, product.Id, item.Id));

            if (sellable)
            {
                // Zero-price WARNING (N-19): a zero-priced variant counts as a
                // price leg above, so an item can publish orderable at 0.00 —
                // sometimes genuinely free, sometimes a price not yet entered.
                // The gate does NOT block on it; it warns.
                foreach (var variant in productVariants.Where(v => v.Price == 0m))
                    warnings.Add($"'{product.Name}' variant '{variant.Name}' is priced at 0 — it will be orderable for free. Confirm the price was entered.");
                if (productVariants.Count == 0 && (item.Price ?? product.BasePrice) == 0m)
                    warnings.Add($"'{product.Name}' is priced at 0 — it will be orderable for free. Confirm the price was entered.");
                // BE-04b: a zero BRANCH override price is the same free-item
                // trap at one branch — warn with the branch named.
                foreach (var branchOverride in itemOverrides.Where(
                             o => o.Price == 0m && o.IsAvailable && productVariants.Count == 0))
                    warnings.Add($"'{product.Name}' is priced at 0 at branch '{branchNames.GetValueOrDefault(branchOverride.BranchId, "one branch")}' — it will be orderable for free there. Confirm the price was entered.");
                // BE-04a: a branch price set before sizes existed is DEAD once
                // variants price the item (variant price replaces every leg) —
                // say so instead of letting the merchant trust it.
                foreach (var branchOverride in itemOverrides.Where(
                             o => o.Price is not null && productVariants.Count > 0))
                    warnings.Add($"'{product.Name}' has a branch price at '{branchNames.GetValueOrDefault(branchOverride.BranchId, "one branch")}' that no longer applies — sizes keep their own price at every branch.");
            }

            var frozenGroups = new List<CatalogPublishedModifierGroup>();
            foreach (var group in productGroups)
            {
                var activeModifiers = group.Modifiers.Where(m => m.IsActive)
                    .OrderBy(m => m.DisplayOrder).ThenBy(m => m.Name).ThenBy(m => m.Id).ToArray();
                if (activeModifiers.Length == 0)
                {
                    if (sellable)
                        problems.Add(new CatalogPublishProblemDto(
                            "catalog.publish_modifier_group_no_choices",
                            $"'{product.Name}' modifier group '{group.Name}' has no active choices.",
                            product.Name, product.Id, item.Id, group.Id));
                    continue;
                }
                if (group.MinSelections > activeModifiers.Length)
                {
                    if (sellable)
                        problems.Add(new CatalogPublishProblemDto(
                            "catalog.publish_modifier_group_unsatisfiable",
                            $"'{product.Name}' modifier group '{group.Name}' requires at least {group.MinSelections} selections but offers only {activeModifiers.Length} active choices.",
                            product.Name, product.Id, item.Id, group.Id));
                    // An unsatisfiable group never freezes: a snapshot group a
                    // customer cannot satisfy would break ordering for the
                    // item the moment it becomes sellable in a later snapshot
                    // composition — and that composition re-validates anyway.
                    continue;
                }
                frozenGroups.Add(new CatalogPublishedModifierGroup(
                    group.Id, group.Name, group.IsRequired,
                    group.MinSelections, group.MaxSelections,
                    activeModifiers.Select(m => new CatalogPublishedModifier(
                        m.Id, m.Name, m.PriceDelta,
                        branchPriceDeltas.GetValueOrDefault(m.Id))).ToArray()));
            }

            return new CatalogPublishedItem(
                item.Id, product.Id, product.Name, item.Description ?? product.Description, product.ImageUrl,
                item.Price, product.BasePrice, product.Currency,
                item.IsAvailable, item.DineIn, item.Takeaway, item.WhatsAppOrdering, item.Delivery,
                // A deal freezes no sizes/add-on groups, whatever draft
                // rows exist (publish refuses a sellable one above).
                product.IsDeal
                    ? Array.Empty<CatalogPublishedVariant>()
                    : productVariants.Select(v => new CatalogPublishedVariant(
                        v.Id, v.Name, v.Price,
                        branchVariantPrices.GetValueOrDefault(v.Id))).ToArray(),
                product.IsDeal
                    ? Array.Empty<CatalogPublishedModifierGroup>()
                    : frozenGroups,
                (overridesByItem.GetValueOrDefault(item.Id) ?? Array.Empty<CatalogBranchItemOverride>())
                    .Select(o => new CatalogPublishedBranchOverride(o.BranchId, o.Price, o.IsAvailable, o.SoldOutUntilUtc)).ToArray(),
                // B-24: the product's prep notes freeze with the snapshot so
                // the kitchen projection of a placed order never reads live
                // draft state.
                product.PrepNotes,
                // Product-wise discount (2026-12-15): frozen from the
                // product — public/staff projections and order validation
                // price from this triple, never the draft row.
                product.DiscountEnabled, product.DiscountType, product.DiscountValue,
                // Deal (2026-12-15): composition frozen as composed
                // above. FQA-016: only this freeze stamps the payable
                // marker, and only on deals — pre-fix snapshots have no
                // marker and their savings claim stays suppressed until
                // republish (see CatalogPublishedItem).
                product.IsDeal, frozenComponents,
                DealComponentPricesPayable: product.IsDeal,
                SoldOutUntilUtc: item.SoldOutUntilUtc);
        }

        var frozenSections = new List<CatalogPublishedSection>();
        var sectionIds = sections.Select(s => s.Id).ToHashSet();
        foreach (var section in sections.Where(s => s.IsActive))
        {
            var frozenItems = items.Where(i => i.SectionId == section.Id)
                .Select(ComposeItem).OfType<CatalogPublishedItem>().ToArray();
            if (frozenItems.Length > 0)
                frozenSections.Add(new CatalogPublishedSection(
                    section.Id, section.Name, section.DisplayOrder, frozenItems,
                    section.ShowFrom, section.ShowTo));
        }
        var unsectioned = items.Where(i => i.SectionId is null || !sectionIds.Contains(i.SectionId.Value))
            .Select(ComposeItem).OfType<CatalogPublishedItem>().ToArray();
        // Items in INACTIVE sections are excluded from the snapshot entirely
        // (composition, decision 4): they are in neither list above — the
        // sectioned loop only walks active sections. (An item whose section id
        // names no section of this menu cannot exist through the service; the
        // unsectioned predicate's second leg is defensive only.)

        // D-076(5) requires "≥1 sellable item" (BE-05 definition above:
        // available, on a channel, not branch-unavailable everywhere).
        if (sellableCount == 0)
            problems.Add(new CatalogPublishProblemDto(
                "catalog.publish_no_sellable_items",
                "The menu has no sellable items — place at least one active product before publishing."));

        var content = new CatalogPublishedContent(
            menu.Version, frozenSections, unsectioned, branchIds);
        return (content, problems, warnings);
    }
}
