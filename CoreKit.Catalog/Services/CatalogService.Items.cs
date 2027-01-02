using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// Menu content: sections and item placements. Every operation resolves the menu
/// inside the caller's own store first (a foreign menu is catalog.not_found), the
/// archived freeze applies to all content edits, and every mutation bumps the
/// menu's draft revision through TouchMenu — that increment is what separates the
/// draft from the published snapshot (D-076 decision 5).
/// </summary>
public sealed partial class CatalogService
{
    // ---------------------------------------------------------------------------
    // Sections
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogMenuSectionDto>> CreateSectionAsync(Guid menuId, CreateCatalogMenuSectionRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuSectionDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        return await CreateSectionCoreAsync(scope!, menuId, request, ct);
    }

    private async Task<CatalogResult<CatalogMenuSectionDto>> CreateSectionCoreAsync(
        Scope scope, Guid menuId, CreateCatalogMenuSectionRequest request, CancellationToken ct)
    {
        if (request is null) return Fail<CatalogMenuSectionDto>("catalog.validation", "Section details are required.");
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogMenuSectionDto>(scope, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateSection call ran: CreateCatalogMenuSectionRequestValidator
        // delegates to that same lifted helper.
        if (await FirstValidationErrorAsync(_createSectionValidator, request, ct) is { } error)
            return Fail<CatalogMenuSectionDto>("catalog.validation", error);

        var name = CleanText(request.Name)!;
        // BE-13: section identity is case-insensitive for the merchant (the
        // import section cache already matches this way) — "Burgers" and
        // "burgers" must not coexist. Checked in memory (a menu's section
        // set is small); the exact-name unique index stays the race backstop.
        var existingSections = await _db.MenuSections.AsNoTracking()
            .Where(x => x.MenuId == menu!.Id).ToListAsync(ct);
        if (existingSections.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            return Fail<CatalogMenuSectionDto>("catalog.section_name_taken", "A section with that name already exists on this menu.", 409);

        var row = new CatalogMenuSection
        {
            Id = Guid.NewGuid(), MenuId = menu!.Id, Name = name, // QA-02 append-order: the default DisplayOrder (0) means "put it
            // after what exists" once anything exists — imported/added
            // sections keep creation (sheet) order instead of all tying at 0.
            // An explicit non-zero order is honoured as supplied.
            DisplayOrder = request.DisplayOrder == 0 && existingSections.Count > 0
                ? existingSections.Max(x => x.DisplayOrder) + 1
                : request.DisplayOrder,
            IsActive = true, ShowFrom = request.ShowFrom, ShowTo = request.ShowTo,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.MenuSections.Add(row);
        TouchMenu(menu);
        StageAudit(scope.Store.StoreId, "catalog.section_created", "menu_section", row.Id, null);
        try
        {
            if (await TrySaveAsync<CatalogMenuSectionDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return Fail<CatalogMenuSectionDto>("catalog.section_name_taken", "A section with that name already exists on this menu.", 409);
        }
        return CatalogResult<CatalogMenuSectionDto>.Success(ToDto(row));
    }

    public async Task<CatalogResult<CatalogMenuSectionDto>> UpdateSectionAsync(Guid menuId, Guid sectionId, UpdateCatalogMenuSectionRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuSectionDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null) return Fail<CatalogMenuSectionDto>("catalog.validation", "Section details are required.");
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogMenuSectionDto>(scope!, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        var row = await SectionRowAsync(menu!, sectionId, ct);
        if (row is null) return Fail<CatalogMenuSectionDto>("catalog.not_found", "Section was not found.", 404);
        // Shape validation (FluentValidation Stage 4): UpdateCatalogMenuSectionRequestValidator
        // delegates to the lifted ValidateSection helper.
        if (await FirstValidationErrorAsync(_updateSectionValidator, request, ct) is { } error)
            return Fail<CatalogMenuSectionDto>("catalog.validation", error);
        if (CheckStamp<CatalogMenuSectionDto>(request.ConcurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;

        var name = CleanText(request.Name)!;
        var siblingNames = await _db.MenuSections.AsNoTracking()
            .Where(x => x.MenuId == menu!.Id && x.Id != row.Id).Select(x => x.Name).ToListAsync(ct);
        if (siblingNames.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)))
            return Fail<CatalogMenuSectionDto>("catalog.section_name_taken", "A section with that name already exists on this menu.", 409);
        // BE-15: identical replace — no revision bump, no audit.
        if (row.Name == name
            && row.DisplayOrder == request.DisplayOrder
            && row.ShowFrom == request.ShowFrom
            && row.ShowTo == request.ShowTo)
            return CatalogResult<CatalogMenuSectionDto>.Success(ToDto(row));

        var seasonalChanged = row.ShowFrom != request.ShowFrom || row.ShowTo != request.ShowTo;
        var oldWindow = SeasonalWords(row.ShowFrom, row.ShowTo);
        row.Name = name;
        row.DisplayOrder = request.DisplayOrder;
        row.ShowFrom = request.ShowFrom;
        row.ShowTo = request.ShowTo;
        Touch(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId, "catalog.section_updated", "menu_section", row.Id, null);
        if (seasonalChanged)
            await StageActivityAsync(scope!, "menu",
                request.ShowFrom is null && request.ShowTo is null
                    ? $"{row.Name} group now shows always"
                    : $"{row.Name} group show dates changed",
                "Seasonal group", oldWindow, SeasonalWords(request.ShowFrom, request.ShowTo),
                isLive: false, risk: false, branchId: null, branchName: null,
                targetKind: "menu", targetQuery: row.Name, ct);
        try
        {
            if (await TrySaveAsync<CatalogMenuSectionDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return Fail<CatalogMenuSectionDto>("catalog.section_name_taken", "A section with that name already exists on this menu.", 409);
        }
        return CatalogResult<CatalogMenuSectionDto>.Success(ToDto(row));
    }

    public Task<CatalogResult<CatalogMenuSectionDto>> DeactivateSectionAsync(Guid menuId, Guid sectionId, CancellationToken ct = default)
        => SetSectionActiveAsync(menuId, sectionId, active: false, "catalog.section_deactivated", ct);

    public Task<CatalogResult<CatalogMenuSectionDto>> ActivateSectionAsync(Guid menuId, Guid sectionId, CancellationToken ct = default)
        => SetSectionActiveAsync(menuId, sectionId, active: true, "catalog.section_activated", ct);

    private async Task<CatalogResult<CatalogMenuSectionDto>> SetSectionActiveAsync(
        Guid menuId, Guid sectionId, bool active, string operation, CancellationToken ct)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuSectionDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogMenuSectionDto>(scope!, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        var row = await SectionRowAsync(menu!, sectionId, ct);
        if (row is null) return Fail<CatalogMenuSectionDto>("catalog.not_found", "Section was not found.", 404);
        if (row.IsActive == active) return CatalogResult<CatalogMenuSectionDto>.Success(ToDto(row));
        row.IsActive = active;
        Touch(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId, operation, "menu_section", row.Id, null);
        if (await TrySaveAsync<CatalogMenuSectionDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogMenuSectionDto>.Success(ToDto(row));
    }

    /// <summary>Deletes a category (Menu Builder 2026-12-16): placements
    /// become unsectioned, foods are kept, the draft bumps once. Refused
    /// when unsectioning would duplicate an existing unsectioned placement
    /// of the same food on this menu — the owner moves/removes that one
    /// first, nothing is silently merged or dropped.</summary>
    public async Task<CatalogResult<bool>> DeleteSectionAsync(
        Guid menuId, Guid sectionId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var (menuFailure, menu) = await LoadEditableMenuAsync<bool>(scope!, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        var row = await SectionRowAsync(menu!, sectionId, ct);
        if (row is null)
            return Fail<bool>("catalog.not_found", "Section was not found.", 404);

        var placements = await _db.MenuItems
            .Where(x => x.MenuId == menu!.Id && x.SectionId == sectionId).ToListAsync(ct);
        if (placements.Count > 0)
        {
            var placedProductIds = placements.Select(x => x.ProductId).Distinct().ToArray();
            var unsectionedProductIds = await _db.MenuItems.AsNoTracking()
                .Where(x => x.MenuId == menu.Id && x.SectionId == null
                    && placedProductIds.Contains(x.ProductId))
                .Select(x => x.ProductId).Distinct().ToListAsync(ct);
            if (unsectionedProductIds.Count > 0)
            {
                var clashName = await _db.Products.AsNoTracking()
                    .Where(x => x.Id == unsectionedProductIds[0])
                    .Select(x => x.Name).FirstOrDefaultAsync(ct);
                return Fail<bool>("catalog.duplicate_item",
                    $"'{clashName ?? "A food"}' is already on this menu without a category, so this category cannot be deleted yet — move or remove that placement first. No foods were changed.",
                    409);
            }
        }
        foreach (var placement in placements)
        {
            placement.SectionId = null;
            Touch(placement);
        }
        _db.MenuSections.Remove(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId, "catalog.section_deleted", "menu_section", row.Id, row.Name);
        try
        {
            if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent placement won the duplicate-unsectioned partial
            // unique index between the pre-check and this save: the same
            // plain 409 refusal, never a 500 (review minor 1).
            _db.ChangeTracker.Clear();
            return Fail<bool>("catalog.duplicate_item",
                "A food in this category is already on this menu without a category, so this category cannot be deleted yet — move or remove that placement first. No foods were changed.",
                409);
        }
        return CatalogResult<bool>.Success(true);
    }

    /// <summary>Duplicates a category (Menu Builder 2026-12-16): the copy
    /// appends after the menu's categories, name suffixed " (Copy)" (then
    /// " (Copy 2)"… when taken), active state preserved; placements and
    /// their branch overrides are copied as new placements.</summary>
    public async Task<CatalogResult<CatalogMenuSectionDto>> CopySectionAsync(
        Guid menuId, Guid sectionId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuSectionDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogMenuSectionDto>(
            scope!, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        var source = await SectionRowAsync(menu!, sectionId, ct);
        if (source is null)
            return Fail<CatalogMenuSectionDto>("catalog.not_found", "Section was not found.", 404);

        var siblings = await _db.MenuSections.AsNoTracking()
            .Where(x => x.MenuId == menu!.Id).ToListAsync(ct);
        string copyName;
        for (var attempt = 1; ; attempt++)
        {
            var suffix = attempt == 1 ? CopySuffix : $" (Copy {attempt})";
            copyName = source.Name.Length + suffix.Length <= 120
                ? source.Name + suffix
                : source.Name[..(120 - suffix.Length)] + suffix;
            if (siblings.All(x => !string.Equals(x.Name, copyName, StringComparison.OrdinalIgnoreCase)))
                break;
        }
        var copy = new CatalogMenuSection
        {
            Id = Guid.NewGuid(), MenuId = menu!.Id, Name = copyName,
            DisplayOrder = siblings.Count == 0 ? source.DisplayOrder
                : siblings.Max(x => x.DisplayOrder) + 1,
            IsActive = source.IsActive, ShowFrom = source.ShowFrom, ShowTo = source.ShowTo,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.MenuSections.Add(copy);

        var placements = await _db.MenuItems.AsNoTracking()
            .Where(x => x.MenuId == menu.Id && x.SectionId == sectionId)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id)
            .Include(x => x.BranchOverrides)
            .ToListAsync(ct);
        foreach (var placement in placements)
        {
            var itemCopy = new CatalogMenuItem
            {
                Id = Guid.NewGuid(), MenuId = menu.Id, SectionId = copy.Id,
                ProductId = placement.ProductId, DisplayOrder = placement.DisplayOrder,
                Price = placement.Price, Description = placement.Description,
                IsAvailable = placement.IsAvailable, SoldOutUntilUtc = placement.SoldOutUntilUtc,
                DineIn = placement.DineIn,
                Takeaway = placement.Takeaway, WhatsAppOrdering = placement.WhatsAppOrdering,
                Delivery = placement.Delivery, CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.MenuItems.Add(itemCopy);
            foreach (var branchOverride in placement.BranchOverrides)
                _db.BranchItemOverrides.Add(new CatalogBranchItemOverride
                {
                    Id = Guid.NewGuid(), MenuItemId = itemCopy.Id,
                    BranchId = branchOverride.BranchId, Price = branchOverride.Price,
                    IsAvailable = branchOverride.IsAvailable,
                    SoldOutUntilUtc = branchOverride.SoldOutUntilUtc,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                });
        }
        TouchMenu(menu);
        StageAudit(scope!.Store.StoreId, "catalog.section_copied", "menu_section", copy.Id,
            $"copied from {source.Id:N}");
        await StageActivityAsync(scope!, "menu",
            $"Group copied: {copyName}", $"Copied from {source.Name}",
            null, null, isLive: false, risk: placements.Count >= LargeBulkRiskCount,
            branchId: null, branchName: null,
            targetKind: "menu", targetQuery: copyName, ct,
            batchCount: Math.Max(1, placements.Count));
        try
        {
            if (await TrySaveAsync<CatalogMenuSectionDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return Fail<CatalogMenuSectionDto>("catalog.section_name_taken",
                "A section with that name already exists on this menu.", 409);
        }
        return CatalogResult<CatalogMenuSectionDto>.Success(ToDto(copy));
    }

    // ---------------------------------------------------------------------------
    // Menu items (placements)
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogMenuItemDto>> AddMenuItemAsync(Guid menuId, CreateCatalogMenuItemRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuItemDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        return await AddMenuItemCoreAsync(scope!, menuId, request, ct);
    }

    private async Task<CatalogResult<CatalogMenuItemDto>> AddMenuItemCoreAsync(
        Scope scope, Guid menuId, CreateCatalogMenuItemRequest request, CancellationToken ct)
    {
        if (request is null) return Fail<CatalogMenuItemDto>("catalog.validation", "Menu item details are required.");
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogMenuItemDto>(scope, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        // Shape validation (FluentValidation Stage 4): CreateCatalogMenuItemRequestValidator
        // delegates to the lifted ValidateItem helper.
        if (await FirstValidationErrorAsync(_createItemValidator, request, ct) is { } error)
            return Fail<CatalogMenuItemDto>("catalog.validation", error);
        // Owner rule 2026-12-16: without a category/group, a food is not
        // added to a menu. Existing unsectioned placements (e.g. after a
        // category delete) stay editable, but no new one is created.
        if (request.SectionId is null)
            return Fail<CatalogMenuItemDto>("catalog.validation",
                "Pick a group for this food, or make a new group.");

        // The product must be one of the caller's own store's products; a foreign
        // product id answers exactly like a missing one (catalog.not_found).
        var product = await ProductRowAsync(scope, request.ProductId, ct);
        if (product is null) return Fail<CatalogMenuItemDto>("catalog.not_found", "Product was not found.", 404);
        // The section, when supplied, must belong to THIS menu — same rule.
        CatalogMenuSection? section = null;
        if (request.SectionId is { } sectionId)
        {
            section = await SectionRowAsync(menu!, sectionId, ct);
            if (section is null) return Fail<CatalogMenuItemDto>("catalog.not_found", "Section was not found.", 404);
        }
        if (await _db.MenuItems.AnyAsync(
                x => x.MenuId == menu!.Id && x.ProductId == request.ProductId && x.SectionId == request.SectionId, ct))
            return Fail<CatalogMenuItemDto>("catalog.duplicate_item",
                "That product is already placed in this section of the menu; place it in another section or update the existing placement.", 409);

        // QA-02 append-order within the item's section group (unsectioned is
        // its own group): default 0 appends after the group's current max,
        // so adds/imports keep arrival order; explicit non-zero is honoured.
        var displayOrder = request.DisplayOrder;
        if (displayOrder == 0)
        {
            var groupOrders = await _db.MenuItems.AsNoTracking()
                .Where(x => x.MenuId == menu!.Id && x.SectionId == request.SectionId)
                .Select(x => x.DisplayOrder).ToListAsync(ct);
            if (groupOrders.Count > 0) displayOrder = groupOrders.Max() + 1;
        }
        var row = new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menu!.Id, SectionId = request.SectionId, ProductId = request.ProductId,
            DisplayOrder = displayOrder, Price = request.Price,
            Description = CleanText(request.Description), IsAvailable = request.IsAvailable, DineIn = request.DineIn, Takeaway = request.Takeaway,
            WhatsAppOrdering = request.WhatsAppOrdering, Delivery = request.Delivery,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.MenuItems.Add(row);
        TouchMenu(menu);
        StageAudit(scope.Store.StoreId, "catalog.menu_item_added", "menu_item", row.Id, null);
        await StageActivityAsync(scope, "menu",
            product.IsDeal ? $"Deal added to menu: {product.Name}" : $"Food added to menu: {product.Name}",
            section is null ? null : $"Group: {section.Name}",
            null, Rs(request.Price ?? product.BasePrice), isLive: false,
            risk: (request.Price ?? product.BasePrice) is 0m,
            branchId: null, branchName: null,
            targetKind: "foods", targetQuery: product.Name, ct);
        try
        {
            if (await TrySaveAsync<CatalogMenuItemDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent add won the partial unique index (the duplicate rule's
            // database backstop): the same outcome as the pre-insert check.
            _db.ChangeTracker.Clear();
            return Fail<CatalogMenuItemDto>("catalog.duplicate_item",
                "That product is already placed in this section of the menu; place it in another section or update the existing placement.", 409);
        }
        return CatalogResult<CatalogMenuItemDto>.Success(await ToItemDtoAsync(row, product, ct));
    }

    public async Task<CatalogResult<CatalogMenuItemDto>> UpdateMenuItemAsync(Guid menuId, Guid itemId, UpdateCatalogMenuItemRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuItemDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        return await UpdateMenuItemCoreAsync(scope!, menuId, itemId, request, ct);
    }

    private async Task<CatalogResult<CatalogMenuItemDto>> UpdateMenuItemCoreAsync(
        Scope scope, Guid menuId, Guid itemId, UpdateCatalogMenuItemRequest request, CancellationToken ct)
    {
        if (request is null) return Fail<CatalogMenuItemDto>("catalog.validation", "Menu item details are required.");
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogMenuItemDto>(scope, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        var row = await ItemRowAsync(menu!, itemId, ct);
        if (row is null) return Fail<CatalogMenuItemDto>("catalog.not_found", "Menu item was not found.", 404);
        // Shape validation (FluentValidation Stage 4): UpdateCatalogMenuItemRequestValidator
        // delegates to the lifted ValidateItem helper.
        if (await FirstValidationErrorAsync(_updateItemValidator, request, ct) is { } error)
            return Fail<CatalogMenuItemDto>("catalog.validation", error);
        if (CheckStamp<CatalogMenuItemDto>(request.ConcurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;
        // Owner rule 2026-12-16: a grouped food cannot be moved to no
        // group. A food already without a group (legacy/category delete)
        // may still be edited and saved until it is regrouped.
        if (row.SectionId is not null && request.SectionId is null)
            return Fail<CatalogMenuItemDto>("catalog.validation",
                "Pick a group for this food, or make a new group.");
        if (request.SectionId is { } sectionId && await SectionRowAsync(menu!, sectionId, ct) is null)
            return Fail<CatalogMenuItemDto>("catalog.not_found", "Section was not found.", 404);
        if (await _db.MenuItems.AnyAsync(
                x => x.MenuId == menu!.Id && x.ProductId == row.ProductId && x.SectionId == request.SectionId && x.Id != row.Id, ct))
            return Fail<CatalogMenuItemDto>("catalog.duplicate_item",
                "That product is already placed in this section of the menu.", 409);

        if (ValidateSoldOutMode(request.SoldOutMode) is { } modeError)
            return Fail<CatalogMenuItemDto>("catalog.validation", modeError);
        var soldOutUntil = await SoldOutExpiryAsync(
            scope, request.IsAvailable, request.SoldOutMode, branchId: null, ct);
        // BE-15: identical replace — no revision bump, no audit.
        if (row.SectionId == request.SectionId && row.Price == request.Price
            && row.Description == CleanText(request.Description)
            && row.DisplayOrder == request.DisplayOrder
            && row.IsAvailable == request.IsAvailable && row.DineIn == request.DineIn
            && row.Takeaway == request.Takeaway && row.WhatsAppOrdering == request.WhatsAppOrdering
            && row.Delivery == request.Delivery
            && row.SoldOutUntilUtc == soldOutUntil)
        {
            var currentProduct = await ProductRowAsync(scope, row.ProductId, ct);
            return CatalogResult<CatalogMenuItemDto>.Success(await ToItemDtoAsync(row, currentProduct, ct));
        }

        // A price-bearing change is audited distinctly (spec §16).
        var priceChanged = row.Price != request.Price;
        var oldItemPrice = row.Price;
        var soldChanged = row.IsAvailable != request.IsAvailable
            || row.SoldOutUntilUtc != soldOutUntil;
        var wasAvailable = row.IsAvailable;
        row.SectionId = request.SectionId;
        row.Price = request.Price;
        row.Description = CleanText(request.Description);
        row.DisplayOrder = request.DisplayOrder;
        row.IsAvailable = request.IsAvailable;
        row.SoldOutUntilUtc = soldOutUntil;
        row.DineIn = request.DineIn;
        row.Takeaway = request.Takeaway;
        row.WhatsAppOrdering = request.WhatsAppOrdering;
        row.Delivery = request.Delivery;
        Touch(row);
        TouchMenu(menu!);
        StageAudit(scope.Store.StoreId, priceChanged ? "catalog.menu_item_price_changed" : "catalog.menu_item_updated",
            "menu_item", row.Id,
            priceChanged ? $"price {FormatNullableMoney(oldItemPrice)} -> {FormatNullableMoney(request.Price)}" : null);
        if (priceChanged || soldChanged)
        {
            var productName = (await ProductRowAsync(scope, row.ProductId, ct))?.Name ?? "Food";
            if (priceChanged)
                await StageActivityAsync(scope, "prices",
                    $"{productName} menu price changed", "Shared menu price changed",
                    Rs(oldItemPrice), Rs(request.Price), isLive: false,
                    risk: PriceRisk(oldItemPrice, request.Price),
                    branchId: null, branchName: null,
                    targetKind: "foods", targetQuery: productName, ct);
            if (soldChanged)
                await StageActivityAsync(scope, "sold",
                    request.IsAvailable
                        ? $"{productName} selling again"
                        : soldOutUntil is not null
                            ? $"{productName} sold out today"
                            : $"{productName} sold out",
                    soldOutUntil is not null && !request.IsAvailable
                        ? "Back tomorrow morning by itself" : null,
                    wasAvailable ? "Selling" : "Sold out",
                    request.IsAvailable ? "Selling"
                        : soldOutUntil is not null ? "Sold out today" : "Sold out",
                    // Draft placement leg: customers see this only
                    // after the next publish, never live at once
                    // (the branch sold-here leg is the auto-live one).
                    isLive: false, risk: false, branchId: null, branchName: null,
                    targetKind: "foods", targetQuery: productName, ct);
        }
        try
        {
            if (await TrySaveAsync<CatalogMenuItemDto>(ct) is { } conflict) return conflict;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return Fail<CatalogMenuItemDto>("catalog.duplicate_item",
                "That product is already placed in this section of the menu.", 409);
        }
        var product = await ProductRowAsync(scope, row.ProductId, ct);
        return CatalogResult<CatalogMenuItemDto>.Success(await ToItemDtoAsync(row, product, ct));
    }

    public async Task<CatalogResult<bool>> RemoveMenuItemAsync(Guid menuId, Guid itemId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<bool>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var (menuFailure, menu) = await LoadEditableMenuAsync<bool>(scope!, menuId, ct);
        if (menuFailure is not null) return menuFailure;
        var row = await ItemRowAsync(menu!, itemId, ct);
        if (row is null) return Fail<bool>("catalog.not_found", "Menu item was not found.", 404);
        // A DRAFT placement is removable outright: no history references a draft
        // row — the published snapshot is a denormalized copy (D-076). Branch
        // overrides on the placement cascade with it (Phase 3).
        var removedName = (await ProductRowAsync(scope!, row.ProductId, ct))?.Name ?? "Food";
        _db.MenuItems.Remove(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId, "catalog.menu_item_removed", "menu_item", row.Id, null);
        await StageActivityAsync(scope!, "menu",
            $"{removedName} removed from menu", null,
            "On menu", "Removed", isLive: false, risk: true,
            branchId: null, branchName: null,
            targetKind: "menu", targetQuery: removedName, ct, isDeleted: true);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    // ---------------------------------------------------------------------------

    private static string SeasonalWords(DateOnly? from, DateOnly? to)
        => from is null && to is null ? "Shows always"
            : $"{from?.ToString("yyyy-MM-dd") ?? "…"} to {to?.ToString("yyyy-MM-dd") ?? "…"}";

    private Task<CatalogMenuSection?> SectionRowAsync(CatalogMenu menu, Guid sectionId, CancellationToken ct)
        => _db.MenuSections.FirstOrDefaultAsync(x => x.Id == sectionId && x.MenuId == menu.Id, ct);

    private Task<CatalogMenuItem?> ItemRowAsync(CatalogMenu menu, Guid itemId, CancellationToken ct)
        => _db.MenuItems.FirstOrDefaultAsync(x => x.Id == itemId && x.MenuId == menu.Id, ct);

    // Internal since FluentValidation Stage 4: the section request validators
    // delegate to this lifted helper verbatim.
    internal static string? ValidateSection(string? name,
        DateOnly? showFrom = null, DateOnly? showTo = null)
    {
        var cleanName = CleanText(name);
        if (cleanName is null || cleanName.Length > 120) return "A section name of at most 120 characters is required.";
        if (showFrom is { } from && showTo is { } to && from > to)
            return "The group cannot stop showing before it starts showing — check the show-from and show-to dates.";
        return null;
    }

    // Internal since FluentValidation Stage 4: the menu-item request
    // validators delegate to this lifted helper verbatim.
    internal static string? ValidateItem(decimal? price, string? description)
    {
        if (ValidateMoney(price, "price") is { } moneyError) return moneyError;
        if (CleanText(description) is { Length: > 100 }) return "The description must be at most 100 characters.";
        return null;
    }

    private void Touch(CatalogMenuSection row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private void Touch(CatalogMenuItem row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }
}
