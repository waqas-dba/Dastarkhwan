using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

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
    ICatalogPublicOrderResolver, ICatalogUsageReader
{
    private readonly CatalogDbContext _db;
    private readonly IStorePublicLookup _lookup;
    private readonly ISubscriptionEntitlementReader _entitlements;
    private readonly IBranchResolver _branches;
    private readonly IRlsSystemScope? _rls;
    private readonly IMemoryCache? _cache;
    private readonly TimeProvider _time;

    // The cross-module ports are REQUIRED (N-26): as optional parameters an
    // unwired composition compiled, started, and then answered every public
    // menu read with the generic null and every order validation with a
    // generic failure — fail-closed but fail-silent. Required parameters make
    // the DI container refuse to construct the resolver at all when a port is
    // unregistered, so a broken composition fails fast at boot/resolution
    // instead of masquerading as "no such store". The RLS scope stays
    // optional by design for partial compositions (the IRlsSystemScope
    // contract's documented pattern); AddAccessRls registers it
    // unconditionally, so in the composed app the wrap always declares
    // system scope, flag on or off.
    public CatalogResolver(CatalogDbContext db, IStorePublicLookup lookup,
        ISubscriptionEntitlementReader entitlements, IBranchResolver branches,
        IRlsSystemScope? rls = null,
        [FromKeyedServices(CatalogServiceCollectionExtensions.PublishedMenuCacheKey)]
        IMemoryCache? cache = null,
        TimeProvider? time = null)
    {
        _db = db;
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(entitlements);
        ArgumentNullException.ThrowIfNull(branches);
        _lookup = lookup;
        _entitlements = entitlements;
        _branches = branches;
        _rls = rls;
        // Phase 2 (PERF-02): in-memory cache of IMMUTABLE published-snapshot
        // content, keyed by snapshot id (see LoadSnapshotContentAsync).
        // Optional so existing test constructions keep compiling; DI always
        // supplies Catalog's DEDICATED bounded cache (keyed registration in
        // AddCatalog — never the shared security-cache singleton, review
        // R1-03/R3-02). Null = the pre-cache behaviour, never a
        // correctness change.
        _cache = cache;
        // Seasonal read-time clock; DI supplies the registered
        // TimeProvider, hand-built test resolvers may pass a fake.
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Shop-local today for seasonal windows, and the item ids
    /// hidden by an out-of-window group today. Display projections
    /// exclude them; the orderable (order-code) projection KEEPS their
    /// positions so codes never shift at a season boundary — resolve/
    /// validate refuse them instead (the finished-deal discipline).</summary>
    private DateOnly ShopToday(string? timezoneId)
        => CatalogSeasonalWindow.ShopToday(_time.GetUtcNow().UtcDateTime, timezoneId);

    private static HashSet<Guid> SeasonalHiddenItemIds(
        CatalogPublishedContent content, DateOnly shopToday)
        => content.Sections
            .Where(s => !CatalogSeasonalWindow.ShowsOn(s, shopToday))
            .SelectMany(s => s.Items).Select(i => i.MenuItemId).ToHashSet();

    private static bool HasSeasonalWindow(CatalogPublishedContent content)
        => content.Sections.Any(s => s.ShowFrom is not null || s.ShowTo is not null);

    /// <summary>Q-02 (L1-11): any live published snapshot for the
    /// tenant — the store.digital_menu usage fact. Explicit tenant
    /// predicate, query filters ignored (trusted system caller, the
    /// resolver posture); RLS system scope like the other reads.</summary>
    public async Task<bool> HasPublishedMenuAsync(Guid tenantId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        return await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.PublishedSnapshotId != null, ct);
    }

    // ---------------------------------------------------------------------------
    // Public menu (CAT-09)
    // ---------------------------------------------------------------------------

    public async Task<CatalogPublicMenuDto?> GetPublicMenuAsync(string? slug, CatalogChannel? channel = null, CancellationToken ct = default)
    {
        // Anonymous path (N-11): no tenant context exists, so the read runs
        // inside an explicit RLS system scope — the same wrap the background
        // workers use (scope unregistered only in partial compositions).
        using var _ = _rls?.EnterSystem();
        var store = await ResolveVisibleStoreAsync(slug, ct);
        if (store is null) return null;
        var published = await LoadPublishedAsync(store, branch: null, ct);
        if (published is null) return null;
        var (menu, content) = published.Value;
        var live = await LiveMenuStateAsync(store.TenantId, store.StoreId, content, ct);
        // No branch context: the shop timezone is the main branch's
        // (only read when a seasonal window exists to judge).
        var timezone = HasSeasonalWindow(content)
            ? (await _lookup.GetPublicMainBranchIdentityAsync(slug, ct))?.Timezone
            : null;
        return ProjectPublicMenu(store.Name, branchCode: null, branchName: null, menu, content, branchId: null, channel, live, ShopToday(timezone), _time.GetUtcNow().UtcDateTime);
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
        var live = await LiveMenuStateAsync(store.TenantId, store.StoreId, content, ct);
        return ProjectPublicMenu(store.Name, branch.Code, branch.Name, menu, content, branch.BranchId, channel, live, ShopToday(branch.Timezone), _time.GetUtcNow().UtcDateTime);
    }

    /// <summary>Table-token menu (2026-12-16): the caller resolved
    /// the QR token through Store (which already judged QR active,
    /// branch/table/store active and the ordering.dine_in
    /// entitlement); this read deliberately bypasses ONLY the
    /// public-visibility leg — a non-public store's seated guests
    /// still order — and keeps the digital-menu entitlement and
    /// branch-assignment legs, answering the same null for every
    /// non-servable state.</summary>
    public async Task<CatalogPublicMenuDto?> GetTableTokenMenuAsync(
        Guid tenantId, Guid storeId, string storeName,
        Guid branchId, string? branchCode, string? branchName,
        CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        if (!await HasDigitalMenuAsync(tenantId, ct))
            return null;
        var (menu, content, _) = await LoadPublishedCoreAsync(tenantId, storeId, branchId, ct);
        if (menu is null || content is null) return null;
        var live = await LiveMenuStateAsync(tenantId, storeId, content, ct);
        var timezone = HasSeasonalWindow(content)
            ? (await _branches.GetBranchAsync(tenantId, branchId, ct))?.Timezone
            : null;
        return ProjectPublicMenu(storeName, branchCode, branchName, menu, content,
            branchId, CatalogChannel.DineIn, live, ShopToday(timezone), _time.GetUtcNow().UtcDateTime);
    }

    /// <summary>Store visibility + the digital-menu entitlement: both legs must
    /// pass, either failing answers null. The entitlement is read through
    /// GetEntitlementAsync and must be Configured ∧ Boolean ∧ true — an
    /// unconfigured key fails closed (decision 11).</summary>
    private async Task<StorePublicIdentity?> ResolveVisibleStoreAsync(string? slug, CancellationToken ct)
    {
        var store = await _lookup.GetPublicStoreAsync(slug, ct);
        if (store is null) return null;
        return await HasDigitalMenuAsync(store.TenantId, ct) ? store : null;
    }

    /// <summary>The digital-menu entitlement leg, fail-closed (S-06,
    /// audit L1-14): a reader failure (e.g. Subscription DB down) answers
    /// the same "not entitled" as an unconfigured/false plan, so callers
    /// return the one generic null — never a 500 that would signal the
    /// store lookup had already succeeded. The house try/catch shape
    /// every other entitlement consumer uses; cancellation still
    /// propagates.</summary>
    private async Task<bool> HasDigitalMenuAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            var entitlement = await _entitlements.GetEntitlementAsync(
                tenantId, StoreFeatureKeys.DigitalMenu, ct);
            return entitlement.Configured && entitlement.Type == EntitlementType.Boolean
                && entitlement.BooleanValue == true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The winning menu's identity facts a read needs beside the
    /// frozen content: version (order-code scope + provenance) and publish
    /// time. Projected from the menu row — never the snapshot blob.</summary>
    private sealed record PublishedMenuMeta(
        Guid MenuId, Guid SnapshotId, int PublishedVersion, DateTime? PublishedAtUtc);

    /// <summary>
    /// Finds the store's servable published menu for this read: among the
    /// store's menus that HAVE a published snapshot, the default menu wins,
    /// then display order (the MVP serves one menu publicly — the store's
    /// primary published menu). A branch read additionally requires the menu
    /// to be assigned to that branch (empty assignment = all branches).
    ///
    /// Phase 2 (PERF-02) shape: ONE projected candidate query (menu id /
    /// snapshot pointer / version — no Content blob), then candidates are
    /// tried IN ORDER and only the winning snapshot's content is loaded
    /// (from the in-memory cache when warm). The previous shape batch-loaded
    /// EVERY candidate's full snapshot blob on every anonymous read. The
    /// branch-assignment leg lives inside the frozen content, so a
    /// branch read may load a higher-ranked menu's content only to skip it —
    /// still never more than the old shape, and cached after first touch.
    /// AnyUsable distinguishes "published but not assigned to this branch"
    /// from "nothing published" for the validator's failure codes.
    /// </summary>
    private async Task<(PublishedMenuMeta? Menu, CatalogPublishedContent? Content, bool AnyUsable)>
        LoadPublishedCoreAsync(Guid tenantId, Guid storeId, Guid? branchId, CancellationToken ct)
    {
        var candidates = await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.StoreId == storeId
                && x.PublishedSnapshotId != null && x.Status == CatalogMenuStatus.Draft)
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new PublishedMenuMeta(
                x.Id, x.PublishedSnapshotId!.Value, x.PublishedVersion, x.PublishedAtUtc))
            .ToListAsync(ct);
        var anyUsable = false;
        foreach (var candidate in candidates)
        {
            var content = await LoadSnapshotContentAsync(tenantId, storeId, candidate, ct);
            if (content is null) continue;
            anyUsable = true;
            if (branchId is { } bid && content.BranchIds.Count > 0
                && !content.BranchIds.Contains(bid))
                continue;
            return (candidate, content, true);
        }
        return (null, null, anyUsable);
    }

    /// <summary>
    /// One snapshot's frozen content, cached in memory (PERF-02). The cache
    /// is safe by construction, not by invalidation discipline:
    ///  • the key names tenant + store + SNAPSHOT ID, and a snapshot row is
    ///    immutable — republish writes a NEW row and flips the menu pointer,
    ///    so the next read computes a different key and can never serve the
    ///    superseded menu; unpublish/archive removes the candidate entirely;
    ///  • only published snapshot content is cached — never draft rows, never
    ///    store/branch profile, never entitlement/visibility answers, which
    ///    are re-resolved fresh on every request before this is reached, so
    ///    a suspended store or revoked entitlement stops serving at once
    ///    even with a warm cache;
    ///  • branch separation is preserved because the cached value is the
    ///    branch-agnostic frozen document; branch assignment, overrides and
    ///    channel projection are applied per request from it;
    ///  • a miss re-verifies tenant/store/menu ownership in the query, so a
    ///    pointer at another tenant's snapshot can never populate the cache.
    /// Entries expire (30 min absolute / 10 min sliding) so menus of stores
    /// that stop being read leave memory; oversized snapshots (&gt;4 MB of
    /// JSON) are served uncached rather than pinning memory on a small host.
    /// Concurrent cold misses may duplicate one load (no stampede lock) —
    /// bounded, idempotent, and cheaper than the lock bookkeeping.
    /// </summary>
    private async Task<CatalogPublishedContent?> LoadSnapshotContentAsync(
        Guid tenantId, Guid storeId, PublishedMenuMeta candidate, CancellationToken ct)
    {
        var key = $"catalog:published:v1:{tenantId:N}:{storeId:N}:{candidate.SnapshotId:N}";
        if (_cache is not null
            && _cache.TryGetValue(key, out CatalogPublishedContent? cached)
            && cached is not null)
            return cached;
        var json = await _db.PublishedMenus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == candidate.SnapshotId && x.MenuId == candidate.MenuId
                && x.TenantId == tenantId && x.StoreId == storeId)
            .Select(x => x.Content)
            .FirstOrDefaultAsync(ct);
        if (json is null) return null;
        var content = CatalogPublishedContentSerializer.Deserialize(json);
        if (content is not null && _cache is not null && json.Length <= 4_000_000)
        {
            _cache.Set(key, content, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30),
                SlidingExpiration = TimeSpan.FromMinutes(10),
                // Bounded cache (R1-03/R3-02): estimated bytes of the
                // deserialized document (JSON chars are UTF-16 in memory
                // and the object graph is larger than the text), Low
                // priority so menu content yields first under pressure.
                Size = json.Length * 4L,
                Priority = CacheItemPriority.Low,
            });
        }
        return content;
    }

    private async Task<(PublishedMenuMeta Menu, CatalogPublishedContent Content)?> LoadPublishedAsync(
        StorePublicIdentity store, StorePublicBranchIdentity? branch, CancellationToken ct)
    {
        var (menu, content, _) = await LoadPublishedCoreAsync(
            store.TenantId, store.StoreId, branch?.BranchId, ct);
        return menu is null || content is null ? null : (menu, content);
    }

    /// <summary>The live legs over a frozen snapshot, by MenuItemId:
    /// items whose product has been permanently DELETED (absent from
    /// the catalog — gone from display, refused at validation) and
    /// deals FINISHED by a deactivated/missing component (greyed,
    /// refused at validation).</summary>
    private sealed record LiveMenuState(
        HashSet<Guid> DeletedMenuItemIds, HashSet<Guid> FinishedDealMenuItemIds);

    /// <summary>
    /// Two availability legs are LIVE, not frozen in the snapshot:
    ///  • Permanent deletion (owner reversal 2026-12-16): a product
    ///    deleted after publish stops selling immediately — absent
    ///    from the public/staff display, refused by order validation
    ///    — without forcing a republish. The snapshot row itself is
    ///    history and is never rewritten. Scoped precisely to
    ///    MISSING products: a merely deactivated product keeps the
    ///    explicit-publish semantics (it sells until Put live),
    ///    exactly as before.
    ///  • Deal availability (2026-12-15): the composition is frozen,
    ///    but a component product deactivated (or missing) after
    ///    publish makes the deal Finished until the component is
    ///    reactivated or the menu is republished.
    /// ONE set-based query for every product id the snapshot names
    /// (items + deal components) — no N+1, no order reads. Fail-
    /// closed: an id that does not resolve as a product of this
    /// tenant/store counts as deleted/inactive.
    /// </summary>
    private async Task<LiveMenuState> LiveMenuStateAsync(
        Guid tenantId, Guid storeId, CatalogPublishedContent content, CancellationToken ct)
    {
        var items = content.Sections.SelectMany(x => x.Items)
            .Concat(content.UnsectionedItems).ToArray();
        if (items.Length == 0)
            return new LiveMenuState(new HashSet<Guid>(), new HashSet<Guid>());
        var dealItems = items.Where(x => x.IsDeal).ToArray();
        var productIds = items.Select(x => x.ProductId)
            .Concat(dealItems.SelectMany(
                x => x.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                .Select(c => c.ProductId))
            .Distinct().ToArray();
        var liveProducts = (await _db.Products.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.StoreId == storeId
                && productIds.Contains(x.Id))
            .Select(x => new { x.Id, x.IsActive }).ToListAsync(ct))
            .ToDictionary(x => x.Id, x => x.IsActive);
        var deleted = items
            .Where(x => !liveProducts.ContainsKey(x.ProductId))
            .Select(x => x.MenuItemId).ToHashSet();
        var finishedDeals = dealItems
            .Where(x => x.Components is null
                || x.Components.Any(c => !liveProducts.TryGetValue(c.ProductId, out var active) || !active))
            .Select(x => x.MenuItemId).ToHashSet();
        return new LiveMenuState(deleted, finishedDeals);
    }

    private static CatalogPublicMenuDto ProjectPublicMenu(
        string storeName, string? branchCode, string? branchName,
        PublishedMenuMeta menu, CatalogPublishedContent content, Guid? branchId,
        CatalogChannel? channel, LiveMenuState live, DateOnly shopToday, DateTime utcNow)
    {
        // The projected sections (D-123): the unsectioned items lead (when any
        // are displayable), then the named sections in display order — sections
        // with no displayable items do not appear. Displayable = orderable
        // plus sold-out (item-level leg off, flagged IsAvailable=false so the
        // storefront greys the card instead of the dish vanishing — GloriaFood
        // mission 2026-12-13). Channel-off, branch-off (not sold here) and
        // no-price items stay absent exactly as before.
        //
        // Order codes are minted from the CHANNEL-AGNOSTIC ORDERABLE
        // projection (D-143), never from this read's channel-filtered one: a
        // ?channel=Delivery menu excludes items not offered for delivery,
        // which shifts every later position, while placement resolves codes
        // against the agnostic projection (ResolveAsync) — minting from the
        // filtered list silently re-pointed a code at a different dish.
        // The agnostic orderable projection is therefore the one address
        // space for every read of this branch context; a channel menu is a
        // filtered VIEW of it, carrying the same codes the agnostic menu
        // issued. Sold-out items are NOT in that address space and must not
        // shift it (codes are stable within a published version, and a cart
        // minted before this projection existed must keep naming the same
        // dish): they carry an "x"-marked display code taken from the
        // channel-agnostic DISPLAY projection, which placement refuses as
        // an invalid code — a sold-out dish can be shown, never ordered by
        // echoing its code. (Branch context applies to both projections
        // identically: an item not sold at this branch is in neither, so no
        // code for it is ever minted here.)
        var codeByItem = new Dictionary<CatalogPublishedItem, string>(
            ReferenceEqualityComparer.Instance);
        var agnosticOrderable = ProjectSections(content, branchId, utcNow, channel: null);
        for (var s = 0; s < agnosticOrderable.Count; s++)
            for (var i = 0; i < agnosticOrderable[s].Items.Count; i++)
                codeByItem[agnosticOrderable[s].Items[i]] =
                    ItemOrderCode(menu.PublishedVersion, s, i);
        // A permanently deleted product is ABSENT from the display
        // projection (it no longer exists to grey out), but KEEPS its
        // position in the orderable projection above — the finished-
        // deal discipline: removing it would shift every later item's
        // order code inside one published version, and a cart minted
        // before the deletion would silently name a different dish.
        // With the position reserved, that cart's code still resolves
        // to the deleted item and validation refuses it
        // item_unavailable; no code ever re-points.
        // Seasonal-hidden items join deleted items in the DISPLAY
        // exclusion (absent, not greyed); the orderable projection
        // above keeps their positions (codes never shift).
        var displayExcluded = new HashSet<Guid>(live.DeletedMenuItemIds);
        displayExcluded.UnionWith(SeasonalHiddenItemIds(content, shopToday));
        var agnosticDisplay = ProjectSections(
            content, branchId, utcNow, channel: null, includeSoldOut: true,
            excludedMenuItemIds: displayExcluded);
        for (var s = 0; s < agnosticDisplay.Count; s++)
            for (var i = 0; i < agnosticDisplay[s].Items.Count; i++)
                if (!CatalogSoldOut.Effective(agnosticDisplay[s].Items[i], utcNow)
                    || live.FinishedDealMenuItemIds.Contains(agnosticDisplay[s].Items[i].MenuItemId))
                    codeByItem[agnosticDisplay[s].Items[i]] =
                        SoldOutDisplayCode(menu.PublishedVersion, s, i);
        var projected = channel is null
            ? agnosticDisplay
            : ProjectSections(content, branchId, utcNow, channel, includeSoldOut: true,
                excludedMenuItemIds: displayExcluded);
        var sections = new List<CatalogPublicMenuSectionDto>();
        foreach (var (name, items) in projected)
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
                // Product discount (2026-12-15): Price/DisplayPrice are the
                // DISCOUNTED legs (discount on the variant-or-base leg,
                // mandatory minimum added after, never discounted);
                // OriginalPrice/OriginalDisplayPrice are the undiscounted
                // twins the storefront strikes through.
                var originalPrice = CatalogPricing.ResolveBasePrice(
                    branchOverride?.Price, item.ItemPrice, item.ProductBasePrice);
                var mandatoryMinimum = CatalogPricing.MandatoryModifierMinimum(
                    item.ModifierGroups.Select(
                        g => (g.MinSelections, g.Modifiers.Select(m =>
                            CatalogPublishedModifierPricing.EffectiveDelta(m, branchId)))));
                var originalDisplayPrice = CatalogPricing.ResolveDisplayPrice(
                    branchOverride?.Price, item.ItemPrice, item.ProductBasePrice,
                    item.Variants.Select(v =>
                        CatalogPublishedVariantPricing.EffectivePrice(v, branchId)),
                    mandatoryMinimum);
                var price = originalPrice is { } leg
                    ? CatalogPricing.ApplyDiscount(leg, item.DiscountEnabled,
                        item.DiscountType, item.DiscountValue)
                    : (decimal?)null;
                var displayPrice = CatalogPricing.ResolveDisplayPrice(
                    null, price, null,
                    item.Variants.Select(v => CatalogPricing.ApplyDiscount(
                        CatalogPublishedVariantPricing.EffectivePrice(v, branchId),
                        item.DiscountEnabled, item.DiscountType, item.DiscountValue)),
                    mandatoryMinimum);
                // ProjectSections already applied the price leg: an item is
                // present only when a display price resolved. The code is
                // the item's agnostic-projection address (D-143 above), or
                // its x-marked display code when sold out; the
                // channel-filtered projection is a subset of the agnostic
                // display one, so the lookup cannot miss.
                var itemCode = codeByItem[item];
                dtos.Add(new CatalogPublicMenuItemDto(
                    item.Name, item.Description, item.ImageUrl,
                    price, displayPrice, item.Currency,
                    item.Variants.Select((v, variantIdx) => new CatalogPublicVariantDto(
                        v.Name,
                        CatalogPricing.ApplyDiscount(
                            CatalogPublishedVariantPricing.EffectivePrice(v, branchId),
                            item.DiscountEnabled, item.DiscountType, item.DiscountValue),
                        VariantOrderCode(itemCode, variantIdx),
                        OriginalPrice: CatalogPublishedVariantPricing.EffectivePrice(v, branchId))).ToArray(),
                    item.ModifierGroups.Select((g, groupIdx) => new CatalogPublicModifierGroupDto(
                        g.Name, g.IsRequired, g.MinSelections, g.MaxSelections,
                        g.Modifiers.Select((m, modifierIdx) => new CatalogPublicModifierDto(
                            m.Name,
                            CatalogPublishedModifierPricing.EffectiveDelta(m, branchId),
                            ModifierOrderCode(itemCode, groupIdx, modifierIdx))).ToArray())).ToArray(),
                    itemCode,
                    // The branch leg already filtered (branch-off items are
                    // absent), so the effective availability in this context
                    // IS the published item leg — plus the live legs: a
                    // deal with a deactivated component is Finished, and a
                    // deleted product is already absent from this display
                    // projection (the deleted leg is belt-and-braces).
                    IsAvailable: CatalogSoldOut.Effective(item, utcNow)
                        && !live.FinishedDealMenuItemIds.Contains(item.MenuItemId)
                        && !live.DeletedMenuItemIds.Contains(item.MenuItemId),
                    SoldOutUntilUtc: !CatalogSoldOut.Effective(item, utcNow)
                        ? item.SoldOutUntilUtc
                        : branchOverride is not null
                            && !CatalogSoldOut.Effective(branchOverride, utcNow)
                            ? branchOverride.SoldOutUntilUtc : null,
                    OriginalPrice: originalPrice,
                    OriginalDisplayPrice: originalDisplayPrice,
                    DiscountEnabled: item.DiscountEnabled,
                    DiscountType: item.DiscountType,
                    DiscountValue: item.DiscountValue,
                    IsDeal: item.IsDeal,
                    Components: item.IsDeal
                        ? (item.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                            .Select(c => new CatalogDealComponentSnapshotDto(c.Name, c.Quantity))
                            .ToArray()
                        : null,
                    // Savings vs the final discounted deal leg (deals have
                    // no add-ons, so the leg IS the display price); null
                    // when any component price is unknown or not positive,
                    // and null for a pre-FQA-016 snapshot (no payable
                    // marker): its frozen component prices may overstate
                    // the saving, so the claim waits for a republish.
                    SavingsAmount: item.IsDeal && item.DealComponentPricesPayable
                        ? CatalogPricing.DealSavings(
                            (item.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                                .Select(c => (c.Quantity, c.UnitPrice)), price)
                        : null));
            }
            sections.Add(new CatalogPublicMenuSectionDto(name, dtos));
        }
        return new CatalogPublicMenuDto(storeName, branchCode, branchName,
            menu.PublishedAtUtc ?? DateTime.MinValue, menu.PublishedVersion, sections);
    }

    /// <summary>
    /// The availability + price composition for a public read (decision 4),
    /// as the ordered section list both the public menu and the public-order
    /// resolver consume. With <paramref name="includeSoldOut"/> false (the
    /// ORDERABLE projection — the order-code address space ResolveAsync
    /// resolves against) an item is projected only when its item-level leg
    /// is available. With it true (the DISPLAY projection the public menu
    /// renders) a sold-out item is projected too, flagged on the DTO, while
    /// every other leg composes identically in both: the branch leg (when a
    /// branch context and an override exist) must be available — a
    /// not-sold-here item is absent, never greyed — the channel leg (when a
    /// channel was supplied) must offer the item, and the item must have at
    /// least one price leg for this context — the resolved base price OR an
    /// active priced variant (CatalogPricing.ResolveDisplayPrice,
    /// D-078/F-1). A variant-only-priced item therefore APPEARS, carrying
    /// its variant prices and the lowest of them as its display ("from")
    /// price — exactly the set publish validation accepts and the order
    /// validator can sell; an item with no price leg at all stays excluded,
    /// sold out or not.
    /// </summary>
    private static List<(string? Name, List<CatalogPublishedItem> Items)> ProjectSections(
        CatalogPublishedContent content, Guid? branchId, DateTime utcNow,
        CatalogChannel? channel = null,
        bool includeSoldOut = false, IReadOnlySet<Guid>? excludedMenuItemIds = null)
    {
        var sections = new List<(string? Name, List<CatalogPublishedItem> Items)>();
        var unsectioned = ProjectItems(content.UnsectionedItems, branchId, utcNow, channel, includeSoldOut, excludedMenuItemIds);
        if (unsectioned.Count > 0)
            sections.Add((null, unsectioned));
        foreach (var section in content.Sections.OrderBy(s => s.DisplayOrder))
        {
            var items = ProjectItems(section.Items, branchId, utcNow, channel, includeSoldOut, excludedMenuItemIds);
            if (items.Count > 0)
                sections.Add((section.Name, items));
        }
        return sections;
    }

    private static List<CatalogPublishedItem> ProjectItems(
        IReadOnlyList<CatalogPublishedItem> items, Guid? branchId, DateTime utcNow,
        CatalogChannel? channel = null, bool includeSoldOut = false,
        IReadOnlySet<Guid>? excludedMenuItemIds = null)
    {
        var result = new List<CatalogPublishedItem>();
        foreach (var item in items)
        {
            // Permanently deleted product (2026-12-16): absent from
            // every projection the caller marks excluded (the display
            // projections). The ORDERABLE projection never excludes —
            // it is the order-code address space, and positions inside
            // one published version never shift (see ProjectPublicMenu).
            if (excludedMenuItemIds is not null
                && excludedMenuItemIds.Contains(item.MenuItemId)) continue;
            // The item-level (sold-out) leg: the ONE leg the display
            // projection relaxes. The orderable projection keeps it, so a
            // sold-out item has no orderable address (see ProjectPublicMenu).
            // A Finished deal (component deactivated after publish) is
            // greyed in display with an x-marked code, but KEEPS its
            // position in the orderable projection: its availability is
            // a LIVE leg that can flip inside one published version, and
            // removing it would shift every later item's order code —
            // a cart minted before the deactivation would silently name
            // a different dish. With the position reserved, that cart's
            // deal code still resolves to the deal and validation
            // refuses it item_unavailable; no code ever re-points.
            // Sold out today only (2027-01-02): the leg carries an expiry,
            // so the item KEEPS its orderable position before and after
            // the expiry instant — removing it until tomorrow would shift
            // every later order code at midnight inside one published
            // version. Validation refuses it while the expiry is still
            // in force; display greys it with an x-code until then.
            if (!item.IsAvailable && item.SoldOutUntilUtc is null && !includeSoldOut) continue;
            // Channel leg (D-125, B-09): only when the caller supplied a
            // channel — the same per-channel applicability the order
            // validator composes, so a channel-filtered menu never displays
            // an item placement would refuse for that channel, sold out or
            // not. An undefined channel value offers nothing, exactly as in
            // validation (the validator's identical switch defaults closed).
            if (channel is { } ch && !(ch switch
            {
                CatalogChannel.DineIn => item.DineIn,
                CatalogChannel.Takeaway => item.Takeaway,
                CatalogChannel.WhatsAppOrdering => item.WhatsAppOrdering,
                CatalogChannel.Delivery => item.Delivery,
                _ => false
            })) continue;
            CatalogPublishedBranchOverride? branchOverride = branchId is { } id
                ? item.BranchOverrides.FirstOrDefault(x => x.BranchId == id)
                : null;
            // Branch leg: not sold at this branch = absent in BOTH
            // projections (branch-off is a menu-composition fact, not a
            // sold-out state to grey out).
            // Branch sold out today only: same position-reservation in
            // the orderable projection; in display it is absent while
            // the expiry is in force and appears by itself after.
            if (branchOverride is { IsAvailable: false }
                && (branchOverride.SoldOutUntilUtc is null
                    || (includeSoldOut && !CatalogSoldOut.Effective(branchOverride, utcNow))))
                continue;
            var price = CatalogPricing.ResolveDisplayPrice(
                branchOverride?.Price, item.ItemPrice, item.ProductBasePrice,
                item.Variants.Select(v =>
                    CatalogPublishedVariantPricing.EffectivePrice(v, branchId)));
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
    // position in the ORDERABLE projection of the public menu); a variant
    // code appends "/v{variant}"; a modifier code appends
    // "/m{group}.{modifier}". Codes are positional and version-scoped BY
    // DESIGN (the recorded B-01 default): they are stable for exactly one
    // published version, and resolution against any other version is a
    // stale refusal — never a silent re-interpretation against a menu the
    // customer did not see. A sold-out item's display code inserts an "x"
    // ("{version}-x{section}.{item}", position in the DISPLAY projection):
    // TryParseItemCode rejects it, so it can never resolve to an orderable
    // line, and minting it never shifts an orderable item's code.
    private static string ItemOrderCode(int version, int sectionIdx, int itemIdx)
        => FormattableString.Invariant($"{version}-{sectionIdx}.{itemIdx}");

    private static string SoldOutDisplayCode(int version, int sectionIdx, int itemIdx)
        => FormattableString.Invariant($"{version}-x{sectionIdx}.{itemIdx}");

    private static string VariantOrderCode(string itemCode, int variantIdx)
        => FormattableString.Invariant($"{itemCode}/v{variantIdx}");

    private static string ModifierOrderCode(string itemCode, int groupIdx, int modifierIdx)
        => FormattableString.Invariant($"{itemCode}/m{groupIdx}.{modifierIdx}");

    /// <summary>Parses an item code into (version, section, item). Strictly
    /// the minted grammar — anything else is not a code this surface issued.</summary>
    private static bool TryParseItemCode(string? code, out int version, out int sectionIdx, out int itemIdx)
    {
        version = sectionIdx = itemIdx = 0;
        if (string.IsNullOrWhiteSpace(code) || code.Length > MaxOrderCodeLength) return false;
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
        string? branchTimezone = null;
        if (request.BranchId is { } namedBranch)
        {
            var branch = await _branches.GetBranchAsync(request.TenantId, namedBranch, ct);
            if (branch is null || branch.StoreId != request.StoreId)
                return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
            branchTimezone = branch.Timezone;
        }

        // The store's primary published menu — the same selection
        // ValidateAsync makes (LoadPublishedCoreAsync), keeping the menu
        // meta so its PublishedVersion can be checked against the codes'.
        var (menu, content, _) = await LoadPublishedCoreAsync(
            request.TenantId, request.StoreId, request.BranchId, ct);
        if (menu is null || content is null)
            return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");

        // The SAME orderable projection the public menu minted codes
        // from. A Finished deal and a permanently deleted product keep
        // their positions there (see ProjectItems), so a code minted
        // before the deactivation/deletion still resolves to that
        // item — and validation then refuses it item_unavailable —
        // never to a different dish.
        var sections = ProjectSections(content, request.BranchId, _time.GetUtcNow().UtcDateTime);
        var seasonalHidden = SeasonalHiddenItemIds(content, ShopToday(branchTimezone));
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
            // Out-of-window seasonal group: position reserved in the
            // address space, but the code orders nothing today.
            if (seasonalHidden.Contains(item.MenuItemId))
                return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
            var itemCode = ItemOrderCode(version, sectionIdx, itemIdx);

            Guid? variantId = null;
            if (!string.IsNullOrWhiteSpace(line.VariantOrderCode))
            {
                var prefix = itemCode + "/v";
                if (line.VariantOrderCode.Length > MaxOrderCodeLength
                    || !line.VariantOrderCode.StartsWith(prefix, StringComparison.Ordinal)
                    || !int.TryParse(line.VariantOrderCode.AsSpan(prefix.Length), out var variantIdx)
                    || variantIdx < 0 || variantIdx >= item.Variants.Count)
                    return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
                variantId = item.Variants[variantIdx].VariantId;
            }

            if ((line.ModifierOrderCodes?.Count ?? 0) > MaxModifiersPerLine)
                return CatalogPublicOrderResolution.Failed("catalog.order_code_invalid");
            var modifierIds = new List<Guid>();
            foreach (var modifierCode in line.ModifierOrderCodes ?? Array.Empty<string>())
            {
                var prefix = itemCode + "/m";
                if (modifierCode is null || modifierCode.Length > MaxOrderCodeLength
                    || !modifierCode.StartsWith(prefix, StringComparison.Ordinal))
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
        var (menu, content, _) = await LoadPublishedCoreAsync(tenantId, storeId, branchId, ct);
        if (menu is null || content is null) return null;
        // Permanently deleted products are absent here too (2026-12-16):
        // this read names NEW order lines, and a deleted food can no
        // longer be sold. (Placed orders carry their own snapshots and
        // never read this.) Deactivated products stay — publish
        // semantics unchanged.
        var live = await LiveMenuStateAsync(tenantId, storeId, content, ct);
        var seasonalTimezone = branchId is { } seasonalBranch && HasSeasonalWindow(content)
            ? (await _branches.GetBranchAsync(tenantId, seasonalBranch, ct))?.Timezone
            : null;
        var seasonalHidden = SeasonalHiddenItemIds(content, ShopToday(seasonalTimezone));
        var rawItems = content.Sections.SelectMany(s => s.Items)
            .Concat(content.UnsectionedItems)
            .Where(i => !live.DeletedMenuItemIds.Contains(i.MenuItemId)
                && !seasonalHidden.Contains(i.MenuItemId))
            .GroupBy(i => i.MenuItemId)
            .Select(g => g.First())
            .ToArray();
        var items = rawItems
            .Select(item => new CatalogPublishedMenuItemReadDto(
                item.MenuItemId, item.Name, item.Variants.Select(v => new CatalogPublishedVariantReadDto(v.VariantId, v.Name)).ToArray(),
                item.ModifierGroups.SelectMany(g => g.Modifiers)
                    .Select(m => new CatalogPublishedModifierReadDto(m.ModifierId, m.Name,
                        CatalogPublishedModifierPricing.EffectiveDelta(m, branchId))).ToArray(),
                // B-24: the frozen prep notes ride the trusted read so
                // Orders snapshots them onto the line at placement.
                item.PrepNotes,
                item.IsDeal,
                item.IsDeal
                    ? (item.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                        .Select(c => new CatalogDealComponentSnapshotDto(c.Name, c.Quantity))
                        .ToArray()
                    : null))
            .ToArray();
        return new CatalogPublishedMenuReadDto(items, rawItems.FirstOrDefault()?.Currency);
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

    /// <summary>S-06 (audit L4-05) per-line caps, mirrored at Orders'
    /// request boundary (OrderPlacementLimits — per-module copy, the
    /// house pattern): chosen add-ons per line and one order code's
    /// length. Without them a single line could carry ~10^4 repeated
    /// modifier ids/codes (bounded only by the request body) through
    /// resolution, distinct/selection checks and fingerprint sorting.
    /// Generous for any real dish; minted order codes are far shorter
    /// than the length cap.</summary>
    public const int MaxModifiersPerLine = 50;
    public const int MaxOrderCodeLength = 64;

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
        string? branchTimezone = null;
        if (request.BranchId is { } namedBranch)
        {
            var branch = await _branches.GetBranchAsync(request.TenantId, namedBranch, ct);
            if (branch is null || branch.StoreId != request.StoreId)
                return CatalogOrderValidationResult.Invalid("catalog.branch_not_found");
            branchTimezone = branch.Timezone;
        }

        // The published menu for THIS store (and branch, when named): the same
        // selection the public surface makes, minus the public-visibility legs —
        // an order is a trusted server-side call, so storefront publicity and
        // the digital-menu entitlement do not gate it; ownership, publication
        // and assignment do. ONE snapshot read prices AND names the lines
        // (Phase 2 single-read rule — see CatalogValidatedLine).
        var (menu, content, anyUsableSnapshot) = await LoadPublishedCoreAsync(
            request.TenantId, request.StoreId, request.BranchId, ct);
        if (menu is null || content is null)
            return CatalogOrderValidationResult.Invalid(
                anyUsableSnapshot ? "catalog.menu_not_assigned" : "catalog.menu_not_published");

        var itemsById = content.Sections.SelectMany(s => s.Items)
            .Concat(content.UnsectionedItems)
            .GroupBy(i => i.MenuItemId)
            .ToDictionary(g => g.Key, g => g.First());
        // Live legs, one query: a deal whose component was deactivated
        // after publish (2026-12-15) and a product permanently deleted
        // after publish (2026-12-16) both refuse as item_unavailable,
        // exactly as the public menu greys/hides them. This is the
        // delete-vs-order arbitrator: an order validated before the
        // delete commits keeps its snapshot; validation after the
        // delete commits refuses the deleted food. No lock needed.
        var live = await LiveMenuStateAsync(
            request.TenantId, request.StoreId, content, ct);
        var seasonalHidden = SeasonalHiddenItemIds(content, ShopToday(branchTimezone));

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
            if (!CatalogSoldOut.Effective(item, _time.GetUtcNow().UtcDateTime)
                || live.FinishedDealMenuItemIds.Contains(item.MenuItemId)
                || live.DeletedMenuItemIds.Contains(item.MenuItemId)
                || seasonalHidden.Contains(item.MenuItemId))
                return CatalogOrderValidationResult.Invalid("catalog.item_unavailable");
            CatalogPublishedBranchOverride? branchOverride = request.BranchId is { } bid
                ? item.BranchOverrides.FirstOrDefault(x => x.BranchId == bid)
                : null;
            if (branchOverride is not null
                && !CatalogSoldOut.Effective(branchOverride, _time.GetUtcNow().UtcDateTime))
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
            if (chosenIds.Length > MaxModifiersPerLine)
                return CatalogOrderValidationResult.Invalid("catalog.modifier_invalid");
            if (chosenIds.Length != chosenIds.Distinct().Count())
                return CatalogOrderValidationResult.Invalid("catalog.modifier_invalid");
            var deltas = new List<decimal>();
            var chosenModifiers = new List<CatalogPublishedModifier>();
            foreach (var group in item.ModifierGroups)
            {
                var inGroup = group.Modifiers
                    .Where(m => chosenIds.Contains(m.ModifierId)).ToArray();
                if (inGroup.Length < group.MinSelections || inGroup.Length > group.MaxSelections)
                    return CatalogOrderValidationResult.Invalid("catalog.selection_rules");
                deltas.AddRange(inGroup.Select(m =>
                    CatalogPublishedModifierPricing.EffectiveDelta(m, request.BranchId)));
                chosenModifiers.AddRange(inGroup);
            }
            var knownModifierIds = item.ModifierGroups
                .SelectMany(g => g.Modifiers).Select(m => m.ModifierId).ToHashSet();
            if (chosenIds.Any(id => !knownModifierIds.Contains(id)))
                return CatalogOrderValidationResult.Invalid("catalog.modifier_invalid");

            // THE price (decision 3): resolved from the frozen legs, variant
            // replaces, the frozen product discount reduces that leg, then
            // deltas add undiscounted — the server's number, never the
            // client's, and the same number the public/staff projections
            // displayed for this snapshot.
            var basePrice = CatalogPricing.ResolveBasePrice(
                branchOverride?.Price, item.ItemPrice, item.ProductBasePrice);
            // Q-09: the size leg is the branch's size price where set.
            var variantPrice = variant is null
                ? (decimal?)null
                : CatalogPublishedVariantPricing.EffectivePrice(variant, request.BranchId);
            var unit = CatalogPricing.ComposeUnitPrice(basePrice, variantPrice, deltas,
                item.DiscountEnabled, item.DiscountType, item.DiscountValue);
            if (unit is null)
                return CatalogOrderValidationResult.Invalid("catalog.price_missing");
            // Q-03 (L12-05): price-history snapshot from this same read.
            // Original = undiscounted leg + the same deltas (the twin of
            // UnitPrice); deal savings use the public menu's exact
            // formula against the final discounted deal leg (deals carry
            // no modifiers, so the leg is the unit) — including the
            // FQA-016 heal: a pre-fix snapshot (no payable marker)
            // snapshots no savings claim onto the receipt either. The
            // charged unit above is untouched either way.
            var originalUnit = CatalogPricing.ComposeUnitPrice(basePrice, variantPrice, deltas);
            var discountedLeg = CatalogPricing.ApplyDiscount(
                (variantPrice ?? basePrice)!.Value,
                item.DiscountEnabled, item.DiscountType, item.DiscountValue);
            var savings = item.IsDeal && item.DealComponentPricesPayable
                ? CatalogPricing.DealSavings(
                    (item.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                        .Select(c => (c.Quantity, c.UnitPrice)), discountedLeg)
                : null;
            // Snapshot payload from THIS read, modifiers in the caller's
            // chosen order: names/deltas can never describe a different
            // published version than the unit price above.
            var modifierById = chosenModifiers.ToDictionary(m => m.ModifierId);
            lines.Add(new CatalogValidatedLine(item.MenuItemId, variant?.VariantId,
                unit.Value, line.Quantity, unit.Value * line.Quantity, item.Currency,
                ProductName: item.Name, VariantName: variant?.Name, PrepNotes: item.PrepNotes,
                Modifiers: chosenIds.Select(id => modifierById[id])
                    .Select(m => new CatalogValidatedModifier(m.ModifierId, m.Name,
                        CatalogPublishedModifierPricing.EffectiveDelta(m, request.BranchId)))
                    .ToArray(),
                // Deal: the frozen composition rides the validated line
                // so Orders snapshots it for the kitchen (single-read).
                IsDeal: item.IsDeal,
                DealComponents: item.IsDeal
                    ? (item.Components ?? Array.Empty<CatalogPublishedDealComponent>())
                        .Select(c => new CatalogDealComponentSnapshotDto(c.Name, c.Quantity))
                        .ToArray()
                    : null,
                OriginalUnitPrice: originalUnit,
                DiscountType: item.DiscountEnabled ? item.DiscountType : null,
                DiscountValue: item.DiscountEnabled ? item.DiscountValue : null,
                SavingsAmount: savings));
        }
        return CatalogOrderValidationResult.Valid(lines, currency, menu.PublishedVersion);
    }
}
