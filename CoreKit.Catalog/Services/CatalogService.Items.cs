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
            Id = Guid.NewGuid(), MenuId = menu!.Id, Name = name, NameUrdu = CleanText(request.NameUrdu),
            // QA-02 append-order: the default DisplayOrder (0) means "put it
            // after what exists" once anything exists — imported/added
            // sections keep creation (sheet) order instead of all tying at 0.
            // An explicit non-zero order is honoured as supplied.
            DisplayOrder = request.DisplayOrder == 0 && existingSections.Count > 0
                ? existingSections.Max(x => x.DisplayOrder) + 1
                : request.DisplayOrder,
            IsActive = true, CreatedAtUtc = UtcNow, CreatedBy = ActorId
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
        if (row.Name == name && row.NameUrdu == CleanText(request.NameUrdu)
            && row.DisplayOrder == request.DisplayOrder)
            return CatalogResult<CatalogMenuSectionDto>.Success(ToDto(row));

        row.Name = name;
        row.NameUrdu = CleanText(request.NameUrdu);
        row.DisplayOrder = request.DisplayOrder;
        Touch(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId, "catalog.section_updated", "menu_section", row.Id, null);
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
            Description = CleanText(request.Description), DescriptionUrdu = CleanText(request.DescriptionUrdu),
            IsAvailable = request.IsAvailable, DineIn = request.DineIn, Takeaway = request.Takeaway,
            WhatsAppOrdering = request.WhatsAppOrdering, Delivery = request.Delivery,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.MenuItems.Add(row);
        TouchMenu(menu);
        StageAudit(scope.Store.StoreId, "catalog.menu_item_added", "menu_item", row.Id, null);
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
        if (request.SectionId is { } sectionId && await SectionRowAsync(menu!, sectionId, ct) is null)
            return Fail<CatalogMenuItemDto>("catalog.not_found", "Section was not found.", 404);
        if (await _db.MenuItems.AnyAsync(
                x => x.MenuId == menu!.Id && x.ProductId == row.ProductId && x.SectionId == request.SectionId && x.Id != row.Id, ct))
            return Fail<CatalogMenuItemDto>("catalog.duplicate_item",
                "That product is already placed in this section of the menu.", 409);

        // BE-15: identical replace — no revision bump, no audit.
        if (row.SectionId == request.SectionId && row.Price == request.Price
            && row.Description == CleanText(request.Description)
            && row.DescriptionUrdu == CleanText(request.DescriptionUrdu)
            && row.DisplayOrder == request.DisplayOrder
            && row.IsAvailable == request.IsAvailable && row.DineIn == request.DineIn
            && row.Takeaway == request.Takeaway && row.WhatsAppOrdering == request.WhatsAppOrdering
            && row.Delivery == request.Delivery)
        {
            var currentProduct = await ProductRowAsync(scope, row.ProductId, ct);
            return CatalogResult<CatalogMenuItemDto>.Success(await ToItemDtoAsync(row, currentProduct, ct));
        }

        // A price-bearing change is audited distinctly (spec §16).
        var priceChanged = row.Price != request.Price;
        var oldItemPrice = row.Price;
        row.SectionId = request.SectionId;
        row.Price = request.Price;
        row.Description = CleanText(request.Description);
        row.DescriptionUrdu = CleanText(request.DescriptionUrdu);
        row.DisplayOrder = request.DisplayOrder;
        row.IsAvailable = request.IsAvailable;
        row.DineIn = request.DineIn;
        row.Takeaway = request.Takeaway;
        row.WhatsAppOrdering = request.WhatsAppOrdering;
        row.Delivery = request.Delivery;
        Touch(row);
        TouchMenu(menu!);
        StageAudit(scope.Store.StoreId, priceChanged ? "catalog.menu_item_price_changed" : "catalog.menu_item_updated",
            "menu_item", row.Id,
            priceChanged ? $"price {FormatNullableMoney(oldItemPrice)} -> {FormatNullableMoney(request.Price)}" : null);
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
        _db.MenuItems.Remove(row);
        TouchMenu(menu!);
        StageAudit(scope!.Store.StoreId, "catalog.menu_item_removed", "menu_item", row.Id, null);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return CatalogResult<bool>.Success(true);
    }

    // ---------------------------------------------------------------------------

    private Task<CatalogMenuSection?> SectionRowAsync(CatalogMenu menu, Guid sectionId, CancellationToken ct)
        => _db.MenuSections.FirstOrDefaultAsync(x => x.Id == sectionId && x.MenuId == menu.Id, ct);

    private Task<CatalogMenuItem?> ItemRowAsync(CatalogMenu menu, Guid itemId, CancellationToken ct)
        => _db.MenuItems.FirstOrDefaultAsync(x => x.Id == itemId && x.MenuId == menu.Id, ct);

    // Internal since FluentValidation Stage 4: the section request validators
    // delegate to this lifted helper verbatim.
    internal static string? ValidateSection(string? name, string? nameUrdu)
    {
        var cleanName = CleanText(name);
        if (cleanName is null || cleanName.Length > 120) return "A section name of at most 120 characters is required.";
        if (CleanText(nameUrdu) is { Length: > 160 }) return "The Urdu name must be at most 160 characters.";
        return null;
    }

    // Internal since FluentValidation Stage 4: the menu-item request
    // validators delegate to this lifted helper verbatim.
    internal static string? ValidateItem(decimal? price, string? description, string? descriptionUrdu)
    {
        if (ValidateMoney(price, "price") is { } moneyError) return moneyError;
        if (CleanText(description) is { Length: > 1000 }) return "The description must be at most 1000 characters.";
        if (CleanText(descriptionUrdu) is { Length: > 1000 }) return "The Urdu description must be at most 1000 characters.";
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
