using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — deals/bundles (owner directive 2026-12-15, superseding
/// the no-deals ruling). A deal IS a product (IsDeal): its price is the
/// product's own price legs, the product discount may apply, and it is
/// placed/published/ordered exactly like any product. The composition —
/// distinct standard products of the same store, 1..20 each, at least 2
/// items in total, never another deal (no nesting) — lives in
/// CAT_DealComponents and rides the product create/full-replace requests.
///
/// Recorded decisions:
///  • Save allows an INACTIVE component (a draft deal may be built around
///    a product that is temporarily off); publish refuses a sellable deal
///    with an inactive/missing component in plain words, and a component
///    deactivated AFTER publish makes the live deal Finished
///    (IsAvailable=false, not orderable) until reactivation/republish.
///  • A deal has no sizes and no add-on groups: creating either on a deal
///    is refused (catalog.product_is_deal), and converting a product that
///    has sizes/groups into a deal is refused
///    (catalog.deal_has_sizes_or_extras) — the merchant deletes them
///    first, nothing is silently destroyed.
///  • Full-replace semantics, like the discount: an update omitting
///    IsDeal turns a deal back into a standard product and clears its
///    components; standard -> deal requires the components in the same
///    request.
///  • Deleting a product that sits inside a deal is refused
///    (catalog.product_in_deal, 409); deleting the deal itself cascades
///    its composition. Deactivating a component stays allowed.
/// </summary>
public sealed partial class CatalogService
{
    /// <summary>Per-component quantity bound (1..20): generous for a
    /// restaurant bundle, small enough that a typo cannot freeze a
    /// 1,000-piece deal into a published menu. Check-constrained in the
    /// database to the same bounds.</summary>
    internal const int MaxDealComponentQuantity = 20;

    /// <summary>A deal is a bundle: at least 2 items in total (one product
    /// twice, or two products once each, both qualify).</summary>
    internal const int MinDealTotalQuantity = 2;

    private const string DealInvalidCode = "catalog.deal_invalid";
    private const string ProductIsDealCode = "catalog.product_is_deal";
    private const string ProductIsDealMessage =
        "This is a deal — deals have no sizes or add-on groups. The deal price covers everything inside it.";

    /// <summary>
    /// The deal shape rules that need no database (the validators delegate
    /// here through ValidateProduct, so the checks and messages can never
    /// diverge): a standard product carries no components; a deal carries
    /// at least one component row, distinct products, 1..20 each, at
    /// least 2 items in total. Existence/same-store/no-nesting are the
    /// service's database checks (ResolveDealComponentsAsync).
    /// </summary>
    internal static string? ValidateDealShape(
        bool isDeal, IReadOnlyList<CatalogDealComponentRequest>? components)
    {
        if (!isDeal)
            return components is { Count: > 0 }
                ? "Only a deal can contain other items — turn on the deal option or remove the items."
                : null;
        if (components is null || components.Count == 0)
            return "A deal must contain at least 2 items — add the foods inside this deal.";
        if (components.Any(c => c is null || c.ComponentProductId == Guid.Empty))
            return "Choose every food inside this deal.";
        if (components.Select(c => c.ComponentProductId).Distinct().Count() != components.Count)
            return "Each food can appear once in a deal — increase its quantity instead.";
        if (components.Any(c => c.Quantity < 1 || c.Quantity > MaxDealComponentQuantity))
            return $"Each food in a deal can have a quantity of 1 to {MaxDealComponentQuantity}.";
        if (components.Sum(c => c.Quantity) < MinDealTotalQuantity)
            return "A deal must contain at least 2 items in total.";
        return null;
    }

    /// <summary>One resolved component: the component product row (same
    /// store, standard), its quantity and display order.</summary>
    private sealed record ResolvedDealComponent(
        CatalogProduct Product, int Quantity, int DisplayOrder);

    /// <summary>
    /// Resolves a deal request's components against the caller's store:
    /// every component must exist in THIS store (a foreign/missing id
    /// answers one plain message — no existence oracle), must not be the
    /// deal itself, and must not be another deal (no nesting). Inactive
    /// components are allowed at save; publish is the gate. Returns the
    /// failure to return, or the resolved components in request order.
    /// </summary>
    private async Task<(CatalogResult<T>? Failure, IReadOnlyList<ResolvedDealComponent> Components)>
        ResolveDealComponentsAsync<T>(
            Scope scope, Guid? dealProductId,
            IReadOnlyList<CatalogDealComponentRequest>? components, CancellationToken ct)
    {
        if (components is null || components.Count == 0)
            return (null, Array.Empty<ResolvedDealComponent>());
        if (dealProductId is { } self
            && components.Any(c => c.ComponentProductId == self))
            return (Fail<T>(DealInvalidCode,
                "A deal cannot contain itself — choose other foods for this deal."), Array.Empty<ResolvedDealComponent>());
        var ids = components.Select(c => c.ComponentProductId).Distinct().ToArray();
        var products = await _db.Products.AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.StoreId == scope.Store.StoreId)
            .ToDictionaryAsync(x => x.Id, ct);
        foreach (var component in components)
        {
            if (!products.TryGetValue(component.ComponentProductId, out var product))
                return (Fail<T>(DealInvalidCode,
                    "One of the foods in this deal was not found in this store."), Array.Empty<ResolvedDealComponent>());
            if (product.IsDeal)
                return (Fail<T>(DealInvalidCode,
                    $"'{product.Name}' is itself a deal — a deal can only contain regular foods, not other deals."),
                    Array.Empty<ResolvedDealComponent>());
        }
        return (null, components
            .Select((c, i) => new ResolvedDealComponent(products[c.ComponentProductId], c.Quantity, i))
            .ToArray());
    }

    /// <summary>Stages the composition rows for a deal product (create and
    /// full-replace share this; the caller's save persists them with the
    /// product itself).</summary>
    private void StageDealComponents(
        Guid dealProductId, IReadOnlyList<ResolvedDealComponent> components)
    {
        foreach (var component in components)
            _db.DealComponents.Add(new CatalogDealComponent
            {
                Id = Guid.NewGuid(), DealProductId = dealProductId,
                ComponentProductId = component.Product.Id,
                Quantity = component.Quantity, DisplayOrder = component.DisplayOrder,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            });
    }

    /// <summary>The component DTOs for a set of deal products, in ONE
    /// batched query (component names are the products' current names).
    /// Standard products and deals without rows are simply absent.</summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<CatalogDealComponentDto>>>
        DealComponentDtosAsync(IReadOnlyCollection<Guid> dealProductIds, CancellationToken ct)
    {
        if (dealProductIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<CatalogDealComponentDto>>();
        var rows = await _db.DealComponents.AsNoTracking()
            .Where(x => dealProductIds.Contains(x.DealProductId))
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id)
            .Select(x => new
            {
                x.DealProductId, x.ComponentProductId, x.Quantity,
                ComponentName = x.ComponentProduct.Name
            })
            .ToListAsync(ct);
        return rows.GroupBy(x => x.DealProductId).ToDictionary(
            g => g.Key,
            g => (IReadOnlyList<CatalogDealComponentDto>)g
                .Select(x => new CatalogDealComponentDto(
                    x.ComponentProductId, x.ComponentName, x.Quantity)).ToArray());
    }

    /// <summary>A product DTO with its deal composition loaded (empty list
    /// for a standard product — merchant reads always carry the field).</summary>
    private async Task<CatalogProductDto> ToDtoWithDealAsync(
        CatalogProduct row, CancellationToken ct)
    {
        if (!row.IsDeal)
            return ToDto(row) with { DealComponents = Array.Empty<CatalogDealComponentDto>() };
        var components = await DealComponentDtosAsync(new[] { row.Id }, ct);
        return ToDto(row) with
        {
            DealComponents = components.GetValueOrDefault(row.Id)
                ?? Array.Empty<CatalogDealComponentDto>()
        };
    }

    /// <summary>Whether a product carries any sizes/add-on groups (active
    /// or not — an inactive size can be reactivated, so conversion to a
    /// deal refuses on any row, not only live ones).</summary>
    private async Task<bool> HasVariantsOrGroupsAsync(Guid productId, CancellationToken ct)
        => await _db.ProductVariants.AnyAsync(x => x.ProductId == productId, ct)
            || await _db.ProductModifierGroups.AnyAsync(x => x.ProductId == productId, ct)
            || await _db.ModifierGroups.AnyAsync(x => x.ProductId == productId, ct);

    private static CatalogResult<T> DealHasSizesOrExtras<T>()
        => Fail<T>("catalog.deal_has_sizes_or_extras",
            "This food has sizes or add-on groups, so it cannot become a deal. Delete its sizes and add-on groups first, then make it a deal.",
            409);

    /// <summary>The guard every variant/modifier-group create runs: a deal
    /// has no sizes and no add-ons, ever.</summary>
    private static CatalogResult<T>? RefuseIfDeal<T>(CatalogProduct product)
        => product.IsDeal ? Fail<T>(ProductIsDealCode, ProductIsDealMessage, 409) : null;
}
