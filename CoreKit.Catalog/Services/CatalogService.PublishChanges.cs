using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — publish change-summary (Phase 4 D5d, 2026-12-27). The
/// pre-publish check diffs the composed draft (exactly what a publish would
/// freeze) against the live snapshot, so the owner reads what publishing
/// will add, remove or change for customers — plain names and price legs —
/// instead of draft totals alone. The diff is customer-facing truth: a
/// turned-off food/group is absent from the composition, so it never reads
/// Added, and a food customers see today that the draft no longer composes
/// (placement removed, food/group turned off) reads Removed. With no usable
/// live snapshot (never published, taken offline, unreadable) customers see
/// nothing from this menu, so every composed food/group reads Added. Dead
/// price legs (the base leg of a sized food, a branch price on a sized
/// food) never manufacture a Changed entry — sizes price those foods at
/// every branch, so the leg changes nothing a customer sees.
/// </summary>
public sealed partial class CatalogService
{
    /// <summary>The bounded change list the publish dialog renders; the
    /// exact total always rides beside it, so truncation is stated.</summary>
    private const int MaxPublishChangesReturned = 100;

    /// <summary>Plain sub-changes named per changed food before the rest
    /// collapse into one stated remainder line.</summary>
    private const int MaxPublishChangeDetails = 12;

