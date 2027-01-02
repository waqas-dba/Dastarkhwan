using System.Text.Json;
using CoreKit.Catalog.Contracts;

namespace CoreKit.Catalog.Domain;

/// <summary>
/// The published snapshot's content model (D-076 decision 5): the composed menu,
/// frozen at publish time as ONE JSONB document. This is the ONLY shape the
/// public menu and the order validator ever read — draft edits cannot leak into
/// it, and later product/variant/modifier changes cannot rewrite history. The
/// branch overrides are frozen per item (branch id → price/availability) so a
/// branch read is a lookup in the document, never a draft join. Availability
/// legs that depend on the READ context (the branch's own channel configuration
/// and open state) are deliberately NOT frozen — Store composes those at read.
/// </summary>
public sealed record CatalogPublishedContent(
    int SourceDraftVersion,
    IReadOnlyList<CatalogPublishedSection> Sections,
    IReadOnlyList<CatalogPublishedItem> UnsectionedItems,
    IReadOnlyList<Guid> BranchIds);

/// <summary>One frozen section. Inactive sections never reach the snapshot.
/// ShowFrom/ShowTo freeze the seasonal window (appended optional: older
/// snapshots deserialize always-showing); readers hide the group outside
/// it at read time, never by rewriting the snapshot.</summary>
public sealed record CatalogPublishedSection(
    Guid SectionId, string Name, int DisplayOrder,
    IReadOnlyList<CatalogPublishedItem> Items,
    DateOnly? ShowFrom = null, DateOnly? ShowTo = null);

/// <summary>The one seasonal-window rule every read composes: a group
/// shows on a shop-local date inside [ShowFrom, ShowTo] (open legs
/// unbounded). ShopToday resolves "today" in the branch/shop timezone
/// (Asia/Karachi, the market default, when none/invalid — the Store
/// branch-timezone discipline), so the Ramadan group appears and ends
/// on shop dates, not UTC dates.</summary>
public static class CatalogSeasonalWindow
{
    public static bool ShowsOn(DateOnly? showFrom, DateOnly? showTo, DateOnly shopToday)
        => (showFrom is null || shopToday >= showFrom.Value)
           && (showTo is null || shopToday <= showTo.Value);

    public static bool ShowsOn(CatalogPublishedSection section, DateOnly shopToday)
        => ShowsOn(section.ShowFrom, section.ShowTo, shopToday);

    public static DateOnly ShopToday(DateTime utcNow, string? timezoneId)
    {
        var utc = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        foreach (var id in new[] { timezoneId, "Asia/Karachi" })
        {
            if (!string.IsNullOrWhiteSpace(id)
                && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
                return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));
        }
        return DateOnly.FromDateTime(utc);
    }
}

/// <summary>
/// One frozen placement: everything a public read or an order validation needs,
/// denormalized at publish — product display identity, the placement's price
/// legs, channel applicability, the ACTIVE variants and modifier groups (with
/// their active modifiers), and the branch overrides in force at publish time.
/// Items whose product was inactive at publish are excluded by the publisher,
/// not carried dead.
/// </summary>
public sealed record CatalogPublishedItem(
    Guid MenuItemId, Guid ProductId, string Name, string? Description, string? ImageUrl,
    decimal? ItemPrice, decimal? ProductBasePrice, string Currency,
    bool IsAvailable, bool DineIn, bool Takeaway, bool WhatsAppOrdering, bool Delivery,
    IReadOnlyList<CatalogPublishedVariant> Variants,
    IReadOnlyList<CatalogPublishedModifierGroup> ModifierGroups,
    IReadOnlyList<CatalogPublishedBranchOverride> BranchOverrides,
    // B-24 (D-128): the product's prep notes, frozen at publish like every
    // other product fact. Appended optional so snapshots written before the
    // field existed still deserialize (missing = null).
    string? PrepNotes = null,
    // Product-wise discount (2026-12-15), frozen from the product at
    // publish like every other price fact — a draft discount edit reaches
    // customers only at the next publish. Appended optional so snapshots
    // written before the fields existed deserialize as no discount.
    bool DiscountEnabled = false, CatalogDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    // Deal (2026-12-15), frozen at publish like every other product fact:
    // the bundle composition with each component's PAYABLE unit price at
    // publish (FQA-016: the lower of the base price and the lowest
    // active variant price, with the component's own product discount applied
    // — the admin preview's semantics, so the savings claim can never
    // overstate what buying separately would cost; null when the
    // component has no price leg — savings then read unknown, never
    // invented). Appended optional so older snapshots deserialize as
    // standard items.
    bool IsDeal = false,
    IReadOnlyList<CatalogPublishedDealComponent>? Components = null,
    // FQA-016 heal marker: true only when the publish freeze wrote the
    // component UnitPrices with the payable-price semantics above.
    // Snapshots published before the fix froze overstated component
    // prices (variant leg preferred over base, component discount
    // ignored) and carry no marker, so they deserialize false and every
    // savings surface suppresses the claim until the owner republishes
    // — a stale snapshot must not keep lying. Appended optional; the
    // default MUST stay false or the heal is defeated.
    bool DealComponentPricesPayable = false,
    // Sold out today only (2027-01-02): the placement leg's expiry,
    // frozen at publish; readers compose CatalogSoldOut.Effective at
    // READ time so the food returns tomorrow morning with no
    // republish and no job. Appended optional: older snapshots
    // deserialize null (sold out until turned on, as before).
    DateTime? SoldOutUntilUtc = null);

