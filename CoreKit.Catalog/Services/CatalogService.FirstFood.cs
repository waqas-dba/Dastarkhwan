using System.Security.Cryptography;
using System.Text;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Catalog.Services;

/// <summary>
/// OB-08 idempotent first-food composite. The product id is derived
/// deterministically from (tenant, idempotency key) — SHA-256, first 16
/// bytes — so the product primary key itself is the idempotency record:
/// no new table, and a concurrent same-key create loses to the PK (or the
/// section-name / duplicate-placement unique indexes) and replays the
/// winner. Everything (ensured section + product + placement + audits +
/// menu revision) lands in ONE SaveChanges, so partial state — a product
/// with no group, the pre-OB-08 onboarding failure — cannot persist.
/// Replay compares the request against the stored rows: identical details
/// return the original ids; different details under the same key are a
/// 409 catalog.idempotency_conflict (the client must mint a new key when
/// the owner changes the details). A placement removed / section deleted
/// since the first attempt is repaired by the retry instead of duplicated.
/// </summary>
public sealed partial class CatalogService
{
    public async Task<CatalogResult<CatalogFirstFoodDto>> CreateFirstFoodAsync(
        CreateCatalogFirstFoodRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogFirstFoodDto>(
            CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CatalogFirstFoodDto>("catalog.validation", "Food details are required.");
        await using var mediaLock = await AcquireMediaLockAsync(request.ImageUrl, scope!.TenantId, ct);

        var key = CleanText(request.IdempotencyKey);
        // OB-09: collect every field problem in one answer; detail
        // remains the first message, as before.
        var fieldErrors = new List<CatalogFieldError>();
        if (key is null || key.Length > 128)
            fieldErrors.Add(new CatalogFieldError("idempotencyKey",
                "A retry key of at most 128 characters is required."));
        if (ValidateSection(request.SectionName) is { } sectionError)
            fieldErrors.Add(new CatalogFieldError("sectionName", sectionError));
        if (ValidateProduct(request.ProductName, request.Description, request.ImageUrl,
                request.Price, "PKR") is { } productError)
            fieldErrors.Add(new CatalogFieldError("productName", productError));
        else if (!IsAcceptableImageUrl(request.ImageUrl, scope!.TenantId))
            fieldErrors.Add(new CatalogFieldError("imageUrl",
                "The product image must be this tenant's uploaded media URL or an absolute https URL."));
        if (fieldErrors.Count == 0
            && !await IsStoredPublicPictureAsync(request.ImageUrl, scope!.TenantId, ct))
            fieldErrors.Add(new CatalogFieldError("imageUrl",
                "That picture is not in your saved photos. Please upload it or choose it from your saved photos."));
        if (fieldErrors.Count > 0)
            return Fail<CatalogFirstFoodDto>("catalog.validation",
                new ValidationFailure(fieldErrors[0].Message, fieldErrors));

        var productId = FirstFoodProductId(scope.TenantId, key);

        // At most two attempts: the second runs only when a concurrent
        // create won a unique index (same key → replay the winner; same
        // section name under another key → reuse the winner's section).
        // ONLY a PostgreSQL unique violation (SQLSTATE 23505) proves
        // that race — the D-036 discipline every other Catalog save
        // follows. Any other DbUpdateException (FK, check constraint,
        // connection loss mid-save) surfaces as itself instead of
        // being retried into a replay/conflict answer that would mask
        // a real failure — or, worse, succeed on the second attempt
        // and report a clean create over a half-diagnosed first one.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CreateFirstFoodAttemptAsync(scope, request, productId, ct);
            }
            catch (DbUpdateException ex) when (attempt == 1
                && !ct.IsCancellationRequested && IsUniqueViolation(ex))
            {
                _db.ChangeTracker.Clear();
                var winner = await ProductRowAsync(scope, productId, ct);
                if (winner is null && !await SectionNameExistsAsync(scope, request.SectionName, ct))
                    throw;
            }
        }
    }

    private async Task<CatalogResult<CatalogFirstFoodDto>> CreateFirstFoodAttemptAsync(
        Scope scope, CreateCatalogFirstFoodRequest request, Guid productId, CancellationToken ct)
    {
        var menu = await EnsureDefaultMenuAsync(scope, ct);
        if (menu.Status == CatalogMenuStatus.Archived)
            return Fail<CatalogFirstFoodDto>("catalog.menu_archived",
                "An archived menu cannot be edited.", 409);

        var sectionName = CleanText(request.SectionName)!;
        var sections = await _db.MenuSections
            .Where(x => x.MenuId == menu.Id).ToListAsync(ct);
        var section = sections.FirstOrDefault(
            x => string.Equals(x.Name, sectionName, StringComparison.OrdinalIgnoreCase));

        var product = await ProductRowAsync(scope, productId, ct);
        var replayed = product is not null;
        CatalogMenuItem? item = null;
        if (product is not null)
        {
            item = await _db.MenuItems.FirstOrDefaultAsync(
                x => x.MenuId == menu.Id && x.ProductId == productId, ct);
            var itemSection = item?.SectionId is { } sid
                ? sections.FirstOrDefault(x => x.Id == sid) : null;
            var sameDetails =
                product.Name == CleanText(request.ProductName)
                && product.Description == CleanText(request.Description)
                && product.ImageUrl == CleanText(request.ImageUrl)
                && product.BasePrice == request.Price
                && (item is null
                    || (item.DineIn == request.DineIn && item.Takeaway == request.Takeaway
                        && item.WhatsAppOrdering == request.WhatsAppOrdering
                        && item.Delivery == request.Delivery))
                && (itemSection is null
                    || string.Equals(itemSection.Name, sectionName, StringComparison.OrdinalIgnoreCase));
            if (!sameDetails)
                return Fail<CatalogFirstFoodDto>("catalog.idempotency_conflict",
                    "This food was already saved with different details. Change the food and save again.", 409);
            if (item is not null && itemSection is not null)
                return CatalogResult<CatalogFirstFoodDto>.Success(new CatalogFirstFoodDto(
                    menu.Id, ToDto(itemSection), ToDto(product), await ToItemDtoAsync(item, product, ct),
                    Replayed: true));
            // Repair path: placement removed or its group deleted since the
            // first attempt — fall through and re-place the same product.
            section = itemSection ?? section;
        }

        var changed = false;
        if (section is null)
        {
            section = new CatalogMenuSection
            {
                Id = Guid.NewGuid(), MenuId = menu.Id, Name = sectionName,
                DisplayOrder = sections.Count == 0 ? 0 : sections.Max(x => x.DisplayOrder) + 1,
                IsActive = true, CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.MenuSections.Add(section);
            StageAudit(scope.Store.StoreId, "catalog.section_created", "menu_section", section.Id, null);
            changed = true;
        }
        else if (!section.IsActive)
        {
            // Ensuring the group for a first food means it can sell: an
            // existing-but-off group is turned back on (the FE's former
            // toggleSection call, folded in).
            section.IsActive = true;
            Touch(section);
            StageAudit(scope.Store.StoreId, "catalog.section_activated", "menu_section", section.Id, null);
            changed = true;
        }

        if (product is null)
        {
            product = new CatalogProduct
            {
                Id = productId, TenantId = scope.TenantId, StoreId = scope.Store.StoreId,
                Name = CleanText(request.ProductName)!, Description = CleanText(request.Description),
                ImageUrl = CleanText(request.ImageUrl), BasePrice = request.Price,
                Currency = "PKR", IsActive = true, CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.Products.Add(product);
            StageAudit(scope.Store.StoreId, "catalog.product_created", "product", product.Id, null);
            await StageActivityAsync(scope, "menu", $"Food added: {product.Name}",
                "Draft — customers see it after Put live",
                null, Rs(product.BasePrice), isLive: false,
                risk: product.BasePrice is 0m, branchId: null, branchName: null,
                targetKind: "foods", targetQuery: product.Name, ct);
            changed = true;
        }

        if (item is null)
        {
            var groupOrders = await _db.MenuItems.AsNoTracking()
                .Where(x => x.MenuId == menu.Id && x.SectionId == section.Id)
                .Select(x => x.DisplayOrder).ToListAsync(ct);
            item = new CatalogMenuItem
            {
                Id = Guid.NewGuid(), MenuId = menu.Id, SectionId = section.Id, ProductId = product.Id,
                DisplayOrder = groupOrders.Count == 0 ? 0 : groupOrders.Max() + 1,
                Price = null, Description = null, IsAvailable = true,
                DineIn = request.DineIn, Takeaway = request.Takeaway,
                WhatsAppOrdering = request.WhatsAppOrdering, Delivery = request.Delivery,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.MenuItems.Add(item);
            StageAudit(scope.Store.StoreId, "catalog.menu_item_added", "menu_item", item.Id, null);
            changed = true;
        }
        else if (item.SectionId != section.Id)
        {
            item.SectionId = section.Id;
            Touch(item);
            StageAudit(scope.Store.StoreId, "catalog.menu_item_updated", "menu_item", item.Id, null);
            changed = true;
        }

        if (changed)
        {
            TouchMenu(menu);
            await _db.SaveChangesAsync(ct);
        }
        _logger?.LogInformation(
            "Catalog first food {ProductId} {Outcome} in store {StoreId}.",
            product.Id, replayed ? "replayed" : "created", scope.Store.StoreId);
        return CatalogResult<CatalogFirstFoodDto>.Success(new CatalogFirstFoodDto(
            menu.Id, ToDto(section), ToDto(product), await ToItemDtoAsync(item, product, ct),
            replayed));
    }

    private async Task<bool> SectionNameExistsAsync(
        Scope scope, string sectionName, CancellationToken ct)
    {
        var menu = await _db.Menus.AsNoTracking().FirstOrDefaultAsync(
            x => x.StoreId == scope.Store.StoreId && x.IsDefault, ct);
        if (menu is null) return false;
        var name = CleanText(sectionName);
        var names = await _db.MenuSections.AsNoTracking()
            .Where(x => x.MenuId == menu.Id).Select(x => x.Name).ToListAsync(ct);
        return names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Tenant-scoped deterministic product id for an idempotency
    /// key. The tenant id is inside the hash, so the same key in another
    /// tenant derives a different product; reads stay store-scoped, so the
    /// predictability is not an existence oracle.</summary>
    internal static Guid FirstFoodProductId(Guid tenantId, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"catalog-first-food:{tenantId:N}:{idempotencyKey}"));
        return new Guid(hash.AsSpan(0, 16));
    }
}