    /// <summary>The menu's usable live snapshot content, or null when there
    /// is none customers can see: never published / taken offline (no
    /// pointer), or the pointed snapshot is missing, foreign or unreadable
    /// (the BE-07 state — IsPublished already reads false there, and the
    /// diff's all-Added answer matches what customers see: nothing).
    /// Scoped by menu + store + tenant exactly like the deal-entitlement
    /// read, inside the publish-check's existing View permission.</summary>
    private async Task<CatalogPublishedContent?> LiveContentForDiffAsync(
        Scope scope, CatalogMenu menu, CancellationToken ct)
    {
        if (menu.PublishedSnapshotId is not { } liveSnapshotId) return null;
        var live = await _db.PublishedMenus.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == liveSnapshotId
                && x.MenuId == menu.Id && x.StoreId == scope.Store.StoreId
                && x.TenantId == scope.TenantId, ct);
        return live is null
            ? null
            : CatalogPublishedContentSerializer.Deserialize(live.Content);
    }

    /// <summary>Branch names for naming a branch-leg change in plain words;
    /// empty when no branch resolver is composed (the detail then says
    /// "a branch" — still true, just less specific).</summary>
    private async Task<IReadOnlyDictionary<Guid, string>> BranchNamesForDiffAsync(
        Scope scope, CancellationToken ct)
        => _branches is null
            ? new Dictionary<Guid, string>()
            : (await _branches.ListBranchesAsync(scope.TenantId, ct))
                .Where(b => b.StoreId == scope.Store.StoreId)
                .GroupBy(b => b.BranchId).ToDictionary(g => g.Key, g => g.First().Name);

    /// <summary>Diffs composed draft vs live snapshot into the bounded,
    /// ordered change list plus its exact total. Order: Added, then
    /// Changed, then Removed, by name within a kind — the dialog groups by
    /// kind, and the bound cuts from the end of that stated order.</summary>
    private static (IReadOnlyList<CatalogPublishChangeDto> Changes, int Total)
        DiffForPublish(
            CatalogPublishedContent draft, CatalogPublishedContent? live,
            IReadOnlyDictionary<Guid, string> branchNames)
    {
        var changes = new List<CatalogPublishChangeDto>();
        var draftItems = Flatten(draft);
        var liveItems = live is null
            ? new Dictionary<Guid, FlatItem>()
            : Flatten(live);

        // Groups (sections): added / removed / renamed. Only composed
        // sections exist on either side (an empty or turned-off group
        // freezes nothing), so these are exactly the groups customers
        // gain, lose, or see renamed.
        var draftSections = FirstBy(draft.Sections, s => s.SectionId);
        var liveSections = live is null
            ? new Dictionary<Guid, CatalogPublishedSection>()
            : FirstBy(live.Sections, s => s.SectionId);
        foreach (var section in draft.Sections)
        {
            if (!liveSections.TryGetValue(section.SectionId, out var liveSection))
                changes.Add(new CatalogPublishChangeDto(
                    CatalogPublishChangeKind.Added, section.Name, IsSection: true));
            else if (liveSection.Name != section.Name
                || liveSection.ShowFrom != section.ShowFrom
                || liveSection.ShowTo != section.ShowTo)
                changes.Add(new CatalogPublishChangeDto(
                    CatalogPublishChangeKind.Changed, section.Name, IsSection: true,
                    Details: new[]
                    {
                        liveSection.Name != section.Name
                            ? $"Renamed from '{liveSection.Name}'"
                            : "Show dates changed"
                    }));
        }
        foreach (var section in liveSections.Values)
            if (!draftSections.ContainsKey(section.SectionId))
                changes.Add(new CatalogPublishChangeDto(
                    CatalogPublishChangeKind.Removed, section.Name, IsSection: true));

        foreach (var (itemId, draftItem) in draftItems)
        {
            var (newPrice, newIsFrom) = PriceLeg(draftItem.Item);
            if (!liveItems.TryGetValue(itemId, out var liveItem))
            {
                changes.Add(new CatalogPublishChangeDto(
                    CatalogPublishChangeKind.Added, draftItem.Item.Name,
                    draftItem.SectionName, IsDeal: draftItem.Item.IsDeal,
                    NewPrice: newPrice, NewPriceIsFrom: newIsFrom,
                    Currency: draftItem.Item.Currency));
                continue;
            }
            var details = ItemChangeDetails(liveItem, draftItem, branchNames);
            var (oldPrice, oldIsFrom) = PriceLeg(liveItem.Item);
            if (details.Count == 0 && oldPrice == newPrice && oldIsFrom == newIsFrom)
                continue;
            changes.Add(new CatalogPublishChangeDto(
                CatalogPublishChangeKind.Changed, draftItem.Item.Name,
                draftItem.SectionName, IsDeal: draftItem.Item.IsDeal,
                OldPrice: oldPrice, NewPrice: newPrice,
                OldPriceIsFrom: oldIsFrom, NewPriceIsFrom: newIsFrom,
                Currency: draftItem.Item.Currency,
                Details: BoundDetails(details)));
        }
        foreach (var (itemId, liveItem) in liveItems)
        {
            if (draftItems.ContainsKey(itemId)) continue;
            var (oldPrice, oldIsFrom) = PriceLeg(liveItem.Item);
            changes.Add(new CatalogPublishChangeDto(
                CatalogPublishChangeKind.Removed, liveItem.Item.Name,
                liveItem.SectionName, IsDeal: liveItem.Item.IsDeal,
                OldPrice: oldPrice, OldPriceIsFrom: oldIsFrom,
                Currency: liveItem.Item.Currency));
        }

        if (live is not null)
        {
            // Pure reorder: same foods in the same groups, shown in a
            // different order. (Adds/removes/moves already speak for
            // themselves above; this entry is only for order alone.)
            if (draftItems.Count == liveItems.Count
                && draftItems.All(x => liveItems.TryGetValue(x.Key, out var l)
                    && l.SectionId == x.Value.SectionId)
                && !FlattenOrder(draft).SequenceEqual(FlattenOrder(live)))
                changes.Add(new CatalogPublishChangeDto(
                    CatalogPublishChangeKind.Changed, "Menu order",
                    Details: new[] { "The order foods are shown in changed" }));
            if (!draft.BranchIds.ToHashSet().SetEquals(live.BranchIds))
                changes.Add(new CatalogPublishChangeDto(
                    CatalogPublishChangeKind.Changed, "Branches",
                    Details: new[] { "Which branches show this menu changed" }));
        }

        var ordered = changes
            .OrderBy(c => c.Kind switch
            {
                CatalogPublishChangeKind.Added => 0,
                CatalogPublishChangeKind.Changed => 1,
                _ => 2
            })
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.SectionName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (ordered.Take(MaxPublishChangesReturned).ToArray(), ordered.Length);
    }

    /// <summary>First-wins id map: a structurally corrupt snapshot with a
    /// duplicated id must degrade the diff, never throw a 500.</summary>
    private static Dictionary<Guid, T> FirstBy<T>(
        IEnumerable<T> rows, Func<T, Guid> id)
    {
        var map = new Dictionary<Guid, T>();
        foreach (var row in rows) map.TryAdd(id(row), row);
        return map;
    }

    private sealed record FlatItem(
        CatalogPublishedItem Item, Guid? SectionId, string? SectionName);

    private static Dictionary<Guid, FlatItem> Flatten(CatalogPublishedContent content)
    {
        var flat = new Dictionary<Guid, FlatItem>();
        foreach (var section in content.Sections)
            foreach (var item in section.Items)
                flat.TryAdd(item.MenuItemId, new FlatItem(item, section.SectionId, section.Name));
        foreach (var item in content.UnsectionedItems)
            flat.TryAdd(item.MenuItemId, new FlatItem(item, null, null));
        return flat;
    }

    private static IEnumerable<Guid> FlattenOrder(CatalogPublishedContent content)
        => content.Sections.SelectMany(s => s.Items.Select(i => i.MenuItemId))
            .Concat(content.UnsectionedItems.Select(i => i.MenuItemId));

    /// <summary>The customer-facing price leg without a branch context:
    /// the discounted display price the public menu shows (lowest size
    /// when sized, else the resolved base leg, plus the cheapest must-pick
    /// extra choices) and whether it is a from-price. Null when no leg
    /// prices the food — never an invented zero.</summary>
    private static (decimal? Price, bool IsFrom) PriceLeg(CatalogPublishedItem item)
    {
        var mandatoryMinimum = CatalogPricing.MandatoryModifierMinimum(
            item.ModifierGroups.Select(g => (
                g.MinSelections, g.Modifiers.Select(m => m.PriceDelta))));
        var baseLeg = CatalogPricing.ResolveBasePrice(
            null, item.ItemPrice, item.ProductBasePrice);
        var discountedBase = baseLeg is { } leg
            ? CatalogPricing.ApplyDiscount(leg, item.DiscountEnabled,
                item.DiscountType, item.DiscountValue)
            : (decimal?)null;
        var price = CatalogPricing.ResolveDisplayPrice(
            null, discountedBase, null,
            item.Variants.Select(v => CatalogPricing.ApplyDiscount(
                v.Price, item.DiscountEnabled, item.DiscountType, item.DiscountValue)),
            mandatoryMinimum);
        return (price, price is not null
            && (item.Variants.Count > 0 || mandatoryMinimum > 0m));
    }

    private static IReadOnlyList<string> BoundDetails(List<string> details)
    {
        if (details.Count <= MaxPublishChangeDetails) return details;
        var bounded = details.Take(MaxPublishChangeDetails).ToList();
        bounded.Add($"and {details.Count - MaxPublishChangeDetails} more changes to this food");
        return bounded;
    }

    /// <summary>The plain sub-changes of one food present on both sides.
    /// Empty means nothing a customer (or the kitchen) would see changed —
    /// dead legs excluded, per the class summary.</summary>
    private static List<string> ItemChangeDetails(
        FlatItem live, FlatItem draft, IReadOnlyDictionary<Guid, string> branchNames)
    {
        var old = live.Item;
        var now = draft.Item;
        var details = new List<string>();

        if (old.Name != now.Name)
            details.Add($"Renamed from '{old.Name}'");
        if (live.SectionId != draft.SectionId)
            details.Add(draft.SectionName is not null && live.SectionName is not null
                ? $"Moved from '{live.SectionName}' to '{draft.SectionName}'"
                : draft.SectionName is not null
                    ? $"Moved into '{draft.SectionName}'"
                    : $"Moved out of '{live.SectionName}'");
        if (old.Description != now.Description)
            details.Add("Description changed");
        if (old.ImageUrl != now.ImageUrl)
            details.Add("Photo changed");
        if (old.IsAvailable != now.IsAvailable)
            details.Add(now.IsAvailable ? "Back on sale" : "Marked sold out");
        if (old.DineIn != now.DineIn || old.Takeaway != now.Takeaway
            || old.WhatsAppOrdering != now.WhatsAppOrdering || old.Delivery != now.Delivery)
            details.Add("Ways to order changed");
        if (old.Currency != now.Currency)
            details.Add("Currency changed");
        if (old.PrepNotes != now.PrepNotes)
            details.Add("Kitchen notes changed");
        if (old.DiscountEnabled != now.DiscountEnabled
            || old.DiscountType != now.DiscountType
            || old.DiscountValue != now.DiscountValue)
            details.Add("Discount changed");
        if (old.IsDeal != now.IsDeal)
            details.Add(now.IsDeal ? "Became a deal" : "No longer a deal");
        else if (now.IsDeal && !ComponentsEqual(old.Components, now.Components))
            details.Add("Deal contents changed");

        // The resolved base leg only matters unsized; sized foods are
        // priced by their sizes (compared below), so a dead base-leg edit
        // manufactures no change.
        if (old.Variants.Count == 0 && now.Variants.Count == 0
            && CatalogPricing.ResolveBasePrice(null, old.ItemPrice, old.ProductBasePrice)
                != CatalogPricing.ResolveBasePrice(null, now.ItemPrice, now.ProductBasePrice))
            details.Add("Price changed");

        VariantDetails(old, now, details);
        GroupDetails(old, now, details);
        BranchOverrideDetails(old, now, branchNames, details);
        return details;
    }

    private static bool ComponentsEqual(
        IReadOnlyList<CatalogPublishedDealComponent>? old,
        IReadOnlyList<CatalogPublishedDealComponent>? now)
    {
        var oldRows = (old ?? Array.Empty<CatalogPublishedDealComponent>())
            .OrderBy(c => c.ProductId).ThenBy(c => c.Quantity).ToArray();
        var nowRows = (now ?? Array.Empty<CatalogPublishedDealComponent>())
            .OrderBy(c => c.ProductId).ThenBy(c => c.Quantity).ToArray();
        return oldRows.SequenceEqual(nowRows);
    }

    private static void VariantDetails(
        CatalogPublishedItem old, CatalogPublishedItem now, List<string> details)
    {
        var oldById = FirstBy(old.Variants, v => v.VariantId);
        var nowById = FirstBy(now.Variants, v => v.VariantId);
        foreach (var variant in now.Variants)
        {
            if (!oldById.TryGetValue(variant.VariantId, out var before))
            {
                details.Add($"Size '{variant.Name}' added");
                continue;
            }
            // Independent legs: a size renamed AND repriced names
            // both — an else-if chain hid the price leg.
            if (before.Name != variant.Name)
                details.Add($"Size renamed from '{before.Name}' to '{variant.Name}'");
            if (before.Price != variant.Price)
                details.Add($"Size '{variant.Name}' price changed from {FormatMoney(before.Price)} to {FormatMoney(variant.Price)}");
            if (!BranchPricesEqual(before.BranchPrices, variant.BranchPrices))
                details.Add($"Size '{variant.Name}' price at a branch changed");
        }
        foreach (var variant in old.Variants)
            if (!nowById.ContainsKey(variant.VariantId))
                details.Add($"Size '{variant.Name}' removed");
    }

    private static bool BranchPricesEqual(
        IReadOnlyList<CatalogPublishedBranchPrice>? old,
        IReadOnlyList<CatalogPublishedBranchPrice>? now)
        => (old ?? Array.Empty<CatalogPublishedBranchPrice>())
            .OrderBy(x => x.BranchId)
            .SequenceEqual((now ?? Array.Empty<CatalogPublishedBranchPrice>())
                .OrderBy(x => x.BranchId));

    private static void GroupDetails(
        CatalogPublishedItem old, CatalogPublishedItem now, List<string> details)
    {
        var oldById = FirstBy(old.ModifierGroups, g => g.GroupId);
        var nowById = FirstBy(now.ModifierGroups, g => g.GroupId);
        foreach (var group in now.ModifierGroups)
        {
            if (!oldById.TryGetValue(group.GroupId, out var before))
            {
                details.Add($"Extra choices '{group.Name}' added");
                continue;
            }
            if (before.Name != group.Name
                || before.IsRequired != group.IsRequired
                || before.MinSelections != group.MinSelections
                || before.MaxSelections != group.MaxSelections)
                details.Add($"Extra choices '{group.Name}' changed");
            var beforeChoices = FirstBy(before.Modifiers, m => m.ModifierId);
            var nowChoices = FirstBy(group.Modifiers, m => m.ModifierId);
            foreach (var choice in group.Modifiers)
            {
                if (!beforeChoices.TryGetValue(choice.ModifierId, out var beforeChoice))
                {
                    details.Add($"Choice '{choice.Name}' added to '{group.Name}'");
                    continue;
                }
                // Independent legs, as sizes: renamed AND repriced
                // names both.
                if (beforeChoice.Name != choice.Name)
                    details.Add($"Choice in '{group.Name}' renamed from '{beforeChoice.Name}' to '{choice.Name}'");
                if (beforeChoice.PriceDelta != choice.PriceDelta)
                    details.Add($"Choice '{choice.Name}' in '{group.Name}' price changed from {FormatMoney(beforeChoice.PriceDelta)} to {FormatMoney(choice.PriceDelta)}");
                if (!BranchDeltasEqual(beforeChoice.BranchPriceDeltas, choice.BranchPriceDeltas))
                    details.Add($"Choice '{choice.Name}' in '{group.Name}' price at a branch changed");
            }
            foreach (var choice in before.Modifiers)
                if (!nowChoices.ContainsKey(choice.ModifierId))
                    details.Add($"Choice '{choice.Name}' removed from '{group.Name}'");
        }
        foreach (var group in old.ModifierGroups)
            if (!nowById.ContainsKey(group.GroupId))
                details.Add($"Extra choices '{group.Name}' removed");
    }

    private static bool BranchDeltasEqual(
        IReadOnlyList<CatalogPublishedBranchPriceDelta>? old,
        IReadOnlyList<CatalogPublishedBranchPriceDelta>? now)
        => (old ?? Array.Empty<CatalogPublishedBranchPriceDelta>())
            .OrderBy(x => x.BranchId)
            .SequenceEqual((now ?? Array.Empty<CatalogPublishedBranchPriceDelta>())
                .OrderBy(x => x.BranchId));

    private static void BranchOverrideDetails(
        CatalogPublishedItem old, CatalogPublishedItem now,
        IReadOnlyDictionary<Guid, string> branchNames, List<string> details)
    {
        // A branch price on a sized food is a dead leg (sizes price every
        // branch); its availability leg still matters.
        var sized = old.Variants.Count > 0 || now.Variants.Count > 0;
        var oldByBranch = FirstBy(old.BranchOverrides, o => o.BranchId);
        var nowByBranch = FirstBy(now.BranchOverrides, o => o.BranchId);
        foreach (var branchId in oldByBranch.Keys.Union(nowByBranch.Keys))
        {
            oldByBranch.TryGetValue(branchId, out var before);
            nowByBranch.TryGetValue(branchId, out var after);
            var changed = before is null || after is null
                ? (before?.IsAvailable ?? true) != (after?.IsAvailable ?? true)
                    || (!sized && (before?.Price) != (after?.Price))
                : before.IsAvailable != after.IsAvailable
                    || (!sized && before.Price != after.Price);
            if (!changed) continue;
            details.Add(branchNames.TryGetValue(branchId, out var branchName)
                ? $"Price or availability at '{branchName}' changed"
                : "Price or availability at a branch changed");
        }
    }
}
