using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — variants and modifiers (Phase 3, CAT-07; reusable
/// groups 2026-12-16). Variants are product-scoped; modifier groups are
/// STORE-level and assigned to foods (see the ReusableGroups partial) —
/// the per-product operations here address a group AS USED BY one food,
/// and every group/choice mutation bumps the draft revision of each menu
/// placing ANY assigned food (the next publish then differs from the
/// live snapshot — decision 5).
/// </summary>
public sealed partial class CatalogService
{
    // ---------------------------------------------------------------------------
    // Product detail
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogProductDetailDto>> GetProductDetailAsync(
        Guid productId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogProductDetailDto>(
            CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<CatalogProductDetailDto>("catalog.not_found", "Product was not found.", 404);
        return CatalogResult<CatalogProductDetailDto>.Success(
            await BuildProductDetailAsync(product, ct));
    }

    private async Task<CatalogProductDetailDto> BuildProductDetailAsync(
        CatalogProduct product, CancellationToken ct)
    {
        var variants = await _db.ProductVariants.AsNoTracking()
            .Where(x => x.ProductId == product.Id)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var groupsByProduct = await GroupsByProductAsync(
            new[] { product.Id }, activeOnly: false, ct);
        var groups = groupsByProduct.GetValueOrDefault(product.Id)
            ?? Array.Empty<CatalogModifierGroup>();
        var activeVariants = variants.Where(x => x.IsActive).ToArray();
        var dealComponents = await DealComponentDtosAsync(new[] { product.Id }, ct);
        return new CatalogProductDetailDto(
            ToDto(product) with
            {
                VariantCount = activeVariants.Length,
                VariantFromPrice = activeVariants.Length == 0 ? null : activeVariants.Min(x => x.Price),
                ModifierGroupCount = groups.Count(x => x.IsActive),
                DealComponents = dealComponents.GetValueOrDefault(product.Id)
                    ?? Array.Empty<CatalogDealComponentDto>(),
            },
            variants.Select(ToVariantDto).ToArray(),
            await BuildGroupDtosAsync(groups, ct));
    }

    // ---------------------------------------------------------------------------
    // Variants
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogProductVariantDto>> CreateVariantAsync(
        Guid productId, CreateCatalogVariantRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogProductVariantDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        return await CreateVariantCoreAsync(scope!, productId, request, ct);
    }

    private async Task<CatalogResult<CatalogProductVariantDto>> CreateVariantCoreAsync(
        Scope scope, Guid productId, CreateCatalogVariantRequest request, CancellationToken ct)
    {
        if (request is null)
            return Fail<CatalogProductVariantDto>("catalog.validation", "Variant details are required.");
        // Shape validation (FluentValidation Stage 4): CreateCatalogVariantRequestValidator
        // delegates to the lifted ValidateNamedPrice helper.
        if (await FirstValidationErrorAsync(_createVariantValidator, request, ct) is { } error)
            return Fail<CatalogProductVariantDto>("catalog.validation", error);
        var product = await ProductRowAsync(scope, productId, ct);
        if (product is null)
            return Fail<CatalogProductVariantDto>("catalog.not_found", "Product was not found.", 404);
        // Deal (2026-12-15): a deal has no sizes.
        if (RefuseIfDeal<CatalogProductVariantDto>(product) is { } dealRefusal) return dealRefusal;

        var name = CleanText(request.Name)!;
        if (await NameTakenAsync(_db.ProductVariants.Where(x => x.ProductId == productId)
                .Select(x => x.Name), name, ct))
            return DuplicateVariantName();

        var row = new CatalogProductVariant
        {
            Id = Guid.NewGuid(), ProductId = productId, Name = name, Price = request.Price,
            DisplayOrder = request.DisplayOrder, IsActive = true,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.ProductVariants.Add(row);
        await BumpMenusContainingProductAsync(productId, ct);
        StageAudit(scope.Store.StoreId, "catalog.variant_created", "variant", row.Id, null);
        try
        {
            if (await TrySaveAsync<CatalogProductVariantDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return DuplicateVariantName();
        }
        return CatalogResult<CatalogProductVariantDto>.Success(ToVariantDto(row));
    }

    public async Task<CatalogResult<CatalogProductVariantDto>> UpdateVariantAsync(
        Guid productId, Guid variantId, UpdateCatalogVariantRequest request,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogProductVariantDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogProductVariantDto>("catalog.validation", "Variant details are required.");
        // Shape validation (FluentValidation Stage 4): UpdateCatalogVariantRequestValidator
        // delegates to the lifted ValidateNamedPrice helper.
        if (await FirstValidationErrorAsync(_updateVariantValidator, request, ct) is { } error)
            return Fail<CatalogProductVariantDto>("catalog.validation", error);
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<CatalogProductVariantDto>("catalog.not_found", "Product was not found.", 404);
        var row = await VariantRowAsync(productId, variantId, ct);
        if (row is null)
            return Fail<CatalogProductVariantDto>("catalog.not_found", "Variant was not found.", 404);
        if (CheckStamp<CatalogProductVariantDto>(request.ConcurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;

        var name = CleanText(request.Name)!;
        if (await NameTakenAsync(_db.ProductVariants
                .Where(x => x.ProductId == productId && x.Id != row.Id).Select(x => x.Name), name, ct))
            return DuplicateVariantName();
        // BE-15: identical replace — no menu bump, no audit.
        if (row.Name == name
            && row.Price == request.Price && row.DisplayOrder == request.DisplayOrder)
            return CatalogResult<CatalogProductVariantDto>.Success(ToVariantDto(row));

        var priceChanged = row.Price != request.Price;
        var oldVariantPrice = row.Price;
        row.Name = name;
        row.Price = request.Price;
        row.DisplayOrder = request.DisplayOrder;
        Touch(row);
        await BumpMenusContainingProductAsync(productId, ct);
        StageAudit(scope!.Store.StoreId,
            priceChanged ? "catalog.variant_price_changed" : "catalog.variant_updated",
            "variant", row.Id,
            priceChanged ? $"price {FormatMoney(oldVariantPrice)} -> {FormatMoney(request.Price)}" : null);
        if (priceChanged)
            await StageActivityAsync(scope!, "prices",
                $"{product!.Name} ({row.Name}) size price changed",
                "Shared menu size price changed",
                Rs(oldVariantPrice), Rs(request.Price), isLive: false,
                risk: PriceRisk(oldVariantPrice, request.Price),
                branchId: null, branchName: null,
                targetKind: "foods", targetQuery: product.Name, ct);
        try
        {
            if (await TrySaveAsync<CatalogProductVariantDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return DuplicateVariantName();
        }
        return CatalogResult<CatalogProductVariantDto>.Success(ToVariantDto(row));
    }

    public Task<CatalogResult<CatalogProductVariantDto>> DeactivateVariantAsync(
        Guid productId, Guid variantId, CancellationToken ct = default)
        => SetVariantActiveAsync(productId, variantId, false, "catalog.variant_deactivated", ct);

    public Task<CatalogResult<CatalogProductVariantDto>> ActivateVariantAsync(
        Guid productId, Guid variantId, CancellationToken ct = default)
        => SetVariantActiveAsync(productId, variantId, true, "catalog.variant_activated", ct);

    private async Task<CatalogResult<CatalogProductVariantDto>> SetVariantActiveAsync(
        Guid productId, Guid variantId, bool active, string operation, CancellationToken ct)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogProductVariantDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<CatalogProductVariantDto>("catalog.not_found", "Product was not found.", 404);
        var row = await VariantRowAsync(productId, variantId, ct);
        if (row is null)
            return Fail<CatalogProductVariantDto>("catalog.not_found", "Variant was not found.", 404);
        if (row.IsActive == active)
            return CatalogResult<CatalogProductVariantDto>.Success(ToVariantDto(row));
        row.IsActive = active;
        Touch(row);
        await BumpMenusContainingProductAsync(productId, ct);
        StageAudit(scope!.Store.StoreId, operation, "variant", row.Id, null);
        if (await TrySaveAsync<CatalogProductVariantDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogProductVariantDto>.Success(ToVariantDto(row));
    }

    // ---------------------------------------------------------------------------
    // Modifier groups
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogModifierGroupDto>> CreateModifierGroupAsync(
        Guid productId, CreateCatalogModifierGroupRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierGroupDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogModifierGroupDto>("catalog.validation", "Modifier group details are required.");
        // Shape validation (FluentValidation Stage 4): CreateCatalogModifierGroupRequestValidator
        // delegates to the lifted ValidateGroup helper.
        if (await FirstValidationErrorAsync(_createGroupValidator, request, ct) is { } error)
            return Fail<CatalogModifierGroupDto>("catalog.validation", error);
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Product was not found.", 404);
        // Deal (2026-12-15): a deal has no add-on groups.
        if (RefuseIfDeal<CatalogModifierGroupDto>(product) is { } dealRefusal) return dealRefusal;

        var name = CleanText(request.Name)!;
        // A per-product create mints a NEW store-level group (reusable
        // groups), so its name must be free within the whole store —
        // checking only this food's groups would mint the duplicate the
        // reusable model exists to prevent (review M-2).
        if (await StoreGroupNameTakenAsync(scope!, name, null, ct))
            return DuplicateGroupName();

        var row = new CatalogModifierGroup
        {
            Id = Guid.NewGuid(), TenantId = scope!.TenantId, StoreId = scope.Store.StoreId,
            ProductId = productId, Name = name, IsRequired = request.IsRequired,
            MinSelections = request.MinSelections, MaxSelections = request.MaxSelections,
            DisplayOrder = request.DisplayOrder, IsActive = true,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.ModifierGroups.Add(row);
        _db.ProductModifierGroups.Add(new CatalogProductModifierGroup
        {
            Id = Guid.NewGuid(), ProductId = productId, GroupId = row.Id,
            DisplayOrder = request.DisplayOrder,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        });
        StageChoices(row.Id, request.Choices);
        await BumpMenusContainingProductAsync(productId, ct);
        StageAudit(scope.Store.StoreId, "catalog.modifier_group_created", "modifier_group", row.Id, null);
        try
        {
            if (await TrySaveAsync<CatalogModifierGroupDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A unique-index race (e.g. a legacy lower-name index on a
            // not-yet-migrated database) is the duplicate-name answer,
            // never a 500 (review M-1 defence in depth).
            _db.ChangeTracker.Clear();
            return DuplicateGroupName();
        }
        return CatalogResult<CatalogModifierGroupDto>.Success(
            await ReloadGroupDtoAsync(row.Id, ct));
    }

    public async Task<CatalogResult<CatalogModifierGroupDto>> UpdateModifierGroupAsync(
        Guid productId, Guid groupId, UpdateCatalogModifierGroupRequest request,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierGroupDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogModifierGroupDto>("catalog.validation", "Modifier group details are required.");
        // Shape validation (FluentValidation Stage 4): UpdateCatalogModifierGroupRequestValidator
        // delegates to the lifted ValidateGroup helper.
        if (await FirstValidationErrorAsync(_updateGroupValidator, request, ct) is { } error)
            return Fail<CatalogModifierGroupDto>("catalog.validation", error);
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Product was not found.", 404);
        var row = await GroupRowForProductAsync(scope!, productId, groupId, ct);
        if (row is null)
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Modifier group was not found.", 404);
        return await UpdateModifierGroupCoreAsync(scope!, row, request, ct);
    }

    /// <summary>The shared group full-replace. A rename must not land on a
    /// name taken anywhere in the store, whichever endpoint addresses the
    /// group — every group is store-level now (review M-2). Keeping the
    /// current name is always allowed, so legacy same-name groups stay
    /// editable. A real change bumps every assigned food's menus — a
    /// shared edit is never local.</summary>
    private async Task<CatalogResult<CatalogModifierGroupDto>> UpdateModifierGroupCoreAsync(
        Scope scope, CatalogModifierGroup row, UpdateCatalogModifierGroupRequest request,
        CancellationToken ct)
    {
        if (CheckStamp<CatalogModifierGroupDto>(request.ConcurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;

        var name = CleanText(request.Name)!;
        if (!string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase)
            && await StoreGroupNameTakenAsync(scope, name, row.Id, ct))
            return DuplicateGroupName();
        if (row.Name == name
            && row.IsRequired == request.IsRequired
            && row.MinSelections == request.MinSelections
            && row.MaxSelections == request.MaxSelections
            && row.DisplayOrder == request.DisplayOrder)
            return CatalogResult<CatalogModifierGroupDto>.Success(await ReloadGroupDtoAsync(row.Id, ct));

        row.Name = name;
        row.IsRequired = request.IsRequired;
        row.MinSelections = request.MinSelections;
        row.MaxSelections = request.MaxSelections;
        row.DisplayOrder = request.DisplayOrder;
        Touch(row);
        await BumpMenusForGroupAsync(row, ct);
        StageAudit(scope.Store.StoreId, "catalog.modifier_group_updated", "modifier_group", row.Id, null);
        try
        {
            if (await TrySaveAsync<CatalogModifierGroupDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Same duplicate-name answer as the pre-check when a unique
            // index arbitrates the race instead (review M-1).
            _db.ChangeTracker.Clear();
            return DuplicateGroupName();
        }
        return CatalogResult<CatalogModifierGroupDto>.Success(await ReloadGroupDtoAsync(row.Id, ct));
    }

    public Task<CatalogResult<CatalogModifierGroupDto>> DeactivateModifierGroupAsync(
        Guid productId, Guid groupId, CancellationToken ct = default)
        => SetGroupActiveAsync(productId, groupId, false, "catalog.modifier_group_deactivated", ct);

    public Task<CatalogResult<CatalogModifierGroupDto>> ActivateModifierGroupAsync(
        Guid productId, Guid groupId, CancellationToken ct = default)
        => SetGroupActiveAsync(productId, groupId, true, "catalog.modifier_group_activated", ct);

    private async Task<CatalogResult<CatalogModifierGroupDto>> SetGroupActiveAsync(
        Guid productId, Guid groupId, bool active, string operation, CancellationToken ct)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierGroupDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Product was not found.", 404);
        var row = await GroupRowForProductAsync(scope!, productId, groupId, ct);
        if (row is null)
            return Fail<CatalogModifierGroupDto>("catalog.not_found", "Modifier group was not found.", 404);
        return await SetModifierGroupActiveCoreAsync(scope!, row, active, operation, ct);
    }

    private async Task<CatalogResult<CatalogModifierGroupDto>> SetModifierGroupActiveCoreAsync(
        Scope scope, CatalogModifierGroup row, bool active, string operation, CancellationToken ct)
    {
        if (row.IsActive == active)
            return CatalogResult<CatalogModifierGroupDto>.Success(await ReloadGroupDtoAsync(row.Id, ct));
        row.IsActive = active;
        Touch(row);
        await BumpMenusForGroupAsync(row, ct);
        StageAudit(scope.Store.StoreId, operation, "modifier_group", row.Id, null);
        if (await TrySaveAsync<CatalogModifierGroupDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogModifierGroupDto>.Success(await ReloadGroupDtoAsync(row.Id, ct));
    }

    // ---------------------------------------------------------------------------
    // Modifiers (choices). Per-product wrappers resolve the group AS USED
    // BY that food; store-level wrappers (ReusableGroups partial) resolve
    // it directly. The cores are shared and bump every assigned food.
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogModifierDto>> CreateModifierAsync(
        Guid productId, Guid groupId, CreateCatalogModifierRequest request,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogModifierDto>("catalog.validation", "Modifier details are required.");
        if (await FirstValidationErrorAsync(_createModifierValidator, request, ct) is { } error)
            return Fail<CatalogModifierDto>("catalog.validation", error);
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Product was not found.", 404);
        var group = await GroupRowForProductAsync(scope!, productId, groupId, ct);
        if (group is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier group was not found.", 404);
        return await CreateModifierCoreAsync(scope!, group, request, ct);
    }

    private async Task<CatalogResult<CatalogModifierDto>> CreateModifierCoreAsync(
        Scope scope, CatalogModifierGroup group, CreateCatalogModifierRequest request,
        CancellationToken ct)
    {
        var name = CleanText(request.Name)!;
        if (await NameTakenAsync(_db.Modifiers.Where(x => x.GroupId == group.Id)
                .Select(x => x.Name), name, ct))
            return DuplicateModifierName();

        var row = new CatalogModifier
        {
            Id = Guid.NewGuid(), GroupId = group.Id, Name = name, PriceDelta = request.PriceDelta,
            DisplayOrder = request.DisplayOrder, IsActive = true,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.Modifiers.Add(row);
        await BumpMenusForGroupAsync(group, ct);
        StageAudit(scope.Store.StoreId, "catalog.modifier_created", "modifier", row.Id, null);
        try
        {
            if (await TrySaveAsync<CatalogModifierDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return DuplicateModifierName();
        }
        return CatalogResult<CatalogModifierDto>.Success(ToModifierDto(row));
    }

    public async Task<CatalogResult<CatalogModifierDto>> UpdateModifierAsync(
        Guid productId, Guid groupId, Guid modifierId, UpdateCatalogModifierRequest request,
        CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogModifierDto>("catalog.validation", "Modifier details are required.");
        if (await FirstValidationErrorAsync(_updateModifierValidator, request, ct) is { } error)
            return Fail<CatalogModifierDto>("catalog.validation", error);
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Product was not found.", 404);
        var group = await GroupRowForProductAsync(scope!, productId, groupId, ct);
        if (group is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier group was not found.", 404);
        var row = await ModifierRowAsync(groupId, modifierId, ct);
        if (row is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier was not found.", 404);
        return await UpdateModifierCoreAsync(scope!, group, row, request, ct);
    }

    private async Task<CatalogResult<CatalogModifierDto>> UpdateModifierCoreAsync(
        Scope scope, CatalogModifierGroup group, CatalogModifier row,
        UpdateCatalogModifierRequest request, CancellationToken ct)
    {
        if (CheckStamp<CatalogModifierDto>(request.ConcurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;

        var name = CleanText(request.Name)!;
        if (await NameTakenAsync(_db.Modifiers
                .Where(x => x.GroupId == group.Id && x.Id != row.Id).Select(x => x.Name), name, ct))
            return DuplicateModifierName();
        if (row.Name == name
            && row.PriceDelta == request.PriceDelta && row.DisplayOrder == request.DisplayOrder)
            return CatalogResult<CatalogModifierDto>.Success(ToModifierDto(row));

        var priceChanged = row.PriceDelta != request.PriceDelta;
        var oldDelta = row.PriceDelta;
        row.Name = name;
        row.PriceDelta = request.PriceDelta;
        row.DisplayOrder = request.DisplayOrder;
        Touch(row);
        await BumpMenusForGroupAsync(group, ct);
        StageAudit(scope.Store.StoreId,
            priceChanged ? "catalog.modifier_price_changed" : "catalog.modifier_updated",
            "modifier", row.Id,
            priceChanged ? $"price delta {FormatMoney(oldDelta)} -> {FormatMoney(request.PriceDelta)}" : null);
        if (priceChanged)
            await StageActivityAsync(scope, "prices",
                $"{row.Name} extra price changed",
                $"Extra choices: {group.Name}",
                Rs(oldDelta), Rs(request.PriceDelta), isLive: false,
                risk: PriceRisk(oldDelta, request.PriceDelta),
                branchId: null, branchName: null,
                targetKind: "foods", targetQuery: row.Name, ct);
        try
        {
            if (await TrySaveAsync<CatalogModifierDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return DuplicateModifierName();
        }
        return CatalogResult<CatalogModifierDto>.Success(ToModifierDto(row));
    }

    public Task<CatalogResult<CatalogModifierDto>> DeactivateModifierAsync(
        Guid productId, Guid groupId, Guid modifierId, CancellationToken ct = default)
        => SetModifierActiveAsync(productId, groupId, modifierId, false,
            "catalog.modifier_deactivated", ct);

    public Task<CatalogResult<CatalogModifierDto>> ActivateModifierAsync(
        Guid productId, Guid groupId, Guid modifierId, CancellationToken ct = default)
        => SetModifierActiveAsync(productId, groupId, modifierId, true,
            "catalog.modifier_activated", ct);

    private async Task<CatalogResult<CatalogModifierDto>> SetModifierActiveAsync(
        Guid productId, Guid groupId, Guid modifierId, bool active, string operation,
        CancellationToken ct)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogModifierDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Product was not found.", 404);
        var group = await GroupRowForProductAsync(scope!, productId, groupId, ct);
        if (group is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier group was not found.", 404);
        var row = await ModifierRowAsync(groupId, modifierId, ct);
        if (row is null)
            return Fail<CatalogModifierDto>("catalog.not_found", "Modifier was not found.", 404);
        return await SetModifierActiveCoreAsync(scope!, group, row, active, operation, ct);
    }

    private async Task<CatalogResult<CatalogModifierDto>> SetModifierActiveCoreAsync(
        Scope scope, CatalogModifierGroup group, CatalogModifier row,
        bool active, string operation, CancellationToken ct)
    {
        if (row.IsActive == active)
            return CatalogResult<CatalogModifierDto>.Success(ToModifierDto(row));
        row.IsActive = active;
        Touch(row);
        await BumpMenusForGroupAsync(group, ct);
        StageAudit(scope.Store.StoreId, operation, "modifier", row.Id, null);
        if (await TrySaveAsync<CatalogModifierDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogModifierDto>.Success(ToModifierDto(row));
    }

    // ---------------------------------------------------------------------------
    // Deletes (owner request 2026-12-14; reusable groups 2026-12-16).
    // Order lines snapshot variant/modifier names and prices as sold and
    // hold no FK into catalog, so history is never rewritten. Per-product
    // group DELETE is now UNASSIGN ONLY: the group, its choices and its
    // other foods survive; deleting the group itself is store-level.
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<bool>> DeleteVariantAsync(
        Guid productId, Guid variantId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<bool>("catalog.not_found", "Product was not found.", 404);
        var row = await VariantRowAsync(productId, variantId, ct);
        if (row is null)
            return Fail<bool>("catalog.not_found", "Variant was not found.", 404);
        var branchSizePrices = await _db.BranchVariantOverrides
            .Where(x => x.VariantId == row.Id).ToListAsync(ct);
        _db.BranchVariantOverrides.RemoveRange(branchSizePrices);
        _db.ProductVariants.Remove(row);
        await BumpMenusContainingProductAsync(productId, ct);
        StageAudit(scope!.Store.StoreId, "catalog.variant_deleted", "variant", row.Id, row.Name);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    public async Task<CatalogResult<bool>> DeleteModifierGroupAsync(
        Guid productId, Guid groupId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<bool>("catalog.not_found", "Product was not found.", 404);
        var row = await GroupRowForProductAsync(scope!, productId, groupId, ct);
        if (row is null)
            return Fail<bool>("catalog.not_found", "Modifier group was not found.", 404);
        var assignments = await _db.ProductModifierGroups
            .Where(x => x.ProductId == productId && x.GroupId == groupId).ToListAsync(ct);
        _db.ProductModifierGroups.RemoveRange(assignments);
        if (row.ProductId == productId)
        {
            // Clear the origin leg too, or the legacy fallback would put
            // the group straight back on this food.
            row.ProductId = null;
            Touch(row);
        }
        await BumpMenusContainingProductAsync(productId, ct);
        StageAudit(scope!.Store.StoreId, "catalog.modifier_group_unassigned",
            "modifier_group", row.Id, row.Name);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    public async Task<CatalogResult<bool>> DeleteModifierAsync(
        Guid productId, Guid groupId, Guid modifierId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var product = await ProductRowAsync(scope!, productId, ct);
        if (product is null)
            return Fail<bool>("catalog.not_found", "Product was not found.", 404);
        var group = await GroupRowForProductAsync(scope!, productId, groupId, ct);
        if (group is null)
            return Fail<bool>("catalog.not_found", "Modifier group was not found.", 404);
        var row = await ModifierRowAsync(groupId, modifierId, ct);
        if (row is null)
            return Fail<bool>("catalog.not_found", "Modifier was not found.", 404);
        return await DeleteModifierCoreAsync(scope!, group, row, ct);
    }

    private async Task<CatalogResult<bool>> DeleteModifierCoreAsync(
        Scope scope, CatalogModifierGroup group, CatalogModifier row, CancellationToken ct)
    {
        var branchPrices = await _db.BranchModifierOverrides
            .Where(x => x.ModifierId == row.Id).ToListAsync(ct);
        _db.BranchModifierOverrides.RemoveRange(branchPrices);
        _db.Modifiers.Remove(row);
        await BumpMenusForGroupAsync(group, ct);
        StageAudit(scope.Store.StoreId, "catalog.modifier_deleted", "modifier", row.Id, row.Name);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    /// <summary>BE-13: name uniqueness is case-insensitive, matching import
    /// name matching — "Large" and "large" must not coexist on one product.
    /// The candidate set is one product's/group's names (small), compared in
    /// memory; the exact-name unique indexes stay the race backstop (a
    /// case-variant race on PostgreSQL can still slip past both checks —
    /// closing that needs a functional unique index, a migration decision).</summary>
    private static async Task<bool> NameTakenAsync(
        IQueryable<string> candidateNames, string name, CancellationToken ct)
    {
        var names = await candidateNames.ToListAsync(ct);
        return names.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
    }

    // Internal since FluentValidation Stage 4: the variant/modifier request
    // validators delegate to this lifted helper verbatim.
    internal static string? ValidateNamedPrice(string? name, decimal price)
    {
        var cleanName = CleanText(name);
        if (cleanName is null || cleanName.Length > 120)
            return "A name of at most 120 characters is required.";
        if (ValidateMoney(price, "price") is { } moneyError) return moneyError;
        return null;
    }

    // Internal since FluentValidation Stage 4: the modifier-group request
    // validators delegate to this lifted helper verbatim.
    internal static string? ValidateGroup(
        string? name, bool isRequired, int min, int max)
    {
        var cleanName = CleanText(name);
        if (cleanName is null || cleanName.Length > 120)
            return "A group name of at most 120 characters is required.";
        // The modifier selection rules (spec §7.6): bounds must be sane, and a
        // required group must force at least one selection. The database check
        // constraint CK_CAT_ModifierGroups_SelectionRules backstops this.
        if (min < 0 || max < 1 || min > max || (isRequired && min < 1))
            return "Selection rules are invalid: minimum cannot be negative, maximum must be at least one, minimum cannot exceed maximum, and a required group needs a minimum of at least one.";
        return null;
    }

    private static CatalogResult<CatalogProductVariantDto> DuplicateVariantName()
        => Fail<CatalogProductVariantDto>("catalog.duplicate_variant_name",
            "A variant with that name already exists on this product.", 409);

    private static CatalogResult<CatalogModifierGroupDto> DuplicateGroupName()
        => Fail<CatalogModifierGroupDto>("catalog.duplicate_modifier_group_name",
            "A modifier group with that name already exists.", 409);

    private static CatalogResult<CatalogModifierDto> DuplicateModifierName()
        => Fail<CatalogModifierDto>("catalog.duplicate_modifier_name",
            "A modifier with that name already exists in this group.", 409);

    private Task<CatalogProductVariant?> VariantRowAsync(
        Guid productId, Guid variantId, CancellationToken ct)
        => _db.ProductVariants.FirstOrDefaultAsync(
            x => x.Id == variantId && x.ProductId == productId, ct);

    // Group ownership is already proven by the callers' StoreGroupRowAsync /
    // GroupRowForProductAsync resolution before every call, so the
    // group-scoped lookup is sufficient — same discipline as VariantRowAsync.
    private Task<CatalogModifier?> ModifierRowAsync(
        Guid groupId, Guid modifierId, CancellationToken ct)
        => _db.Modifiers.FirstOrDefaultAsync(
            x => x.Id == modifierId && x.GroupId == groupId, ct);

    private void Touch(CatalogProductVariant row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private void Touch(CatalogModifierGroup row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private void Touch(CatalogModifier row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private static CatalogProductVariantDto ToVariantDto(CatalogProductVariant row) => new(
        row.Id, row.ProductId, row.Name, row.Price, row.DisplayOrder,
        row.IsActive, row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp);

    private static CatalogModifierDto ToModifierDto(CatalogModifier row) => new(
        row.Id, row.GroupId, row.Name, row.PriceDelta, row.DisplayOrder,
        row.IsActive, row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp);

    private static CatalogModifierGroupDto ToGroupDto(
        CatalogModifierGroup row,
        IReadOnlyList<CatalogAssignedProductDto>? assignedProducts = null) => new(
        row.Id, row.ProductId, row.Name, row.IsRequired,
        row.MinSelections, row.MaxSelections, row.DisplayOrder, row.IsActive,
        row.Modifiers.OrderBy(m => m.DisplayOrder).ThenBy(m => m.Name).ThenBy(m => m.Id)
            .Select(ToModifierDto).ToArray(),
        row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp,
        assignedProducts ?? Array.Empty<CatalogAssignedProductDto>());
}
