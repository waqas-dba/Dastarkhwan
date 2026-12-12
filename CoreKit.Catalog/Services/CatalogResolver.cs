using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Services;

/// <summary>
/// Catalog's resolver surface (Phase 4, CAT-09/CAT-11): the anonymous published
/// menu and the Order module's validation contract. Both read ONLY the published
/// snapshot the menu points at — never draft rows — and both follow the resolver
/// posture: queries bypass the tenant query filter with IgnoreQueryFilters and
/// always name their tenant/store explicitly, because these callers have no
/// ambient tenant of their own.
///
/// Public-menu visibility composes THREE authorities, each fail-closed:
/// Store's public lookup (the store is Active ∧ public ∧ tenant Active,
/// STR-FR-027), Subscription's entitlement reader (store.digital_menu via
/// GetEntitlementAsync — never the numeric-limit reader, whose null is
/// ambiguous), and Catalog's own snapshot. Any leg failing answers the one
/// generic null, so the surface is no existence oracle (ST-09 discipline).
/// </summary>
public sealed class CatalogResolver : ICatalogPublicMenu, ICatalogOrderValidator, ICatalogPublishedMenuReader,
    ICatalogPublicOrderResolver
{
    private readonly CatalogDbContext _db;
    private readonly IStorePublicLookup _lookup;
    private readonly ISubscriptionEntitlementReader _entitlements;
    private readonly IBranchResolver _branches;
    private readonly IRlsSystemScope? _rls;

    // The cross-module ports are REQUIRED (N-26): as optional parameters an
    // unwired composition compiled, started, and then answered every public
    // menu read with the generic null and every order validation with a
    // generic failure — fail-closed but fail-silent. Required parameters make
    // the DI container refuse to construct the resolver at all when a port is
    // unregistered, so a broken composition fails fast at boot/resolution
    // instead of masquerading as "no such store". The RLS scope stays
    // optional by design: it is registered only when Access:Rls:Enabled is
    // true (the IRlsSystemScope contract's documented pattern), and null
    // makes the system-scope wrap a no-op while RLS is off.
    public CatalogResolver(CatalogDbContext db, IStorePublicLookup lookup,
        ISubscriptionEntitlementReader entitlements, IBranchResolver branches,
        IRlsSystemScope? rls = null)
    {
        _db = db;
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(entitlements);
        ArgumentNullException.ThrowIfNull(branches);
        _lookup = lookup;
        _entitlements = entitlements;
        _branches = branches;
        _rls = rls;
    }

    // ---------------------------------------------------------------------------
    // Public menu (CAT-09)
    // ---------------------------------------------------------------------------

    public async Task<CatalogPublicMenuDto?> GetPublicMenuAsync(string? slug, CatalogChannel? channel = null, CancellationToken ct = default)
    {
        // Anonymous path (N-11): no tenant context exists, so the read runs
        // inside an explicit RLS system scope — the same wrap the background
        // workers use — or, with RLS disabled (scope unregistered), unchanged.
        using var _ = _rls?.EnterSystem();
        var store = await ResolveVisibleStoreAsync(slug, ct);
        if (store is null) return null;
        var published = await LoadPublishedAsync(store, branch: null, ct);
        if (published is null) return null;
        var (menu, content) = published.Value;
        return ProjectPublicMenu(store.Name, branchCode: null, branchName: null, menu, content, branchId: null, channel);
    }

    public async Task<CatalogPublicMenuDto?> GetPublicBranchMenuAsync(
        string? slug, string? branchCode, CatalogChannel? channel = null, CancellationToken ct = default)
    {
        // Anonymous path (N-11): explicit RLS system scope, as GetPublicMenuAsync.
        using var _ = _rls?.EnterSystem();
        var store = await ResolveVisibleStoreAsync(slug, ct);
        if (store is null) return null;
        var branch = await _lookup.GetPublicBranchIdentityAsync(slug, branchCode, ct);
        if (branch is null) return null;
        var published = await LoadPublishedAsync(store, branch, ct);
        if (published is null) return null;
        var (menu, content) = published.Value;
        return ProjectPublicMenu(store.Name, branch.Code, branch.Name, menu, content, branch.BranchId, channel);
    }

    /// <summary>Store visibility + the digital-menu entitlement: both legs must
    /// pass, either failing answers null. The entitlement is read through
    /// GetEntitlementAsync and must be Configured ∧ Boolean ∧ true — an
    /// unconfigured key fails closed (decision 11).</summary>
    private async Task<StorePublicIdentity?> ResolveVisibleStoreAsync(string? slug, CancellationToken ct)
    {
        var store = await _lookup.GetPublicStoreAsync(slug, ct);
        if (store is null) return null;
        var entitlement = await _entitlements.GetEntitlementAsync(
            store.TenantId, StoreFeatureKeys.DigitalMenu, ct);
        return entitlement.Configured && entitlement.Type == EntitlementType.Boolean
            && entitlement.BooleanValue == true ? store : null;
    }

    /// <summary>
    /// Finds the store's servable published menu for this read: among the
    /// store's menus that HAVE a published snapshot, the default menu wins,
    /// then display order (the MVP serves one menu publicly — the store's
    /// primary published menu). A branch read additionally requires the menu
    /// to be assigned to that branch (empty assignment = all branches). The
    /// menu's snapshot row is loaded by its pointer — one query for the menu,
    /// one batch query for all candidate snapshots (§4.4); nothing is cached
    /// (a cached answer could keep serving a menu the merchant just unpublished
    /// by re-publishing).
    /// </summary>
    private async Task<(CatalogMenu Menu, CatalogPublishedContent Content)?> LoadPublishedAsync(
        StorePublicIdentity store, StorePublicBranchIdentity? branch, CancellationToken ct)
    {
        var menus = await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == store.TenantId && x.StoreId == store.StoreId && x.PublishedSnapshotId != null && x.Status == CatalogMenuStatus.Draft)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        if (menus.Count == 0) return null;

        // Batch-load all snapshots in ONE query instead of N+1 (one per menu).
        // §4.4: previously each menu triggered its own snapshot lookup; now all
        // snapshots for the candidate menus are fetched together and resolved
        // from an in-memory dictionary. Any menu whose snapshot is missing is
        // skipped (fail-closed: same as before).
        var snapshotIds = menus
            .Select(m => m.PublishedSnapshotId!.Value)
            .Distinct()
            .ToArray();
        var snapshots = await _db.PublishedMenus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => snapshotIds.Contains(x.Id)
                && x.TenantId == store.TenantId && x.StoreId == store.StoreId)
            .ToDictionaryAsync(x => x.Id, ct);

        foreach (var menu in menus)
        {
            if (!snapshots.TryGetValue(menu.PublishedSnapshotId!.Value, out var snapshot)) continue;
            if (snapshot.MenuId != menu.Id) continue;
            var content = CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
            if (content is null) continue;
            if (branch is not null && content.BranchIds.Count > 0
                && !content.BranchIds.Contains(branch.BranchId))
                continue;
            return (menu, content);
        }
        return null;
    }

    private static CatalogPublicMenuDto ProjectPublicMenu(
        string storeName, string? branchCode, string? branchName,
        CatalogMenu menu, CatalogPublishedContent content, Guid? branchId,
        CatalogChannel? channel)
    {
        // The projected sections (D-123): the unsectioned items lead (when any
        // are orderable), then the named sections in display order — sections
        // with no orderable items do not appear.
        //
        // Order codes are minted from the CHANNEL-AGNOSTIC projection
        // (D-143), never from this read's channel-filtered one: a
        // ?channel=Delivery menu excludes items not offered for delivery,
        // which shifts every later position, while placement resolves codes
        // against the agnostic projection (ResolveAsync) — minting from the
        // filtered list silently re-pointed a code at a different dish.
        // The agnostic projection is therefore the one address space for
        // every read of this branch context; a channel menu is a filtered
        // VIEW of it, carrying the same codes the agnostic menu issued.
        // (Branch context still applies to both projections identically:
        // an item not sold at this branch is in neither, so no code for it
        // is ever minted here.)
        var codeByItem = new Dictionary<CatalogPublishedItem, string>(
            ReferenceEqualityComparer.Instance);
        var agnostic = ProjectSections(content, branchId, channel: null);
        for (var s = 0; s < agnostic.Count; s++)
            for (var i = 0; i < agnostic[s].Items.Count; i++)
                codeByItem[agnostic[s].Items[i]] =
                    ItemOrderCode(menu.PublishedVersion, s, i);
        var projected = channel is null
            ? agnostic
            : ProjectSections(content, branchId, channel);
        var sections = new List<CatalogPublicMenuSectionDto>();
        foreach (var (name, nameUrdu, items) in projected)
        {
            var dtos = new List<CatalogPublicMenuItemDto>();
            foreach (var item in items)
            {
                CatalogPublishedBranchOverride? branchOverride = branchId is { } id
                    ? item.BranchOverrides.FirstOrDefault(x => x.BranchId == id)
                    : null;
                // PRICE-LEG SEPARATION (C-2/H-1/H-2): Price is the base leg
                // only (branch override ?? item ?? product base, nullable);
                // DisplayPrice is the cheapest chargeable unit — lowest
                // variant/base plus the mandatory-modifier minimum.
                var price = CatalogPricing.ResolveBasePrice(
                    branchOverride?.Price, item.ItemPrice, item.ProductBasePrice);
                var displayPrice = CatalogPricing.ResolveDisplayPrice(
                    branchOverride?.Price, item.ItemPrice, item.ProductBasePrice,
                    item.Variants.Select(v => v.Price),
                    CatalogPricing.MandatoryModifierMinimum(item.ModifierGroups.Select(
                        g => (g.MinSelections, g.Modifiers.Select(m => m.PriceDelta)))));
                // ProjectSections already applied the price leg: an item is
                // present only when a display price resolved. The code is
                // the item's agnostic-projection address (D-143 above); the
                // channel-filtered projection is a subset of the agnostic
                // one, so the lookup cannot miss.
                var itemCode = codeByItem[item];
                dtos.Add(new CatalogPublicMenuItemDto(
                    item.Name, item.NameUrdu, item.Description, item.DescriptionUrdu, item.ImageUrl,
                    price, displayPrice, item.Currency,
                    item.Variants.Select((v, variantIdx) => new CatalogPublicVariantDto(
                        v.Name, v.NameUrdu, v.Price, VariantOrderCode(itemCode, variantIdx))).ToArray(),
                    item.ModifierGroups.Select((g, groupIdx) => new CatalogPublicModifierGroupDto(
                        g.Name, g.NameUrdu, g.IsRequired, g.MinSelections, g.MaxSelections,
                        g.Modifiers.Select((m, modifierIdx) => new CatalogPublicModifierDto(
                            m.Name, m.NameUrdu, m.PriceDelta,
                            ModifierOrderCode(itemCode, groupIdx, modifierIdx))).ToArray())).ToArray(),
                    itemCode));
            }
            sections.Add(new CatalogPublicMenuSectionDto(name, nameUrdu, dtos));
        }
        return new CatalogPublicMenuDto(storeName, branchCode, branchName,
            menu.PublishedAtUtc ?? DateTime.MinValue, menu.PublishedVersion, sections);
    }

    /// <summary>
    /// The availability + price composition for a public read (decision 4),
    /// as the ordered section list both the public menu and the public-order
    /// resolver consume: an item is projected only when its item-level leg
    /// is available, the branch leg (when a branch context and an override
    /// exist) is available, and the item has at least one price leg for this
    /// context — the resolved base price OR an active priced variant
    /// (CatalogPricing.ResolveDisplayPrice, D-078/F-1). A variant-only-priced
    /// item therefore APPEARS, carrying its variant prices and the lowest of
    /// them as its display ("from") price — exactly the set publish
    /// validation accepts and the order validator can sell; an item with no
    /// price leg at all stays excluded. Channel applicability is NOT filtered
    /// here — the store-wide public menu is channel-agnostic display; channel
    /// composition happens in order validation, where a channel exists.
    /// </summary>
    private static List<(string? Name, string? NameUrdu, List<CatalogPublishedItem> Items)> ProjectSections(
        CatalogPublishedContent content, Guid? branchId, CatalogChannel? channel = null)
    {
        var sections = new List<(string?, string?, List<CatalogPublishedItem>)>();
        var unsectioned = ProjectOrderableItems(content.UnsectionedItems, branchId, channel);
        if (unsectioned.Count > 0)
            sections.Add((null, null, unsectioned));
        foreach (var section in content.Sections.OrderBy(s => s.DisplayOrder))
        {
            var items = ProjectOrderableItems(section.Items, branchId, channel);
            if (items.Count > 0)
                sections.Add((section.Name, section.NameUrdu, items));
        }
        return sections;
    }

    private static List<CatalogPublishedItem> ProjectOrderableItems(
        IReadOnlyList<CatalogPublishedItem> items, Guid? branchId, CatalogChannel? channel = null)
    {
        var result = new List<CatalogPublishedItem>();
        foreach (var item in items)
        {
            if (!item.IsAvailable) continue;
            // Channel leg (D-125, B-09): only when the caller supplied a
            // channel — the same per-channel applicability the order
            // validator composes, so a channel-filtered menu never displays
            // an item placement would refuse for that channel.
            if (channel is { } ch && !(ch switch
            {
                CatalogChannel.DineIn => item.DineIn,
                CatalogChannel.Takeaway => item.Takeaway,
                CatalogChannel.WhatsAppOrdering => item.WhatsAppOrdering,
                CatalogChannel.Delivery => item.Delivery,
                _ => true
            })) continue;
            // The channel leg (B-09): the identical switch the validator
            // runs — an undefined channel value offers nothing, exactly as
            // in validation.
            if (channel is { } requested && requested switch
                {
                    CatalogChannel.DineIn => !item.DineIn,
                    CatalogChannel.Takeaway => !item.Takeaway,
                    CatalogChannel.WhatsAppOrdering => !item.WhatsAppOrdering,
                    CatalogChannel.Delivery => !item.Delivery,
                    _ => true
                })
                continue;
            CatalogPublishedBranchOverride? branchOverride = branchId is { } id
                ? item.BranchOverrides.FirstOrDefault(x => x.BranchId == id)
                : null;
            if (branchOverride is { IsAvailable: false }) continue;
            var price = CatalogPricing.ResolveDisplayPrice(
                branchOverride?.Price, item.ItemPrice, item.ProductBasePrice,
                item.Variants.Select(v => v.Price));
            if (price is null) continue;
            result.Add(item);
        }
        return result;
    }

    // ---------------------------------------------------------------------------
    // Public order codes (D-123, B-01)
    // ---------------------------------------------------------------------------

    // The order-code grammar: an item code is "{version}-{section}.{item}"
    // (the published version the code was minted from, then the item's
    // position in the projected public menu); a variant code appends
    // "/v{variant}"; a modifier code appends "/m{group}.{modifier}". Codes
    // are positional and version-scoped BY DESIGN (the recorded B-01
    // default): they are stable for exactly one published version, and
    // resolution against any other version is a stale refusal — never a
    // silent re-interpretation against a menu the customer did not see.
    private static string ItemOrderCode(int version, int sectionIdx, int itemIdx)
        => FormattableString.Invariant($"{version}-{sectionIdx}.{itemIdx}");

    private static string VariantOrderCode(string itemCode, int variantIdx)
        => FormattableString.Invariant($"{itemCode}/v{variantIdx}");

    private static string ModifierOrderCode(string itemCode, int groupIdx, int modifierIdx)
        => FormattableString.Invariant($"{itemCode}/m{groupIdx}.{modifierIdx}");

    /// <summary>Parses an item code into (version, section, item). Strictly
    /// the minted grammar — anything else is not a code this surface issued.</summary>
    private static bool TryParseItemCode(string? code, out int version, out int sectionIdx, out int itemIdx)
    {
        version = sectionIdx = itemIdx = 0;
        if (string.IsNullOrWhiteSpace(code)) return false;
        var parts = code.Trim().Split('-');
        if (parts.Length != 2 || !int.TryParse(parts[0], out version)) return false;
        var position = parts[1].Split('.');
        return position.Length == 2
            && int.TryParse(position[0], out sectionIdx)
            && int.TryParse(position[1], out itemIdx)
            && version >= 0 && sectionIdx >= 0 && itemIdx >= 0;
    }

    /// <summary>
    /// Resolves public order codes to the Guid line set (D-123, B-01): the
    /// public-plane front door of the existing validation funnel. The menu
    /// selection is the validator's own (the store's primary published menu,
    /// honoring branch assignment), the address space is the public menu's
    /// projection of that same snapshot, and every code must address an
    /// option of the CURRENT published version — a version mismatch is
    /// catalog.order_code_stale, any other mismatch catalog.order_code_invalid.
    /// The resolved lines carry identities only; pricing stays with
    /// ValidateAsync, which the caller runs next, unchanged.
    /// </summary>
    public async Task<CatalogPublicOrderResolution> ResolveAsync(
        CatalogPublicOrderResolutionRequest request, CancellationToken ct = default)
    {
        // SEC-06/BE-18: trusted-plane reads name tenant/store explicitly and
        // run in the RLS system scope like the public menu — correctness
        // must not depend on the caller having set a tenant GUC.
        using var _ = _rls?.EnterSystem();
        ArgumentNullException.ThrowIfNull(request);
        if (request.Lines is null || request.Lines.Count == 0)
            return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
        if (request.Lines.Count > MaxOrderLines)
            return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");

        // Branch ownership, exactly the validator's leg: a named branch must
        // BE a branch of this tenant and store.
        if (request.BranchId is { } namedBranch)
        {
            var branch = await _branches.GetBranchAsync(request.TenantId, namedBranch, ct);
            if (branch is null || branch.StoreId != request.StoreId)
                return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
        }

        // The store's primary published menu — the same selection
        // ValidateAsync makes, keeping the menu row so its PublishedVersion
        // can be checked against the codes' version.
        var menus = await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.StoreId == request.StoreId
                && x.PublishedSnapshotId != null && x.Status == CatalogMenuStatus.Draft)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        CatalogMenu? menu = null;
        CatalogPublishedContent? content = null;
        if (menus.Count > 0)
        {
            var snapshotIds = menus
                .Select(m => m.PublishedSnapshotId!.Value)
                .Distinct()
                .ToArray();
            var snapshots = await _db.PublishedMenus.IgnoreQueryFilters().AsNoTracking()
                .Where(x => snapshotIds.Contains(x.Id)
                    && x.TenantId == request.TenantId && x.StoreId == request.StoreId)
                .ToDictionaryAsync(x => x.Id, ct);

            foreach (var candidate in menus)
            {
                var snapshot = snapshots.TryGetValue(candidate.PublishedSnapshotId!.Value, out var s)
                    && s.MenuId == candidate.Id ? s : null;
                var parsed = snapshot is null ? null
                    : CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
                if (parsed is null) continue;
                if (request.BranchId is { } branchId && parsed.BranchIds.Count > 0
                    && !parsed.BranchIds.Contains(branchId))
                    continue;
                menu = candidate;
                content = parsed;
                break;
            }
        }
        if (menu is null || content is null)
            return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");

        var sections = ProjectSections(content, request.BranchId);
        var resolved = new List<CatalogOrderLineRequest>(request.Lines.Count);
        foreach (var line in request.Lines)
        {
            if (line is null || !TryParseItemCode(line.ItemOrderCode, out var version, out var sectionIdx, out var itemIdx))
                return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
            // The stale check comes FIRST among content checks: a code from
            // an older published version must refuse as stale even when its
            // position happens to exist in the new menu — re-interpreting it
            // would order an item the customer never saw at that position.
            if (version != menu.PublishedVersion)
                return CatalogPublicOrderResolution.Failed("catalog.order_code_stale");
            if (sectionIdx >= sections.Count || itemIdx >= sections[sectionIdx].Items.Count)
                return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
            var item = sections[sectionIdx].Items[itemIdx];
            var itemCode = ItemOrderCode(version, sectionIdx, itemIdx);

            Guid? variantId = null;
            if (!string.IsNullOrWhiteSpace(line.VariantOrderCode))
            {
                var prefix = itemCode + "/v";
                if (!line.VariantOrderCode.StartsWith(prefix, StringComparison.Ordinal)
                    || !int.TryParse(line.VariantOrderCode.AsSpan(prefix.Length), out var variantIdx)
                    || variantIdx < 0 || variantIdx >= item.Variants.Count)
                    return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
                variantId = item.Variants[variantIdx].VariantId;
            }

            var modifierIds = new List<Guid>();
            foreach (var modifierCode in line.ModifierOrderCodes ?? Array.Empty<string>())
            {
                var prefix = itemCode + "/m";
                if (modifierCode is null || !modifierCode.StartsWith(prefix, StringComparison.Ordinal))
                    return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
                var position = modifierCode.AsSpan(prefix.Length).ToString().Split('.');
                if (position.Length != 2
                    || !int.TryParse(position[0], out var groupIdx)
                    || !int.TryParse(position[1], out var modifierIdx)
                    || groupIdx < 0 || groupIdx >= item.ModifierGroups.Count
                    || modifierIdx < 0 || modifierIdx >= item.ModifierGroups[groupIdx].Modifiers.Count)
                    return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
                modifierIds.Add(item.ModifierGroups[groupIdx].Modifiers[modifierIdx].ModifierId);
            }

            resolved.Add(new CatalogOrderLineRequest(item.MenuItemId, variantId, modifierIds, line.Quantity));
        }
        return CatalogPublicOrderResolution.Resolved(resolved);
    }

    // ---------------------------------------------------------------------------
    // Trusted-plane published-menu read (design §11 option (a))
    // ---------------------------------------------------------------------------

    /// <summary>
    /// The Guid-bearing published-menu read for trusted server consumers (the
    /// Order module's name snapshots): the SAME primary-menu selection the
    /// order validator makes — the store's primary published menu, honoring
    /// branch assignment — projected with Guids and names. Item/variant PRICES
    /// are deliberately excluded: the validator remains the only pricing
    /// authority for those, so a consumer can never snapshot a price the
    /// validator did not compute. The one exception is each modifier's
    /// PriceDelta, which IS carried on CatalogPublishedModifierReadDto (from
    /// this same frozen published snapshot): the validator returns no
    /// per-modifier delta, so Orders must snapshot the delta as sold from
    /// here (ORD-17 F-9).
    /// </summary>
    public async Task<CatalogPublishedMenuReadDto?> GetPublishedMenuAsync(
        Guid tenantId, Guid storeId, Guid? branchId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var menus = await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.StoreId == storeId
                && x.PublishedSnapshotId != null && x.Status == CatalogMenuStatus.Draft)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        if (menus.Count == 0) return null;

        var snapshotIds = menus
            .Select(m => m.PublishedSnapshotId!.Value)
            .Distinct()
            .ToArray();
        var snapshots = await _db.PublishedMenus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => snapshotIds.Contains(x.Id)
                && x.TenantId == tenantId && x.StoreId == storeId)
            .ToDictionaryAsync(x => x.Id, ct);

        foreach (var menu in menus)
        {
            if (!snapshots.TryGetValue(menu.PublishedSnapshotId!.Value, out var snapshot)) continue;
            if (snapshot.MenuId != menu.Id) continue;
            var content = CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
            if (content is null) continue;
            if (branchId is { } bid && content.BranchIds.Count > 0 && !content.BranchIds.Contains(bid))
                continue;
            var rawItems = content.Sections.SelectMany(s => s.Items)
                .Concat(content.UnsectionedItems)
                .GroupBy(i => i.MenuItemId)
                .Select(g => g.First())
                .ToArray();
            var items = rawItems
                .Select(item => new CatalogPublishedMenuItemReadDto(
                    item.MenuItemId, item.Name, item.NameUrdu,
                    item.Variants.Select(v => new CatalogPublishedVariantReadDto(v.VariantId, v.Name, v.NameUrdu)).ToArray(),
                    item.ModifierGroups.SelectMany(g => g.Modifiers)
                        .Select(m => new CatalogPublishedModifierReadDto(m.ModifierId, m.Name, m.NameUrdu, m.PriceDelta)).ToArray(),
                    // B-24: the frozen prep notes ride the trusted read so
                    // Orders snapshots them onto the line at placement.
                    item.PrepNotes))
                .ToArray();
            return new CatalogPublishedMenuReadDto(items, rawItems.FirstOrDefault()?.Currency);
        }
        return null;
    }

    // ---------------------------------------------------------------------------
    // Order validation (CAT-11)
    // ---------------------------------------------------------------------------

    /// <summary>Order-size caps for the validator path (D-115, N-17): without
    /// them a request could carry an int.MaxValue quantity and the line-total
    /// multiplication (unit price × quantity, summed over lines) overflowed
    /// decimal into a 500 instead of a validation failure. The caps are
    /// generous for a restaurant order (100 lines, 1,000 units per line —
    /// the codebase's existing bounded-read convention is likewise 100) yet
    /// keep the worst-case total (100 × 1,000 × the D-100 money maximum)
    /// far inside decimal range. Orders enforces the same caps at its own
    /// boundary (per-module copy, the house pattern).</summary>
    public const int MaxOrderLines = 100;
    public const int MaxLineQuantity = 1000;

    public async Task<CatalogOrderValidationResult> ValidateAsync(
        CatalogOrderValidationRequest request, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        ArgumentNullException.ThrowIfNull(request);
        if (request.Lines is null || request.Lines.Count == 0)
            return CatalogOrderValidationResult.Invalid("catalog.empty_order");
        if (request.Lines.Count > MaxOrderLines)
            return CatalogOrderValidationResult.Invalid("catalog.too_many_lines");

        // Branch ownership: a named branch must BE a branch of this tenant and
        // store, proven through Store's resolver — a fabricated id or another
        // store's branch fails closed. Without this check a caller could price
        // an order through any branch's overrides by naming its id.
        if (request.BranchId is { } namedBranch)
        {
            var branch = await _branches.GetBranchAsync(request.TenantId, namedBranch, ct);
            if (branch is null || branch.StoreId != request.StoreId)
                return CatalogOrderValidationResult.Invalid("catalog.branch_not_found");
        }

        // The published menu for THIS store (and branch, when named): the same
        // selection the public surface makes, minus the public-visibility legs —
        // an order is a trusted server-side call, so storefront publicity and
        // the digital-menu entitlement do not gate it; ownership, publication
        // and assignment do.
        var menus = await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.StoreId == request.StoreId
                && x.PublishedSnapshotId != null && x.Status == CatalogMenuStatus.Draft)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        CatalogPublishedContent? content = null;
        var anyUsableSnapshot = false;
        if (menus.Count > 0)
        {
            // Batch-load all snapshots in ONE query instead of N+1 (one per menu).
            // Same batch-load discipline as LoadPublishedAsync.
            var snapshotIds = menus
                .Select(m => m.PublishedSnapshotId!.Value)
                .Distinct()
                .ToArray();
            var snapshots = await _db.PublishedMenus.IgnoreQueryFilters().AsNoTracking()
                .Where(x => snapshotIds.Contains(x.Id)
                    && x.TenantId == request.TenantId && x.StoreId == request.StoreId)
                .ToDictionaryAsync(x => x.Id, ct);

            foreach (var menu in menus)
            {
                var snapshot = snapshots.TryGetValue(menu.PublishedSnapshotId!.Value, out var s)
                    && s.MenuId == menu.Id ? s : null;
                var parsed = snapshot is null ? null
                    : CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
                if (parsed is null) continue;
                anyUsableSnapshot = true;
                if (request.BranchId is { } branchId && parsed.BranchIds.Count > 0
                    && !parsed.BranchIds.Contains(branchId))
                    continue;
                content = parsed;
                break;
            }
        }
        if (content is null)
            return CatalogOrderValidationResult.Invalid(
                anyUsableSnapshot ? "catalog.menu_not_assigned" : "catalog.menu_not_published");

        var itemsById = content.Sections.SelectMany(s => s.Items)
            .Concat(content.UnsectionedItems)
            .GroupBy(i => i.MenuItemId)
            .ToDictionary(g => g.Key, g => g.First());

        var lines = new List<CatalogValidatedLine>();
        string? currency = null;
        foreach (var line in request.Lines)
        {
            if (line is null || line.Quantity < 1 || line.Quantity > MaxLineQuantity)
                return CatalogOrderValidationResult.Invalid("catalog.invalid_quantity");
            if (!itemsById.TryGetValue(line.MenuItemId, out var item))
                return CatalogOrderValidationResult.Invalid("catalog.item_not_found");
            if (currency is null) currency = item.Currency;
            else if (!string.Equals(currency, item.Currency, StringComparison.Ordinal))
                return CatalogOrderValidationResult.Invalid("catalog.mixed_currency");

            // Availability composition (decision 4): item leg, branch leg,
            // channel leg — each is a distinct failure so the Order module can
            // tell the customer precisely what cannot be sold and why.
            if (!item.IsAvailable)
                return CatalogOrderValidationResult.Invalid("catalog.item_unavailable");
            CatalogPublishedBranchOverride? branchOverride = request.BranchId is { } bid
                ? item.BranchOverrides.FirstOrDefault(x => x.BranchId == bid)
                : null;
            if (branchOverride is { IsAvailable: false })
                return CatalogOrderValidationResult.Invalid("catalog.item_unavailable");
            var channelOffered = request.Channel switch
            {
                CatalogChannel.DineIn => item.DineIn,
                CatalogChannel.Takeaway => item.Takeaway,
                CatalogChannel.WhatsAppOrdering => item.WhatsAppOrdering,
                CatalogChannel.Delivery => item.Delivery,
                _ => false
            };
            if (!channelOffered)
                return CatalogOrderValidationResult.Invalid("catalog.channel_not_offered");

            // Variant validity: a product WITH variants requires one; the chosen
            // variant must be one of the item's published variants.
            CatalogPublishedVariant? variant = null;
            if (line.VariantId is { } variantId)
            {
                variant = item.Variants.FirstOrDefault(v => v.VariantId == variantId);
                if (variant is null)
                    return CatalogOrderValidationResult.Invalid("catalog.variant_invalid");
            }
            else if (item.Variants.Count > 0)
                return CatalogOrderValidationResult.Invalid("catalog.variant_required");

            // Modifier validity + selection rules, per group: every chosen id
            // must belong to a group of THIS item, no id twice, and each group's
            // chosen count must satisfy its frozen rules.
            var chosenIds = (line.ModifierIds ?? Array.Empty<Guid>()).ToArray();
            if (chosenIds.Length != chosenIds.Distinct().Count())
                return CatalogOrderValidationResult.Invalid("catalog.modifier_invalid");
            var deltas = new List<decimal>();
            foreach (var group in item.ModifierGroups)
            {
                var inGroup = group.Modifiers
                    .Where(m => chosenIds.Contains(m.ModifierId)).ToArray();
                if (inGroup.Length < group.MinSelections || inGroup.Length > group.MaxSelections)
                    return CatalogOrderValidationResult.Invalid("catalog.selection_rules");
                deltas.AddRange(inGroup.Select(m => m.PriceDelta));
            }
            var knownModifierIds = item.ModifierGroups
                .SelectMany(g => g.Modifiers).Select(m => m.ModifierId).ToHashSet();
            if (chosenIds.Any(id => !knownModifierIds.Contains(id)))
                return CatalogOrderValidationResult.Invalid("catalog.modifier_invalid");

            // THE price (decision 3): resolved from the frozen legs, variant
            // replaces, deltas add — the server's number, never the client's.
            var basePrice = CatalogPricing.ResolveBasePrice(
                branchOverride?.Price, item.ItemPrice, item.ProductBasePrice);
            var unit = CatalogPricing.ComposeUnitPrice(basePrice, variant?.Price, deltas);
            if (unit is null)
                return CatalogOrderValidationResult.Invalid("catalog.price_missing");
            lines.Add(new CatalogValidatedLine(item.MenuItemId, variant?.VariantId,
                unit.Value, line.Quantity, unit.Value * line.Quantity, item.Currency));
        }
        return CatalogOrderValidationResult.Valid(lines, currency);
    }
}
