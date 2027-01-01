using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// CatalogService — branch-manager auto-live publish (owner 2027-01-01).
/// A branch manager holds catalog.manage on their own branch only (D-153),
/// so their Sold/Price exception saves already succeed branch-scoped — but
/// PublishMenuAsync was tenant-only, so the frontend's automatic
/// "Customers see it now" republish after such a save answered 403 and the
/// change never reached customers. This file is the narrow exception:
/// a branch-scoped caller may republish ONLY an already-live menu, only
/// when they manage at least one branch the menu serves, and only when
/// the composed draft is identical to the live snapshot except for
/// branch-exception legs (item BranchOverrides, variant BranchPrices,
/// modifier BranchPriceDeltas) on branches they manage. Any pending
/// structure change, any other branch's pending exception, an
/// unpublished/archived menu, or a menu serving none of their branches
/// refuses with the plain catalog.forbidden 403 — structure stays the
/// tenant owner's explicit Put live, and unpublish stays tenant-only.
/// </summary>
public sealed partial class CatalogService
{
    /// <summary>The menu's usable live snapshot content for the
    /// branch-publish gate, or null when there is none a branch caller
    /// may republish over: never published / taken offline (no pointer),
    /// or the pointed snapshot is missing, foreign, unreadable, or its
    /// content disagrees with the row about the draft revision it
    /// captured (the BE-07 unusable-snapshot shape). Scoped by menu +
    /// store + tenant exactly like the publish-check diff read.</summary>
    private async Task<CatalogPublishedContent?> BranchPublishLiveContentAsync(
        Scope scope, CatalogMenu menu, CancellationToken ct)
    {
        if (menu.PublishedSnapshotId is not { } liveSnapshotId) return null;
        var live = await _db.PublishedMenus.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == liveSnapshotId
                && x.MenuId == menu.Id && x.StoreId == scope.Store.StoreId
                && x.TenantId == scope.TenantId, ct);
        if (live is null) return null;
        var content = CatalogPublishedContentSerializer.Deserialize(live.Content);
        return content is not null && content.SourceDraftVersion == live.SourceDraftVersion
            ? content
            : null;
    }

    /// <summary>True when the caller manages (fresh-checked) at least one
    /// branch this menu serves: its stored assignment when narrowed, else
    /// every branch of the store (an empty assignment applies to all —
    /// CAT-10). Without a branch resolver an unassigned menu's served set
    /// cannot be proven, so it answers false (fail closed); an assigned
    /// menu needs no resolver. The fresh per-branch check sits on top of
    /// the guard's non-fresh authorized list, so a just-revoked branch
    /// grant cannot ride a cached list into a publish.</summary>
    private async Task<bool> BranchPublishServesManagedBranchAsync(
        Scope scope, CatalogMenu menu, IReadOnlyList<Guid> managedBranchIds,
        CancellationToken ct)
    {
        var assigned = await MenuBranchIdsAsync(menu.Id, ct);
        IReadOnlyCollection<Guid> served;
        if (assigned.Count > 0)
        {
            served = assigned;
        }
        else
        {
            if (_branches is null) return false;
            served = (await _branches.ListBranchesAsync(scope.TenantId, ct))
                .Where(b => b.StoreId == scope.Store.StoreId)
                .Select(b => b.BranchId).ToArray();
        }
        var managed = managedBranchIds.ToHashSet();
        foreach (var branchId in served.Distinct().Where(managed.Contains))
        {
            if (_branchGuard is not null
                && await _branchGuard.HasPermissionForBranchAsync(
                    branchId, CatalogPermissionNames.Manage, fresh: true, ct))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The branch-exception difference between the composed draft and the
    /// live snapshot: the set of branches whose exception legs differ, or
    /// null when the two contents differ in anything else (structure) —
    /// the caller refuses the branch publish either way it cannot prove
    /// "only my branches' exceptions changed". Structure is judged on the
    /// whole composed document with the exception legs and
    /// SourceDraftVersion stripped, compared as canonical JSON so every
    /// present and future content field participates (a field-by-field
    /// comparison would silently ignore the next field someone adds).
    /// Exception legs are then diffed entry-by-entry per branch: an
    /// added, removed or changed entry counts as that branch's
    /// difference, even a removed no-op entry — conservative, and exactly
    /// what "every difference is on a branch I manage" promises.
    /// </summary>
    private static HashSet<Guid>? BranchExceptionDiffBranches(
        CatalogPublishedContent draft, CatalogPublishedContent live)
    {
        if (CanonicalContentJson(StripBranchExceptions(draft))
            != CanonicalContentJson(StripBranchExceptions(live)))
            return null;

        var draftItems = Flatten(draft);
        var liveItems = Flatten(live);
        // Flatten is first-wins; a duplicated placement id on either side
        // (only possible in a corrupt live snapshot — composition emits
        // each placement once) must refuse, not silently pair one copy.
        if (draftItems.Count != ItemCount(draft)
            || liveItems.Count != ItemCount(live)
            || draftItems.Count != liveItems.Count)
            return null;

        var diffBranches = new HashSet<Guid>();
        foreach (var (itemId, draftFlat) in draftItems)
        {
            if (!liveItems.TryGetValue(itemId, out var liveFlat)) return null;
            var now = draftFlat.Item;
            var before = liveFlat.Item;
            if (!CollectBranchDiffs(now.BranchOverrides, before.BranchOverrides,
                    o => o.BranchId, diffBranches))
                return null;

            var draftVariants = MapById(now.Variants, v => v.VariantId);
            var liveVariants = MapById(before.Variants, v => v.VariantId);
            if (draftVariants is null || liveVariants is null
                || draftVariants.Count != liveVariants.Count)
                return null;
            foreach (var (variantId, variant) in draftVariants)
            {
                if (!liveVariants.TryGetValue(variantId, out var liveVariant)) return null;
                if (!CollectBranchDiffs(
                        variant.BranchPrices ?? Array.Empty<CatalogPublishedBranchPrice>(),
                        liveVariant.BranchPrices ?? Array.Empty<CatalogPublishedBranchPrice>(),
                        p => p.BranchId, diffBranches))
                    return null;
            }

            var draftGroups = MapById(now.ModifierGroups, g => g.GroupId);
            var liveGroups = MapById(before.ModifierGroups, g => g.GroupId);
            if (draftGroups is null || liveGroups is null
                || draftGroups.Count != liveGroups.Count)
                return null;
            foreach (var (groupId, group) in draftGroups)
            {
                if (!liveGroups.TryGetValue(groupId, out var liveGroup)) return null;
                var draftChoices = MapById(group.Modifiers, m => m.ModifierId);
                var liveChoices = MapById(liveGroup.Modifiers, m => m.ModifierId);
                if (draftChoices is null || liveChoices is null
                    || draftChoices.Count != liveChoices.Count)
                    return null;
                foreach (var (modifierId, choice) in draftChoices)
                {
                    if (!liveChoices.TryGetValue(modifierId, out var liveChoice)) return null;
                    if (!CollectBranchDiffs(
                            choice.BranchPriceDeltas
                                ?? Array.Empty<CatalogPublishedBranchPriceDelta>(),
                            liveChoice.BranchPriceDeltas
                                ?? Array.Empty<CatalogPublishedBranchPriceDelta>(),
                            d => d.BranchId, diffBranches))
                        return null;
                }
            }
        }
        return diffBranches;

        static int ItemCount(CatalogPublishedContent content)
            => content.Sections.Sum(s => s.Items.Count) + content.UnsectionedItems.Count;
    }

    /// <summary>Id map with duplicate detection: null when an id repeats
    /// (a corrupt snapshot shape the diff must refuse, never guess at).</summary>
    private static Dictionary<Guid, T>? MapById<T>(
        IReadOnlyList<T> rows, Func<T, Guid> id)
    {
        var map = new Dictionary<Guid, T>();
        foreach (var row in rows)
            if (!map.TryAdd(id(row), row)) return null;
        return map;
    }

    /// <summary>Adds every branch whose exception entry was added,
    /// removed or changed between the two legs. False when either leg
    /// carries two entries for one branch (corrupt — refuse).</summary>
    private static bool CollectBranchDiffs<T>(
        IReadOnlyList<T> draft, IReadOnlyList<T> live,
        Func<T, Guid> branchId, HashSet<Guid> diffBranches)
        where T : notnull
    {
        var draftByBranch = MapById(draft, branchId);
        var liveByBranch = MapById(live, branchId);
        if (draftByBranch is null || liveByBranch is null) return false;
        foreach (var branch in draftByBranch.Keys.Union(liveByBranch.Keys))
        {
            var inDraft = draftByBranch.TryGetValue(branch, out var draftEntry);
            var inLive = liveByBranch.TryGetValue(branch, out var liveEntry);
            if (!inDraft || !inLive || !draftEntry!.Equals(liveEntry))
                diffBranches.Add(branch);
        }
        return true;
    }

    /// <summary>The composed document with every branch-exception leg
    /// emptied and the draft revision zeroed: what remains is structure —
    /// sections, placements, names, prices, sizes, choices, deals, branch
    /// assignment — which a branch publish must never move. BranchIds are
    /// sorted (assignment is a set; composition already orders it, a
    /// legacy snapshot might not).</summary>
    private static CatalogPublishedContent StripBranchExceptions(
        CatalogPublishedContent content)
        => content with
        {
            SourceDraftVersion = 0,
            Sections = content.Sections
                .Select(s => s with
                {
                    Items = s.Items.Select(StripItemExceptions).ToArray()
                }).ToArray(),
            UnsectionedItems = content.UnsectionedItems
                .Select(StripItemExceptions).ToArray(),
            BranchIds = content.BranchIds.OrderBy(x => x).ToArray()
        };

    private static CatalogPublishedItem StripItemExceptions(CatalogPublishedItem item)
        => item with
        {
            BranchOverrides = Array.Empty<CatalogPublishedBranchOverride>(),
            Variants = item.Variants
                .Select(v => v with
                {
                    BranchPrices = Array.Empty<CatalogPublishedBranchPrice>()
                }).ToArray(),
            ModifierGroups = item.ModifierGroups
                .Select(g => g with
                {
                    Modifiers = g.Modifiers
                        .Select(m => m with
                        {
                            BranchPriceDeltas =
                                Array.Empty<CatalogPublishedBranchPriceDelta>()
                        }).ToArray()
                }).ToArray()
        };

    /// <summary>Canonical JSON for the structure comparison: the snapshot
    /// serializer's own output, re-emitted with numbers normalized so a
    /// money leg stored as 450.00 and composed as 450 compares equal
    /// (decimal scale is storage shape, not a price change). Property and
    /// array order are the serializer's/composition's own — order is
    /// structure (menu order customers see), so it is preserved.</summary>
    private static string CanonicalContentJson(CatalogPublishedContent content)
    {
        var node = JsonNode.Parse(CatalogPublishedContentSerializer.Serialize(content));
        var builder = new StringBuilder();
        WriteCanonical(node, builder);
        return builder.ToString();
    }

    private static void WriteCanonical(JsonNode? node, StringBuilder builder)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                break;
            case JsonObject obj:
                builder.Append('{');
                var firstProperty = true;
                foreach (var (name, value) in obj)
                {
                    if (!firstProperty) builder.Append(',');
                    firstProperty = false;
                    builder.Append(JsonSerializer.Serialize(name));
                    builder.Append(':');
                    WriteCanonical(value, builder);
                }
                builder.Append('}');
                break;
            case JsonArray array:
                builder.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0) builder.Append(',');
                    WriteCanonical(array[i], builder);
                }
                builder.Append(']');
                break;
            case JsonValue value when value.TryGetValue<JsonElement>(out var element):
                switch (element.ValueKind)
                {
                    case JsonValueKind.Number:
                        builder.Append(NormalizeNumber(element));
                        break;
                    case JsonValueKind.String:
                        builder.Append(JsonSerializer.Serialize(element.GetString()));
                        break;
                    default:
                        builder.Append(element.GetRawText());
                        break;
                }
                break;
            default:
                builder.Append(node.ToJsonString());
                break;
        }
    }

    private static string NormalizeNumber(JsonElement element)
    {
        if (!element.TryGetDecimal(out var number)) return element.GetRawText();
        if (number == 0m) return "0";
        var text = number.ToString(CultureInfo.InvariantCulture);
        return text.Contains('.')
            ? text.TrimEnd('0').TrimEnd('.')
            : text;
    }
}
