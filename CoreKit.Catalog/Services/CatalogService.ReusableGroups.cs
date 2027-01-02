using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — reusable store-level add-on groups and branch add-on
/// choice prices (Menu Builder 2026-12-16).
///
/// The model: a group belongs to the STORE and is assigned to foods
/// through CatalogProductModifierGroup (unique pair, per-food display
/// order). CatalogModifierGroup.ProductId survives only as the ORIGIN
/// food a legacy/per-food create started on; every composition read
/// (detail, list counts, publishing, export, import, deal guard, copy)
/// goes through assignments, unioned with the legacy origin leg so a
/// group whose assignment row is missing (pre-migration data, a row
/// written before this round) still shows on its origin food.
///
/// Semantics that differ from the per-product era, deliberately:
///  • copy product assigns the SAME groups (shared), never deep-copies;
///  • per-product DELETE unassigns only — the group survives;
///  • store-level DELETE deletes the group for every food;
///  • a shared edit (group, choice, branch choice price) bumps the draft
///    revision of every menu placing any assigned food;
///  • a NEW group name (created from either endpoint) and any rename
///    must be free within the store, while legacy same-name groups on
///    different foods remain readable and editable under their current
///    name (renaming one onto a taken name is refused).
/// </summary>
public sealed partial class CatalogService
{
    // ---------------------------------------------------------------------------
    // Composition reads through assignments (+ legacy origin fallback)
    // ---------------------------------------------------------------------------

    /// <summary>The groups each named food uses, modifiers included,
    /// ordered by the per-food assignment order. One assignments query +
    /// one legacy-origin query for the whole set — never a fetch per food.</summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<CatalogModifierGroup>>>
        GroupsByProductAsync(IReadOnlyCollection<Guid> productIds, bool activeOnly,
            CancellationToken ct)
    {
        var result = new Dictionary<Guid, List<(int Order, CatalogModifierGroup Group)>>();
        if (productIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<CatalogModifierGroup>>();
        var ids = productIds.Distinct().ToArray();

        var assignments = await _db.ProductModifierGroups.IgnoreQueryFilters().AsNoTracking()
            .Where(x => ids.Contains(x.ProductId))
            .Include(x => x.Group).ThenInclude(g => g.Modifiers)
            .ToListAsync(ct);
        foreach (var assignment in assignments)
        {
            if (activeOnly && !assignment.Group.IsActive) continue;
            if (!result.TryGetValue(assignment.ProductId, out var list))
                result[assignment.ProductId] = list = new List<(int, CatalogModifierGroup)>();
            if (list.All(x => x.Group.Id != assignment.GroupId))
                list.Add((assignment.DisplayOrder, assignment.Group));
        }

        // Legacy fallback: a group with no assignment row still belongs to
        // its origin food's composition.
        var legacy = await _db.ModifierGroups.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.ProductId != null && ids.Contains(x.ProductId.Value))
            .Include(x => x.Modifiers)
            .ToListAsync(ct);
        foreach (var group in legacy)
        {
            if (activeOnly && !group.IsActive) continue;
            var productId = group.ProductId!.Value;
            if (!result.TryGetValue(productId, out var list))
                result[productId] = list = new List<(int, CatalogModifierGroup)>();
            if (list.All(x => x.Group.Id != group.Id))
                list.Add((group.DisplayOrder, group));
        }

        return result.ToDictionary(
            x => x.Key,
            x => (IReadOnlyList<CatalogModifierGroup>)x.Value
                .OrderBy(v => v.Order).ThenBy(v => v.Group.DisplayOrder)
                .ThenBy(v => v.Group.Name).ThenBy(v => v.Group.Id)
                .Select(v => v.Group).ToArray());
    }

    /// <summary>Every food id a group is used by: assignments union the
    /// legacy origin leg.</summary>
    private async Task<IReadOnlyList<Guid>> AssignedProductIdsAsync(
        CatalogModifierGroup group, CancellationToken ct)
    {
        var ids = await _db.ProductModifierGroups.AsNoTracking()
            .Where(x => x.GroupId == group.Id)
            .Select(x => x.ProductId).Distinct().ToListAsync(ct);
        if (group.ProductId is { } origin && !ids.Contains(origin)) ids.Add(origin);
        return ids;
    }