/// <summary>One frozen deal component: the component product's id (the
/// live availability check names it — a component deactivated after
/// publish makes the deal Finished), its name and quantity as published,
/// and its publish-time payable unit price for the savings figure
/// (lower-of-base/cheapest-variant leg, component discount applied;
/// meaningful only when the item's DealComponentPricesPayable is true).</summary>
public sealed record CatalogPublishedDealComponent(
    Guid ProductId, string Name, int Quantity, decimal? UnitPrice);

/// <summary>One frozen variant: id (order lines reference it), display identity, absolute price.
/// BranchPrices (Q-09) freezes each branch's different price for this
/// size; appended optional so older snapshots deserialize as one store
/// price everywhere.</summary>
public sealed record CatalogPublishedVariant(Guid VariantId, string Name, decimal Price,
    IReadOnlyList<CatalogPublishedBranchPrice>? BranchPrices = null);

/// <summary>One frozen branch size price: at this branch the size costs
/// Price instead of the store size price.</summary>
public sealed record CatalogPublishedBranchPrice(Guid BranchId, decimal Price);

/// <summary>The one effective-size-price rule every surface composes: a
/// branch context with a frozen branch size price charges that; every
/// other context charges the store size price. Public menu, staff menu
/// and order validation all route through here so display == charge.</summary>
public static class CatalogPublishedVariantPricing
{
    public static decimal EffectivePrice(CatalogPublishedVariant variant, Guid? branchId)
        => branchId is { } id
            ? variant.BranchPrices?.FirstOrDefault(x => x.BranchId == id)?.Price
                ?? variant.Price
            : variant.Price;
}

/// <summary>One frozen modifier group with its selection rules and active modifiers.</summary>
public sealed record CatalogPublishedModifierGroup(
    Guid GroupId, string Name, bool IsRequired, int MinSelections, int MaxSelections,
    IReadOnlyList<CatalogPublishedModifier> Modifiers);

/// <summary>One frozen modifier: id, display identity, additive delta.
/// BranchPriceDeltas (2026-12-16) freezes each branch's different price
/// for this choice; appended optional so older snapshots deserialize as
/// one store price everywhere.</summary>
public sealed record CatalogPublishedModifier(Guid ModifierId, string Name, decimal PriceDelta,
    IReadOnlyList<CatalogPublishedBranchPriceDelta>? BranchPriceDeltas = null);

/// <summary>One frozen branch choice price: at this branch the choice
/// adds PriceDelta instead of the store delta.</summary>
public sealed record CatalogPublishedBranchPriceDelta(Guid BranchId, decimal PriceDelta);

/// <summary>The one effective-delta rule every surface composes: a branch
/// context with a frozen branch price charges that; every other context
/// charges the store delta. Public menu, staff menu, trusted read and
/// order validation all route through here so display == charge.</summary>
public static class CatalogPublishedModifierPricing
{
    public static decimal EffectiveDelta(CatalogPublishedModifier modifier, Guid? branchId)
        => branchId is { } id
            ? modifier.BranchPriceDeltas?.FirstOrDefault(x => x.BranchId == id)?.PriceDelta
                ?? modifier.PriceDelta
            : modifier.PriceDelta;
}

