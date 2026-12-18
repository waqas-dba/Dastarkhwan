namespace CoreKit.Catalog.Contracts;

/// <summary>
/// OB-08 composite first-food create: ensure the named group (section) on
/// the store's default menu (reusing an existing group of that name,
/// case-insensitive), create the product, and place it in that group — one
/// operation, one save, so a lost response can never leave a product with
/// no placement or a placement with no group (category-mandatory holds by
/// construction). <see cref="IdempotencyKey"/> is client-generated (one per
/// form attempt, kept across retries/reloads of that attempt) and scoped
/// to the tenant: replaying the same key with the same details returns the
/// original ids with <see cref="CatalogFirstFoodDto.Replayed"/> true and
/// creates nothing; the same key with different details is a 409
/// catalog.idempotency_conflict. Product name uniqueness is NOT introduced —
/// a different key may create another food of the same name.
/// </summary>
public sealed record CreateCatalogFirstFoodRequest(
    string IdempotencyKey,
    string SectionName,
    string ProductName,
    string? Description = null,
    decimal? Price = null,
    string? ImageUrl = null,
    bool DineIn = true,
    bool Takeaway = true,
    bool WhatsAppOrdering = true,
    bool Delivery = true);

/// <summary>The composite outcome: the default menu, the ensured group, the
/// created (or replayed) product and its placement. Replayed distinguishes
/// a retry answer from a fresh create; ids are identical either way.</summary>
public sealed record CatalogFirstFoodDto(
    Guid MenuId,
    CatalogMenuSectionDto Section,
    CatalogProductDto Product,
    CatalogMenuItemDto Item,
    bool Replayed);

/// <summary>Narrow OB-08 surface (the OB-02 menu-summary precedent): the
/// composite lives behind its own interface so existing ICatalogService
/// fakes/compositions are untouched.</summary>
public interface ICatalogFirstFoodService
{
    Task<CatalogResult<CatalogFirstFoodDto>> CreateFirstFoodAsync(
        CreateCatalogFirstFoodRequest request, CancellationToken ct = default);
}