    /// <summary>Group DTOs with the assigned-foods impact list loaded in
    /// two batched queries for the whole set.</summary>
    private async Task<IReadOnlyList<CatalogModifierGroupDto>> BuildGroupDtosAsync(
        IReadOnlyList<CatalogModifierGroup> groups, CancellationToken ct)
    {
        if (groups.Count == 0) return Array.Empty<CatalogModifierGroupDto>();
        var groupIds = groups.Select(g => g.Id).ToArray();
        var assignments = await _db.ProductModifierGroups.AsNoTracking()
            .Where(x => groupIds.Contains(x.GroupId))
            .Select(x => new { x.GroupId, x.ProductId }).ToListAsync(ct);
        var productIds = assignments.Select(x => x.ProductId)
            .Concat(groups.Where(g => g.ProductId is not null).Select(g => g.ProductId!.Value))
            .Distinct().ToArray();
        var productNames = productIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await _db.Products.AsNoTracking()
                .Where(x => productIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        return groups.Select(group =>
        {
            var assignedIds = assignments.Where(x => x.GroupId == group.Id)
                .Select(x => x.ProductId).ToHashSet();
            if (group.ProductId is { } origin) assignedIds.Add(origin);
            var assigned = assignedIds
                .Where(id => productNames.ContainsKey(id))
                .Select(id => new CatalogAssignedProductDto(id, productNames[id]))
                .OrderBy(x => x.ProductName).ThenBy(x => x.ProductId)
                .ToArray();
            return ToGroupDto(group, assigned);
        }).ToArray();
    }

    private async Task<CatalogModifierGroupDto> ReloadGroupDtoAsync(Guid groupId, CancellationToken ct)
    {
        var group = await _db.ModifierGroups.AsNoTracking()
            .Include(x => x.Modifiers)
            .SingleAsync(x => x.Id == groupId, ct);
        return (await BuildGroupDtosAsync(new[] { group }, ct))[0];
    }

    /// <summary>A group of the caller's own store, or null (foreign ≡ missing).</summary>
    private Task<CatalogModifierGroup?> StoreGroupRowAsync(Scope scope, Guid groupId, CancellationToken ct)
        => _db.ModifierGroups.FirstOrDefaultAsync(
            x => x.Id == groupId && x.StoreId == scope.Store.StoreId, ct);

    /// <summary>A group AS USED BY one food (assigned, or legacy origin),
    /// scoped to the caller's store — the per-product endpoints' resolution.</summary>
    private Task<CatalogModifierGroup?> GroupRowForProductAsync(
        Scope scope, Guid productId, Guid groupId, CancellationToken ct)
        => _db.ModifierGroups.FirstOrDefaultAsync(
            x => x.Id == groupId && x.StoreId == scope.Store.StoreId
                && (x.ProductId == productId
                    || x.Assignments.Any(a => a.ProductId == productId)), ct);

    /// <summary>A shared edit bumps every menu placing any food that uses
    /// the group — one revision increment per affected menu.</summary>
    private async Task BumpMenusForGroupAsync(CatalogModifierGroup group, CancellationToken ct)
    {
        var productIds = await AssignedProductIdsAsync(group, ct);
        await BumpMenusContainingProductsAsync(productIds, ct);
    }

    private async Task<bool> StoreGroupNameTakenAsync(
        Scope scope, string name, Guid? excludeGroupId, CancellationToken ct)
    {
        var names = await _db.ModifierGroups.AsNoTracking()
            .Where(x => x.StoreId == scope.Store.StoreId
                && (excludeGroupId == null || x.Id != excludeGroupId.Value))
            .Select(x => x.Name).ToListAsync(ct);
        return names.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Choices riding a group create: each passes the named-price
    /// rules and names are distinct within the group (case-insensitive,
    /// the modifier-name discipline).</summary>
    internal static string? ValidateGroupChoices(
        IReadOnlyList<CreateCatalogModifierRequest>? choices)
    {
        if (choices is null) return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var choice in choices)
        {
            if (choice is null) return "A choice was missing — give every choice a name and price.";
            if (ValidateNamedPrice(choice.Name, choice.PriceDelta) is { } error) return error;
            if (!names.Add(CleanText(choice.Name)!))
                return "Two choices in one group cannot have the same name.";
        }
        return null;
    }

    private void StageChoices(Guid groupId, IReadOnlyList<CreateCatalogModifierRequest>? choices)
    {
        if (choices is null) return;
        foreach (var choice in choices)
            _db.Modifiers.Add(new CatalogModifier
            {
                Id = Guid.NewGuid(), GroupId = groupId, Name = CleanText(choice.Name)!,
                PriceDelta = choice.PriceDelta, DisplayOrder = choice.DisplayOrder,
                IsActive = true, CreatedAtUtc = UtcNow, CreatedBy = ActorId
            });
    }

    /// <summary>"X (Copy)", then "X (Copy 2)"… — the first name free in the
    /// store, truncated to the 120-character group-name column.</summary>
    private async Task<string> UniqueGroupCopyNameAsync(Scope scope, string sourceName, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var suffix = attempt == 1 ? CopySuffix : $" (Copy {attempt})";
            var candidate = sourceName.Length + suffix.Length <= 120
                ? sourceName + suffix
                : sourceName[..(120 - suffix.Length)] + suffix;
            if (!await StoreGroupNameTakenAsync(scope, candidate, null, ct))
                return candidate;
        }
    }