/// <summary>One frozen branch override: the branch's price leg (null = fall
/// through) and its availability leg, kept separate (decisions 3 and 4).</summary>
public sealed record CatalogPublishedBranchOverride(Guid BranchId, decimal? Price, bool IsAvailable,
    // Branch sold out today only (2027-01-02): branch leg expiry,
    // frozen; read-time composition like the placement leg.
    DateTime? SoldOutUntilUtc = null);

/// <summary>The ONE sold-out-today rule every read composes
/// (2027-01-02): a leg is effectively available when it is on, or
/// when its today-only expiry has been reached (back AT the expiry
/// instant, tomorrow morning shop time). A leg off with no expiry
/// stays off until staff turn it on.</summary>
public static class CatalogSoldOut
{
    public static bool Effective(bool isAvailable, DateTime? soldOutUntilUtc, DateTime utcNow)
        => isAvailable || (soldOutUntilUtc is { } until && utcNow >= until);

    public static bool Effective(CatalogPublishedItem item, DateTime utcNow)
        => Effective(item.IsAvailable, item.SoldOutUntilUtc, utcNow);

    public static bool Effective(CatalogPublishedBranchOverride branchOverride, DateTime utcNow)
        => Effective(branchOverride.IsAvailable, branchOverride.SoldOutUntilUtc, utcNow);
}

/// <summary>Snapshot (de)serialization: System.Text.Json, web defaults — the one
/// serializer for the snapshot document, used by the publisher (Phase 5) and by
/// every reader, so the frozen shape can never drift between write and read.
/// Deserialize NEVER throws: a malformed or structurally incomplete document
/// (corruption, tampering) answers null, and readers treat null as "no usable
/// snapshot" — the generic failure, never a 500.</summary>
public static class CatalogPublishedContentSerializer
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize(CatalogPublishedContent content) => JsonSerializer.Serialize(content, Options);

    public static CatalogPublishedContent? Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var content = JsonSerializer.Deserialize<CatalogPublishedContent>(json, Options);
            // A "{}" document deserializes with null collections: structurally
            // incomplete snapshots are unusable, not partially readable.
            // BE-07: the guard is NESTED — a null section/item/variant/group/
            // modifier/override or a null collection/name anywhere inside
            // would otherwise throw in a projection instead of answering
            // "no usable snapshot".
            return content is not null && IsStructurallyComplete(content) ? content : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsStructurallyComplete(CatalogPublishedContent content)
    {
        if (content.Sections is null || content.UnsectionedItems is null
            || content.BranchIds is null || content.SourceDraftVersion < 0)
            return false;
        foreach (var section in content.Sections)
        {
            if (section is null || section.Name is null || section.Items is null)
                return false;
            if (section.Items.Any(item => !IsComplete(item))) return false;
        }
        return content.UnsectionedItems.All(IsComplete);

        static bool IsComplete(CatalogPublishedItem? item)
            => item is not null && item.Name is not null && item.Currency is not null
                && item.Variants is not null && item.ModifierGroups is not null
                && item.BranchOverrides is not null
                && item.Variants.All(v => v is not null && v.Name is not null
                    && (v.BranchPrices is null || v.BranchPrices.All(b => b is not null)))
                && item.BranchOverrides.All(o => o is not null)
                && item.ModifierGroups.All(g => g is not null && g.Name is not null
                    && g.Modifiers is not null
                    && g.Modifiers.All(m => m is not null && m.Name is not null && (m.BranchPriceDeltas is null || m.BranchPriceDeltas.All(d => d is not null))))
                // Deal (2026-12-15): a deal item must carry a structurally
                // sound composition (present, named, quantities in the
                // write bounds, at least 2 items total) — anything else
                // is a corrupt snapshot, not a sellable bundle. A
                // standard item carries no components.
                && (item.IsDeal
                    ? item.Components is not null
                        && item.Components.All(c => c is not null && c.Name is not null
                            && c.Quantity is >= 1 and <= 20)
                        && item.Components.Sum(c => c.Quantity) >= 2
                    : item.Components is null || item.Components.Count == 0);
    }
}