    // ---------------------------------------------------------------------------
    // Store-level group operations
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<IReadOnlyList<CatalogModifierGroupDto>>> ListModifierGroupsAsync(
        string? search = null, bool? isActive = null, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<IReadOnlyList<CatalogModifierGroupDto>>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var query = _db.ModifierGroups.AsNoTracking()
            .Where(x => x.StoreId == scope!.Store.StoreId);
        var term = CleanText(search);
        if (term is not null)
        {
            var lowered = term.ToLowerInvariant();
            query = query.Where(x => x.Name.ToLower().Contains(lowered));
        }
        if (isActive is { } active) query = query.Where(x => x.IsActive == active);
        var groups = await query
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id)
            .Include(x => x.Modifiers)
            .ToListAsync(ct);
        return CatalogResult<IReadOnlyList<CatalogModifierGroupDto>>.Success(
            await BuildGroupDtosAsync(groups, ct));
    }

    public async Task<CatalogResult<CatalogModifierGroupDto>> CreateStoreModifierGroupAsync(
        CreateCatalogModifierGroupRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierGroupDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogModifierGroupDto>("catalog.validation", "Modifier group details are required.");
        if (await FirstValidationErrorAsync(_createGroupValidator, request, ct) is { } error)
            return Fail<CatalogModifierGroupDto>("catalog.validation", error);

        var name = CleanText(request.Name)!;
        // A NEW store-level group name must be free within the store —
        // otherwise "Extras" would silently mean two different groups.
        if (await StoreGroupNameTakenAsync(scope!, name, null, ct))
            return DuplicateGroupName();

        var row = new CatalogModifierGroup
        {
            Id = Guid.NewGuid(), TenantId = scope!.TenantId, StoreId = scope.Store.StoreId,
            ProductId = null, Name = name, IsRequired = request.IsRequired,
            MinSelections = request.MinSelections, MaxSelections = request.MaxSelections,
            DisplayOrder = request.DisplayOrder, IsActive = true,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.ModifierGroups.Add(row);
        StageChoices(row.Id, request.Choices);
        StageAudit(scope.Store.StoreId, "catalog.modifier_group_created", "modifier_group", row.Id, null);
        try
        {
            if (await TrySaveAsync<CatalogModifierGroupDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A unique-index race answers the duplicate-name 409, never a
            // 500 (review M-1 defence in depth, as on the per-product path).
            _db.ChangeTracker.Clear();
            return DuplicateGroupName();
        }
        return CatalogResult<CatalogModifierGroupDto>.Success(
            await ReloadGroupDtoAsync(row.Id, ct));
    }

    public async Task<CatalogResult<CatalogModifierGroupDto>> UpdateStoreModifierGroupAsync(
        Guid groupId, UpdateCatalogModifierGroupRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierGroupDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogModifierGroupDto>("catalog.validation", "Modifier group details are required.");
        if (await FirstValidationErrorAsync(_updateGroupValidator, request, ct) is { } error)
            return Fail<CatalogModifierGroupDto>("catalog.validation", error);
        var row = await StoreGroupRowAsync(scope!, groupId, ct);
        if (row is null)
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Modifier group was not found.", 404);
        return await UpdateModifierGroupCoreAsync(scope!, row, request, ct);
    }

    public Task<CatalogResult<CatalogModifierGroupDto>> DeactivateStoreModifierGroupAsync(
        Guid groupId, CancellationToken ct = default)
        => SetStoreGroupActiveAsync(groupId, false, "catalog.modifier_group_deactivated", ct);

    public Task<CatalogResult<CatalogModifierGroupDto>> ActivateStoreModifierGroupAsync(
        Guid groupId, CancellationToken ct = default)
        => SetStoreGroupActiveAsync(groupId, true, "catalog.modifier_group_activated", ct);

    private async Task<CatalogResult<CatalogModifierGroupDto>> SetStoreGroupActiveAsync(
        Guid groupId, bool active, string operation, CancellationToken ct)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierGroupDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var row = await StoreGroupRowAsync(scope!, groupId, ct);
        if (row is null)
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Modifier group was not found.", 404);
        return await SetModifierGroupActiveCoreAsync(scope!, row, active, operation, ct);
    }

    public async Task<CatalogResult<bool>> DeleteStoreModifierGroupAsync(
        Guid groupId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var row = await StoreGroupRowAsync(scope!, groupId, ct);
        if (row is null)
            return Fail<bool>("catalog.not_found", "Modifier group was not found.", 404);

        var productIds = await AssignedProductIdsAsync(row, ct);
        var modifiers = await _db.Modifiers.Where(x => x.GroupId == groupId).ToListAsync(ct);
        var modifierIds = modifiers.Select(x => x.Id).ToArray();
        var branchPrices = await _db.BranchModifierOverrides
            .Where(x => modifierIds.Contains(x.ModifierId)).ToListAsync(ct);
        var assignments = await _db.ProductModifierGroups
            .Where(x => x.GroupId == groupId).ToListAsync(ct);
        _db.BranchModifierOverrides.RemoveRange(branchPrices);
        _db.Modifiers.RemoveRange(modifiers);
        _db.ProductModifierGroups.RemoveRange(assignments);
        _db.ModifierGroups.Remove(row);
        await BumpMenusContainingProductsAsync(productIds, ct);
        StageAudit(scope!.Store.StoreId, "catalog.modifier_group_deleted", "modifier_group", row.Id, row.Name);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    public async Task<CatalogResult<CatalogModifierGroupDto>> CopyModifierGroupAsync(
        Guid groupId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierGroupDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var source = await _db.ModifierGroups.AsNoTracking()
            .Where(x => x.Id == groupId && x.StoreId == scope!.Store.StoreId)
            .Include(x => x.Modifiers)
            .FirstOrDefaultAsync(ct);
        if (source is null)
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Modifier group was not found.", 404);

        var copy = new CatalogModifierGroup
        {
            Id = Guid.NewGuid(), TenantId = scope!.TenantId, StoreId = scope.Store.StoreId,
            ProductId = null,
            Name = await UniqueGroupCopyNameAsync(scope, source.Name, ct),
            IsRequired = source.IsRequired, MinSelections = source.MinSelections,
            MaxSelections = source.MaxSelections, DisplayOrder = source.DisplayOrder,
            IsActive = source.IsActive, CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.ModifierGroups.Add(copy);
        foreach (var modifier in source.Modifiers.OrderBy(m => m.DisplayOrder).ThenBy(m => m.Id))
            _db.Modifiers.Add(new CatalogModifier
            {
                Id = Guid.NewGuid(), GroupId = copy.Id, Name = modifier.Name,
                PriceDelta = modifier.PriceDelta, DisplayOrder = modifier.DisplayOrder,
                IsActive = modifier.IsActive, CreatedAtUtc = UtcNow, CreatedBy = ActorId
            });
        // Unassigned, and branch choice prices are NOT copied: they are
        // branch configuration for the original choices.
        StageAudit(scope.Store.StoreId, "catalog.modifier_group_copied", "modifier_group", copy.Id,
            $"copied from {source.Id:N}");
        try
        {
            if (await TrySaveAsync<CatalogModifierGroupDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return DuplicateGroupName();
        }
        return CatalogResult<CatalogModifierGroupDto>.Success(
            await ReloadGroupDtoAsync(copy.Id, ct));
    }

    // Store-level choice operations: the group is addressed directly, the
    // shared cores do the work and bump every assigned food's menus.

    public async Task<CatalogResult<CatalogModifierDto>> CreateGroupModifierAsync(
        Guid groupId, CreateCatalogModifierRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogModifierDto>("catalog.validation", "Modifier details are required.");
        if (await FirstValidationErrorAsync(_createModifierValidator, request, ct) is { } error)
            return Fail<CatalogModifierDto>("catalog.validation", error);
        var group = await StoreGroupRowAsync(scope!, groupId, ct);
        if (group is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier group was not found.", 404);
        return await CreateModifierCoreAsync(scope!, group, request, ct);
    }

    public async Task<CatalogResult<CatalogModifierDto>> UpdateGroupModifierAsync(
        Guid groupId, Guid modifierId, UpdateCatalogModifierRequest request,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogModifierDto>("catalog.validation", "Modifier details are required.");
        if (await FirstValidationErrorAsync(_updateModifierValidator, request, ct) is { } error)
            return Fail<CatalogModifierDto>("catalog.validation", error);
        var group = await StoreGroupRowAsync(scope!, groupId, ct);
        if (group is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier group was not found.", 404);
        var row = await ModifierRowAsync(groupId, modifierId, ct);
        if (row is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier was not found.", 404);
        return await UpdateModifierCoreAsync(scope!, group, row, request, ct);
    }

    public Task<CatalogResult<CatalogModifierDto>> DeactivateGroupModifierAsync(
        Guid groupId, Guid modifierId, CancellationToken ct = default)
        => SetGroupModifierActiveAsync(groupId, modifierId, false, "catalog.modifier_deactivated", ct);

    public Task<CatalogResult<CatalogModifierDto>> ActivateGroupModifierAsync(
        Guid groupId, Guid modifierId, CancellationToken ct = default)
        => SetGroupModifierActiveAsync(groupId, modifierId, true, "catalog.modifier_activated", ct);

    private async Task<CatalogResult<CatalogModifierDto>> SetGroupModifierActiveAsync(
        Guid groupId, Guid modifierId, bool active, string operation, CancellationToken ct)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var group = await StoreGroupRowAsync(scope!, groupId, ct);
        if (group is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier group was not found.", 404);
        var row = await ModifierRowAsync(groupId, modifierId, ct);
        if (row is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier was not found.", 404);
        return await SetModifierActiveCoreAsync(scope!, group, row, active, operation, ct);
    }

    public async Task<CatalogResult<bool>> DeleteGroupModifierAsync(
        Guid groupId, Guid modifierId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var group = await StoreGroupRowAsync(scope!, groupId, ct);
        if (group is null)
            return Fail<bool>("catalog.not_found", "Modifier group was not found.", 404);
        var row = await ModifierRowAsync(groupId, modifierId, ct);
        if (row is null)
            return Fail<bool>("catalog.not_found", "Modifier was not found.", 404);
        return await DeleteModifierCoreAsync(scope!, group, row, ct);
    }

    // ---------------------------------------------------------------------------
    // Assignment from either side
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogModifierGroupDto>> SetModifierGroupProductsAsync(
        Guid groupId, SetCatalogModifierGroupProductsRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierGroupDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request?.ProductIds is null)
            return Fail<CatalogModifierGroupDto>("catalog.validation", "The list of foods is required.");
        var group = await StoreGroupRowAsync(scope!, groupId, ct);
        if (group is null)
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Modifier group was not found.", 404);

        var desiredIds = request.ProductIds.Distinct().ToArray();
        var products = await _db.Products.AsNoTracking()
            .Where(x => desiredIds.Contains(x.Id) && x.StoreId == scope!.Store.StoreId)
            .ToDictionaryAsync(x => x.Id, ct);
        if (desiredIds.Any(id => !products.ContainsKey(id)))
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Product was not found.", 404);
        foreach (var product in products.Values)
            if (RefuseIfDeal<CatalogModifierGroupDto>(product) is { } dealRefusal) return dealRefusal;

        var existing = await _db.ProductModifierGroups
            .Where(x => x.GroupId == groupId).ToListAsync(ct);
        var currentIds = existing.Select(x => x.ProductId).ToHashSet();
        if (group.ProductId is { } origin) currentIds.Add(origin);
        var removedIds = currentIds.Except(desiredIds).ToArray();
        var addedIds = desiredIds.Except(currentIds).ToArray();
        // A legacy origin leg with no assignment row, kept in the set, is
        // materialized so assignments stay the single truth going forward.
        var materializeIds = desiredIds
            .Where(id => existing.All(x => x.ProductId != id) && !addedIds.Contains(id))
            .ToArray();
        if (removedIds.Length == 0 && addedIds.Length == 0 && materializeIds.Length == 0)
            return CatalogResult<CatalogModifierGroupDto>.Success(
                await ReloadGroupDtoAsync(groupId, ct));

        foreach (var assignment in existing.Where(x => removedIds.Contains(x.ProductId)))
            _db.ProductModifierGroups.Remove(assignment);
        if (group.ProductId is { } originId && removedIds.Contains(originId))
        {
            // Unassigning the origin food clears the origin leg, or the
            // legacy fallback would resurrect the assignment on every read.
            group.ProductId = null;
            Touch(group);
        }
        foreach (var productId in addedIds.Concat(materializeIds))
            _db.ProductModifierGroups.Add(new CatalogProductModifierGroup
            {
                Id = Guid.NewGuid(), ProductId = productId, GroupId = groupId,
                DisplayOrder = group.DisplayOrder,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            });
        await BumpMenusContainingProductsAsync(removedIds.Concat(addedIds).ToArray(), ct);
        StageAudit(scope!.Store.StoreId, "catalog.modifier_group_products_set",
            "modifier_group", group.Id, $"assigned to {desiredIds.Length} foods");
        try
        {
            if (await TrySaveAsync<CatalogModifierGroupDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent identical assignment won the (ProductId, GroupId)
            // unique index: the replace-set raced, so answer the 409
            // concurrency outcome instead of a 500 (review minor 1).
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<CatalogModifierGroupDto>();
        }
        return CatalogResult<CatalogModifierGroupDto>.Success(
            await ReloadGroupDtoAsync(groupId, ct));
    }

    public async Task<CatalogResult<IReadOnlyList<CatalogModifierGroupDto>>> SetProductModifierGroupsAsync(
        Guid productId, SetCatalogProductModifierGroupsRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<IReadOnlyList<CatalogModifierGroupDto>>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request?.GroupIds is null)
            return Fail<IReadOnlyList<CatalogModifierGroupDto>>(
                "catalog.validation", "The list of add-on groups is required.");
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<IReadOnlyList<CatalogModifierGroupDto>>(
                "catalog.not_found", "Product was not found.", 404);
        var desiredIds = request.GroupIds.Distinct().ToArray();
        if (desiredIds.Length > 0
            && RefuseIfDeal<IReadOnlyList<CatalogModifierGroupDto>>(product) is { } dealRefusal)
            return dealRefusal;
        var groups = await _db.ModifierGroups
            .Where(x => desiredIds.Contains(x.Id) && x.StoreId == scope!.Store.StoreId)
            .ToDictionaryAsync(x => x.Id, ct);
        if (desiredIds.Any(id => !groups.ContainsKey(id)))
            return Fail<IReadOnlyList<CatalogModifierGroupDto>>(
                "catalog.not_found", "Modifier group was not found.", 404);

        var existing = await _db.ProductModifierGroups
            .Where(x => x.ProductId == productId).ToListAsync(ct);
        var currentOrder = existing.ToDictionary(x => x.GroupId, x => x.DisplayOrder);
        // Legacy origin groups with no assignment row are current too.
        var legacyGroups = await _db.ModifierGroups
            .Where(x => x.ProductId == productId && x.StoreId == scope!.Store.StoreId)
            .ToListAsync(ct);
        foreach (var legacy in legacyGroups)
            currentOrder.TryAdd(legacy.Id, legacy.DisplayOrder);

        var desiredOrder = desiredIds
            .Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
        var removedIds = currentOrder.Keys.Except(desiredIds).ToArray();
        var addedIds = desiredIds.Except(currentOrder.Keys).ToArray();
        var orderChanged = desiredIds.Any(id =>
            currentOrder.TryGetValue(id, out var order) && order != desiredOrder[id]);
        var materialize = desiredIds.Any(id => existing.All(x => x.GroupId != id));
        if (removedIds.Length == 0 && addedIds.Length == 0 && !orderChanged && !materialize)
            return CatalogResult<IReadOnlyList<CatalogModifierGroupDto>>.Success(
                await ProductGroupDtosAsync(productId, ct));

        foreach (var assignment in existing.Where(x => removedIds.Contains(x.GroupId)))
            _db.ProductModifierGroups.Remove(assignment);
        foreach (var legacy in legacyGroups.Where(x => removedIds.Contains(x.Id)))
        {
            legacy.ProductId = null;
            Touch(legacy);
        }
        foreach (var groupId in desiredIds)
        {
            var assignment = existing.FirstOrDefault(x => x.GroupId == groupId);
            if (assignment is null)
            {
                _db.ProductModifierGroups.Add(new CatalogProductModifierGroup
                {
                    Id = Guid.NewGuid(), ProductId = productId, GroupId = groupId,
                    DisplayOrder = desiredOrder[groupId],
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
            }
            else if (assignment.DisplayOrder != desiredOrder[groupId])
            {
                assignment.DisplayOrder = desiredOrder[groupId];
                Touch(assignment);
            }
        }
        await BumpMenusContainingProductAsync(productId, ct);
        StageAudit(scope!.Store.StoreId, "catalog.product_modifier_groups_set",
            "product", productId, $"{desiredIds.Length} add-on groups");
        try
        {
            if (await TrySaveAsync<IReadOnlyList<CatalogModifierGroupDto>>(ct) is { } conflict)
                return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Same assignment race as the group-side replace-set: a 409
            // concurrency answer, never a 500 (review minor 1).
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<IReadOnlyList<CatalogModifierGroupDto>>();
        }
        return CatalogResult<IReadOnlyList<CatalogModifierGroupDto>>.Success(
            await ProductGroupDtosAsync(productId, ct));
    }

    private async Task<IReadOnlyList<CatalogModifierGroupDto>> ProductGroupDtosAsync(
        Guid productId, CancellationToken ct)
    {
        var byProduct = await GroupsByProductAsync(new[] { productId }, activeOnly: false, ct);
        var groups = byProduct.GetValueOrDefault(productId)
            ?? Array.Empty<CatalogModifierGroup>();
        return await BuildGroupDtosAsync(groups, ct);
    }

    // ---------------------------------------------------------------------------
    // Branch add-on choice prices
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<IReadOnlyList<CatalogBranchModifierOverrideDto>>>
        ListBranchModifierOverridesAsync(Guid branchId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<IReadOnlyList<CatalogBranchModifierOverrideDto>>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        if (await ResolveOwnBranchAsync(scope!, branchId, ct) is null)
            return Fail<IReadOnlyList<CatalogBranchModifierOverrideDto>>(
                "catalog.not_found", "Branch was not found.", 404);
        // D-153: a branch-only viewer reads only their branch's prices.
        if (_branchGuard is not null && !IsSystemCall
            && !await _branchGuard.HasPermissionForBranchAsync(
                branchId, CatalogPermissionNames.View, fresh: false, ct))
            return Fail<IReadOnlyList<CatalogBranchModifierOverrideDto>>(
                ForbiddenCode, ForbiddenMessage, 403);
        var rows = await _db.BranchModifierOverrides.AsNoTracking()
            .Where(x => x.BranchId == branchId
                && x.Modifier.Group.StoreId == scope!.Store.StoreId)
            .Include(x => x.Modifier)
            .OrderBy(x => x.Modifier.GroupId).ThenBy(x => x.Modifier.DisplayOrder)
            .ThenBy(x => x.ModifierId)
            .ToListAsync(ct);
        return CatalogResult<IReadOnlyList<CatalogBranchModifierOverrideDto>>.Success(
            rows.Select(row => ToBranchModifierOverrideDto(row)).ToArray());
    }

    public async Task<CatalogResult<CatalogBranchModifierOverrideDto>> SetBranchModifierPriceAsync(
        Guid branchId, Guid modifierId, SetCatalogBranchModifierPriceRequest request,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogBranchModifierOverrideDto>(
            CatalogPermissionNames.Manage, fresh: true, ct, branchIds: new[] { branchId });
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogBranchModifierOverrideDto>(
                "catalog.validation", "Branch choice price details are required.");
        if (ValidateMoney(request.PriceDelta, "price") is { } moneyError)
            return Fail<CatalogBranchModifierOverrideDto>("catalog.validation", moneyError);
        var branch = await ResolveOwnBranchAsync(scope!, branchId, ct);
        if (branch is null)
            return Fail<CatalogBranchModifierOverrideDto>(
                "catalog.not_found", "Branch was not found.", 404);
        var modifier = await _db.Modifiers
            .Include(x => x.Group)
            .FirstOrDefaultAsync(x => x.Id == modifierId
                && x.Group.StoreId == scope!.Store.StoreId, ct);
        if (modifier is null)
            return Fail<CatalogBranchModifierOverrideDto>(
                "catalog.not_found", "Modifier was not found.", 404);

        var row = await _db.BranchModifierOverrides.FirstOrDefaultAsync(
            x => x.ModifierId == modifierId && x.BranchId == branchId, ct);
        if (request.ConcurrencyStamp is { } suppliedStamp
            && (row is null || suppliedStamp != row.ConcurrencyStamp))
            return ConcurrencyConflict<CatalogBranchModifierOverrideDto>();
        // BE-15: identical replace — no revision bump, no audit.
        if (row is not null && row.PriceDelta == request.PriceDelta)
            return CatalogResult<CatalogBranchModifierOverrideDto>.Success(
                ToBranchModifierOverrideDto(row, modifier.GroupId));
        var priceChanged = row is not null;
        var oldDelta = row?.PriceDelta;
        var isNew = row is null;
        if (isNew)
        {
            row = new CatalogBranchModifierOverride
            {
                Id = Guid.NewGuid(), ModifierId = modifierId, BranchId = branchId,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.BranchModifierOverrides.Add(row);
        }
        row!.PriceDelta = request.PriceDelta;
        if (!isNew) Touch(row);
        await BumpMenusForGroupAsync(modifier.Group, ct);
        StageAudit(scope!.Store.StoreId,
            priceChanged ? "catalog.branch_modifier_price_changed" : "catalog.branch_modifier_price_set",
            "branch_modifier_override", row.Id,
            priceChanged
                ? $"price delta {FormatNullableMoney(oldDelta)} -> {FormatMoney(request.PriceDelta)}"
                : null);
        await StageActivityAsync(scope!, "prices",
            $"{modifier.Name} extra price at {branch!.Name} changed",
            $"Extra choices: {modifier.Group.Name}",
            Rs(oldDelta ?? modifier.PriceDelta), Rs(request.PriceDelta), isLive: true,
            risk: PriceRisk(oldDelta ?? modifier.PriceDelta, request.PriceDelta),
            branchId: branchId, branchName: branch.Name,
            targetKind: "prices", targetQuery: modifier.Name, ct);
        try
        {
            if (await TrySaveAsync<CatalogBranchModifierOverrideDto>(ct) is { } conflict)
                return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent set won the (ModifierId, BranchId) unique index;
            // the caller's intent is an upsert, so answer the winning row.
            _db.ChangeTracker.Clear();
            var winner = await _db.BranchModifierOverrides.AsNoTracking()
                .Include(x => x.Modifier)
                .SingleAsync(x => x.ModifierId == modifierId && x.BranchId == branchId, ct);
            return CatalogResult<CatalogBranchModifierOverrideDto>.Success(
                ToBranchModifierOverrideDto(winner));
        }
        return CatalogResult<CatalogBranchModifierOverrideDto>.Success(
            ToBranchModifierOverrideDto(row, modifier.GroupId));
    }

    public async Task<CatalogResult<bool>> ClearBranchModifierPriceAsync(
        Guid branchId, Guid modifierId, Guid? concurrencyStamp = null,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct, branchIds: new[] { branchId });
        if (failure is not null) return failure;
        var branch = await ResolveOwnBranchAsync(scope!, branchId, ct);
        if (branch is null)
            return Fail<bool>("catalog.not_found", "Branch was not found.", 404);
        var modifier = await _db.Modifiers
            .Include(x => x.Group)
            .FirstOrDefaultAsync(x => x.Id == modifierId
                && x.Group.StoreId == scope!.Store.StoreId, ct);
        if (modifier is null)
            return Fail<bool>("catalog.not_found", "Modifier was not found.", 404);

        var row = await _db.BranchModifierOverrides.FirstOrDefaultAsync(
            x => x.ModifierId == modifierId && x.BranchId == branchId, ct);
        if (row is not null && CheckStamp<bool>(concurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;
        // Clearing a price that does not exist is an idempotent no-op: the
        // choice already charges the one store price at this branch.
        if (row is null) return CatalogResult<bool>.Success(false);
        var clearedDelta = row.PriceDelta;
        _db.BranchModifierOverrides.Remove(row);
        await BumpMenusForGroupAsync(modifier.Group, ct);
        StageAudit(scope!.Store.StoreId, "catalog.branch_modifier_price_cleared",
            "branch_modifier_override", row.Id, null);
        await StageActivityAsync(scope!, "prices",
            $"{modifier.Name} extra back to menu price at {branch!.Name}",
            $"Extra choices: {modifier.Group.Name}",
            Rs(clearedDelta), Rs(modifier.PriceDelta), isLive: true, risk: false,
            branchId: branchId, branchName: branch.Name,
            targetKind: "prices", targetQuery: modifier.Name, ct);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    private void Touch(CatalogBranchModifierOverride row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private void Touch(CatalogProductModifierGroup row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private static CatalogBranchModifierOverrideDto ToBranchModifierOverrideDto(
        CatalogBranchModifierOverride row, Guid? groupId = null) => new(
        row.Id, row.ModifierId, groupId ?? row.Modifier.GroupId, row.BranchId,
        row.PriceDelta, row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp);
}
