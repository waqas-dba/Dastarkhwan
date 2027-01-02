using CoreKit.Catalog.Contracts;

namespace CoreKit.Catalog.Domain;

/// <summary>
/// A reusable food or drink definition (spec §7.1, D-076): the tenant-store's
/// product identity, independent of every menu placement. TenantId and StoreId are
/// carried on the row so the fail-closed tenant query filter applies directly (the
/// Store discipline). A product may be permanently deleted even after it
/// has been ordered (owner reversal 2026-12-16): order lines snapshot the
/// name/variant/modifiers/prices as sold and carry no FK back here, and
/// the published-menu reads live-check product existence, so a deleted
/// food stops selling at once while history stays intact.
/// </summary>
public sealed class CatalogProduct
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public string Name { get; set; } = null!;
    public string? Description { get; set; }
    /// <summary>URL reference only — the platform has no file storage (D-076
    /// decision 8, the Store logo/cover precedent).</summary>
    public string? ImageUrl { get; set; }
    /// <summary>Kitchen preparation notes (B-24, D-128): the product-level
    /// default instruction ("less spicy", "well done") the kitchen sees. It is
    /// frozen into the published snapshot and from there onto each order line;
    /// staff/kitchen-visible only — never on the public menu or a customer
    /// receipt.</summary>
    public string? PrepNotes { get; set; }
    /// <summary>The LAST price fallback (D-076 decision 3): menu-item price and
    /// branch override both outrank it. Null is legitimate — a product priced only
    /// by its placements (or only by variants) carries no base price.</summary>
    public decimal? BasePrice { get; set; }
    /// <summary>ISO 4217 currency code the product's prices are denominated in.
    /// Validated against the platform's supported set (today: PKR only, the Store
    /// STR-FR-032 set); the set is the extension point.</summary>
    public string Currency { get; set; } = "PKR";
    /// <summary>Product-wise discount (owner directive 2026-12-15): when
    /// enabled, DiscountType/DiscountValue reduce the variant-or-base
    /// price leg at publish-frozen pricing time (CatalogPricing.
    /// ApplyDiscount); modifier deltas are never discounted. Type/value
    /// may stay set while disabled (a remembered discount the editor can
    /// re-enable); enabled requires both, validated at write.</summary>
    public bool DiscountEnabled { get; set; }
    public CatalogDiscountType? DiscountType { get; set; }
    public decimal? DiscountValue { get; set; }
    /// <summary>Deal/bundle product (owner directive 2026-12-15,
    /// superseding the no-deals ruling): the deal IS a product — its price
    /// is this row's BasePrice / placement / branch-override legs as usual
    /// (the product discount may apply to it), and name/description/image/
    /// active reuse the product fields. What is inside lives in
    /// <see cref="CatalogDealComponent"/> rows. A deal has NO variants and
    /// NO modifier groups (refused at write); its components are distinct
    /// standard products of the same store (no nesting).</summary>
    public bool IsDeal { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<CatalogProductVariant> Variants { get; set; } = new List<CatalogProductVariant>();
    /// <summary>Reusable add-on group assignments (2026-12-16): the groups
    /// this food uses. A group is store-level and may be assigned to many
    /// foods; this collection is the assignment leg, never ownership.</summary>
    public ICollection<CatalogProductModifierGroup> ModifierGroupAssignments { get; set; } = new List<CatalogProductModifierGroup>();
    /// <summary>The bundle composition when <see cref="IsDeal"/>; empty for
    /// a standard product.</summary>
    public ICollection<CatalogDealComponent> DealComponents { get; set; } = new List<CatalogDealComponent>();
}

/// <summary>
/// One component of a deal product (2026-12-15): Quantity copies of a
/// standard product of the same store. Grandchild row, reached through the
/// tenant-filtered deal product (the variant discipline) — no TenantId of
/// its own; the RLS policy chains through DealProductId to CAT_Products.
/// The deal leg cascades (deleting the deal deletes its composition); the
/// component leg RESTRICTS (a product inside a deal cannot be hard-deleted
/// under it — the service answers catalog.product_in_deal first, this FK
/// is the backstop). Deactivating a component is allowed and makes the
/// published deal Finished until it is reactivated or the menu is
/// republished without it.
/// </summary>
public sealed class CatalogDealComponent
{
    public Guid Id { get; set; }
    public Guid DealProductId { get; set; }
    public CatalogProduct DealProduct { get; set; } = null!;
    public Guid ComponentProductId { get; set; }
    public CatalogProduct ComponentProduct { get; set; } = null!;
    /// <summary>How many of the component the deal contains (1..20,
    /// validated at write and check-constrained).</summary>
    public int Quantity { get; set; }
    public int DisplayOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// A menu: a named collection of placements offered to customers (spec §7.3).
/// The row is the DRAFT working copy; publication writes an immutable snapshot
/// (CatalogPublishedMenu, Phase 5) and flips the pointer fields below — the draft
/// keeps evolving without ever touching what customers see (D-076 decision 5).
/// Version is the draft revision counter: every content mutation increments it,
/// and a snapshot records the revision it captured, which is how
/// "has unpublished changes" is derived without a second copy of the menu.
/// </summary>
public sealed class CatalogMenu
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public string Name { get; set; } = null!;
    public string? Description { get; set; }
    public int DisplayOrder { get; set; }
    /// <summary>The store's lazily-initialized default menu (D-076 decision 6):
    /// exactly one per store, backstopped by the partial unique index
    /// (StoreId) WHERE IsDefault.</summary>
    public bool IsDefault { get; set; }
    public CatalogMenuStatus Status { get; set; } = CatalogMenuStatus.Draft;
    /// <summary>Draft revision: incremented by every mutation of the menu or its
    /// content (sections, items, assignments, overrides).</summary>
    public int Version { get; set; }
    /// <summary>The current published snapshot, or null when the menu has never
    /// been published. Written only by the publish operation, atomically with the
    /// snapshot row itself.</summary>
    public Guid? PublishedSnapshotId { get; set; }
    /// <summary>Monotonic publication counter (0 = never published); the snapshot
    /// row carries the same number.</summary>
    public int PublishedVersion { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    /// <summary>
    /// When the current draft first diverged from the live snapshot (Phase 4
    /// D5d, 2026-12-27) — the honest "unpublished changes since …" stamp.
    /// Stamped by TouchMenu on the first draft mutation after a publish (or
    /// after creation / taking the menu offline), kept across later edits,
    /// cleared by publish. Null = the draft matches what is live, or the
    /// menu is untouched. <see cref="DraftChangedAtUnknown"/> is the legacy
    /// sentinel: the migration backfills it onto menus that ALREADY carried
    /// unpublished changes before this column existed, so their age reads
    /// unknown (null on every DTO) and a later edit never re-stamps a
    /// younger, lying age over changes that predate the column; publishing
    /// clears it like any stamp. Never expose the sentinel itself.
    /// </summary>
    public DateTime? DraftChangedAtUtc { get; set; }

    /// <summary>The legacy unknown-age sentinel for
    /// <see cref="DraftChangedAtUtc"/> (see its summary). A real stamp is
    /// always a clock reading, so year 1 can never collide with one.</summary>
    public static readonly DateTime DraftChangedAtUnknown =
        DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<CatalogMenuSection> Sections { get; set; } = new List<CatalogMenuSection>();
    public ICollection<CatalogMenuItem> Items { get; set; } = new List<CatalogMenuItem>();
}

/// <summary>
/// One section of a menu (D-076 decision 1): a name, a
/// display order and an active flag — the menu's own organization, nothing more.
/// NOT Store's BranchSection (physical seating labels share no data with menu
/// organization). Grandchild row: no TenantId and no tenant filter of its own —
/// reached through the tenant-filtered menu (the Store grandchild discipline).
/// Sections delete only through the explicit delete operation
/// (2026-12-16), which unsections their placements first — a placement's
/// section reference can never dangle.
/// </summary>
public sealed class CatalogMenuSection
{
    public Guid Id { get; set; }
    public Guid MenuId { get; set; }
    public CatalogMenu Menu { get; set; } = null!;
    public string Name { get; set; } = null!;
    public int DisplayOrder { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>Seasonal window (Ramadan group): shop-local dates the
    /// group shows to customers, inclusive both ends. Null leg = open
    /// on that side; both null = always shows. Frozen into the
    /// published snapshot; the resolver hides the whole group outside
    /// the window at READ time in the shop timezone, so one publish
    /// before Ramadan serves the season and ends itself — no
    /// republish at either boundary.</summary>
    public DateOnly? ShowFrom { get; set; }
    public DateOnly? ShowTo { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<CatalogMenuItem> Items { get; set; } = new List<CatalogMenuItem>();
}

/// <summary>
/// The placement of a product on a menu (spec §7.4): menu-specific display data
/// and price live here, never on the shared product. SectionId is optional (an
/// unsectioned placement renders in the menu's default group); when set, the
/// service validates the section belongs to THIS menu — a foreign section
/// answers as catalog.not_found, never a validation error that would confirm it
/// exists elsewhere (the Store STR-SEC-003 discipline). The channel booleans are
/// the item's channel APPLICABILITY (configuration): whether the item is offered
/// on dine-in / takeaway / WhatsApp / delivery menus — a separate leg from the
/// branch's channel configuration and entitlement, composed at read (D-076
/// decision 4). Grandchild row, reached through the filtered menu.
/// </summary>
public sealed class CatalogMenuItem
{
    public Guid Id { get; set; }
    public Guid MenuId { get; set; }
    public CatalogMenu Menu { get; set; } = null!;
    public Guid? SectionId { get; set; }
    public CatalogMenuSection? Section { get; set; }
    public Guid ProductId { get; set; }
    public CatalogProduct Product { get; set; } = null!;
    public int DisplayOrder { get; set; }
    /// <summary>The placement's own price: outranks the product base price, is
    /// outranked by a branch override (D-076 decision 3). Null = fall through.</summary>
    public decimal? Price { get; set; }
    /// <summary>Optional menu-specific description override; null renders the
    /// product's own description.</summary>
    public string? Description { get; set; }
    /// <summary>The item-level availability leg: false = temporarily unavailable
    /// (sold out today) — distinct from the product's active state, the section's
    /// active state and any branch override (D-076 decision 4).</summary>
    public bool IsAvailable { get; set; } = true;
    /// <summary>Sold out today only (2027-01-02): when IsAvailable is
    /// false and this instant is set, the placement is back by itself
    /// at/after it (tomorrow morning shop time) — every read composes
    /// CatalogSoldOut.Effective, no job rewrites the row. Null = sold
    /// out until turned back on. Frozen into the published snapshot.</summary>
    public DateTime? SoldOutUntilUtc { get; set; }
    public bool DineIn { get; set; } = true;
    public bool Takeaway { get; set; } = true;
    public bool WhatsAppOrdering { get; set; } = true;
    public bool Delivery { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<CatalogBranchItemOverride> BranchOverrides { get; set; } = new List<CatalogBranchItemOverride>();
}

/// <summary>
/// A selectable version of a product (spec §7.5): Small / Regular / Large, Single /
/// Double. Carries its own ABSOLUTE price (D-076 decision 2) — selecting a variant
/// replaces the resolved item price entirely; there is no adjustment arithmetic
/// to disagree about. Grandchild row, reached through the tenant-filtered product.
/// </summary>
public sealed class CatalogProductVariant
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public CatalogProduct Product { get; set; } = null!;
    public string Name { get; set; } = null!;
    public decimal Price { get; set; }
    public int DisplayOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// A set of related customer choices (spec §7.6): "Extra toppings",
/// "Choose a drink". REUSABLE (Menu Builder 2026-12-16): the group is
/// STORE-level (TenantId/StoreId on the row, fail-closed tenant filter)
/// and is assigned to foods through <see cref="CatalogProductModifierGroup"/>
/// — one group, many foods, one edit changes them all. ProductId is only
/// the ORIGIN food a legacy/per-food create started on (null for a
/// store-level group); assignments are the truth. The selection rules
/// (IsRequired, MinSelections, MaxSelections) are validated server-side
/// at configuration time AND re-validated against every order line.
/// </summary>
public sealed class CatalogModifierGroup
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    /// <summary>Origin food only (see class summary); null = created
    /// store-level. Deleting the origin food clears this, never the group.</summary>
    public Guid? ProductId { get; set; }
    public CatalogProduct? Product { get; set; }
    public string Name { get; set; } = null!;
    /// <summary>Whether the customer must make a selection from this group.
    /// Required implies MinSelections ≥ 1 — enforced by the service and
    /// backstopped by a check constraint.</summary>
    public bool IsRequired { get; set; }
    public int MinSelections { get; set; }
    public int MaxSelections { get; set; } = 1;
    public int DisplayOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<CatalogModifier> Modifiers { get; set; } = new List<CatalogModifier>();
    public ICollection<CatalogProductModifierGroup> Assignments { get; set; } = new List<CatalogProductModifierGroup>();
}

/// <summary>
/// One food's use of one reusable add-on group (2026-12-16): the unique
/// (ProductId, GroupId) pair, with the order the group shows on THAT food.
/// Both legs cascade: deleting the food or the group removes the
/// assignment, never the other side. Grandchild row — isolation by
/// construction through the tenant-filtered product/group; the RLS policy
/// chains through ProductId to CAT_Products.
/// </summary>
public sealed class CatalogProductModifierGroup
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public CatalogProduct Product { get; set; } = null!;
    public Guid GroupId { get; set; }
    public CatalogModifierGroup Group { get; set; } = null!;
    public int DisplayOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// One choice inside a modifier group (spec §7.6): "Extra Cheese", "No Onion".
/// PriceDelta is the amount ADDED to the line when this modifier is selected
/// (≥ 0; free choices carry 0). Modifier pricing is additive by definition —
/// unlike variants, which replace the price (D-076 decision 2). Grandchild row,
/// reached through its group.
/// </summary>
public sealed class CatalogModifier
{
    public Guid Id { get; set; }
    public Guid GroupId { get; set; }
    public CatalogModifierGroup Group { get; set; } = null!;
    public string Name { get; set; } = null!;
    public decimal PriceDelta { get; set; }
    public int DisplayOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// One branch's different price for one add-on choice (Menu Builder
/// 2026-12-16): PriceDelta REPLACES the choice's store delta at that
/// branch only — clearing the row returns the choice to the one store
/// price. Frozen into the published snapshot per choice; public/staff/
/// order pricing compose the branch delta when a branch context is
/// present. BranchId is a plain value validated through IBranchResolver
/// at write time (no cross-schema FK). Grandchild row, reached through
/// its modifier and group; the RLS policy chains the same way.
/// </summary>
public sealed class CatalogBranchModifierOverride
{
    public Guid Id { get; set; }
    public Guid ModifierId { get; set; }
    public CatalogModifier Modifier { get; set; } = null!;
    public Guid BranchId { get; set; }
    public decimal PriceDelta { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// One branch's different price for one size/variant (Q-09, 2026-12-17):
/// Price REPLACES the size's store price at that branch only — clearing
/// the row returns the size to the one store price. Frozen into the
/// published snapshot per size; public/staff/order pricing compose the
/// branch price when a branch context is present (the branch add-on
/// choice price pattern, for sizes). BranchId is a plain value validated
/// through IBranchResolver at write time (no cross-schema FK).
/// Grandchild row, reached through its variant and product; the RLS
/// policy chains the same way.
/// </summary>
public sealed class CatalogBranchVariantOverride
{
    public Guid Id { get; set; }
    public Guid VariantId { get; set; }
    public CatalogProductVariant Variant { get; set; } = null!;
    public Guid BranchId { get; set; }
    public decimal Price { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// A branch's override of one menu item (spec §8): a branch-specific price and/or
/// a branch-specific availability flag. Price is the FIRST price fallback
/// (D-076 decision 3) — null means "no price override", never "unavailable"; the
/// availability leg is separate (IsAvailable). BranchId is a plain value
/// validated through IBranchResolver at write time (no cross-schema FK).
/// Grandchild row, reached through the filtered menu's item.
/// </summary>
public sealed class CatalogBranchItemOverride
{
    public Guid Id { get; set; }
    public Guid MenuItemId { get; set; }
    public CatalogMenuItem MenuItem { get; set; } = null!;
    public Guid BranchId { get; set; }
    public decimal? Price { get; set; }
    public bool IsAvailable { get; set; } = true;
    /// <summary>Branch sold out today only (2027-01-02): the branch
    /// leg's expiry, same read-time rule as the placement leg.</summary>
    public DateTime? SoldOutUntilUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// One row of a menu's branch assignment (CAT-10): the menu is offered at this
/// branch. The assignment is a SET with set semantics — an EMPTY set for a menu
/// means "all branches of the store" (D-076 decision 4), so assignment only ever
/// narrows. BranchId is a plain value validated through IBranchResolver at write
/// time (no cross-schema FK). Grandchild row, reached through the filtered menu.
/// </summary>
public sealed class CatalogMenuBranch
{
    public Guid Id { get; set; }
    public Guid MenuId { get; set; }
    public CatalogMenu Menu { get; set; } = null!;
    public Guid BranchId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
}

/// <summary>
/// An immutable published snapshot of a menu (D-076 decision 5): the composed
/// menu frozen as one JSONB document (see CatalogPublishedContent) at publish
/// time. Rows are never updated after creation — a re-publish writes a NEW row
/// and flips the menu's pointer. Public reads and order validation serve ONLY
/// the snapshot the menu currently points at. The storage lands with the Phase 4
/// read surfaces that consume it; the publish OPERATION lands in Phase 5.
/// Tenant-owned (TenantId/StoreId on the row, fail-closed filter applies).
/// </summary>
public sealed class CatalogPublishedMenu
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Guid MenuId { get; set; }
    /// <summary>The menu's monotonic publication counter at this snapshot (1 = first publish).</summary>
    public int PublishedVersion { get; set; }
    /// <summary>The draft revision this snapshot captured — compared against the
    /// menu's current Version to derive HasUnpublishedChanges.</summary>
    public int SourceDraftVersion { get; set; }
    /// <summary>The frozen menu document (JSONB on PostgreSQL).</summary>
    public string Content { get; set; } = null!;
    public DateTime PublishedAtUtc { get; set; }
    public Guid? PublishedBy { get; set; }
}

/// <summary>
/// One uploaded workbook staged for review (CAT-13): the import's unit of
/// idempotency — confirming a session applies its rows exactly once, and a
/// second confirm answers the recorded outcome without re-applying.
/// Exactly-once is enforced, not just observed (D-078/F-3): a confirm CLAIMS
/// the session by setting ConfirmationKey with a conditional update inside
/// its own transaction (only a Staged, unclaimed session can be claimed), so
/// two concurrent confirms cannot both apply — the claim, the apply and the
/// Confirmed close-out commit or roll back together, and a rolled-back
/// confirm leaves no claim behind: the session is Staged and retryable.
/// Tenant-owned (fail-closed filter applies).
/// </summary>
public sealed class CatalogImportSession
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public string FileName { get; set; } = null!;
    public CatalogImportStatus Status { get; set; } = CatalogImportStatus.Staged;
    /// <summary>The confirm claim (design §3.1's idempotency key): the token of
    /// the one confirm that owns/owned this session's application. Null while
    /// no confirm has claimed the session; set atomically at confirm start and
    /// kept after confirmation as the record of which confirm applied it.</summary>
    public Guid? ConfirmationKey { get; set; }
    /// <summary>The menu the confirm applied into (draft only), once confirmed.</summary>
    public Guid? TargetMenuId { get; set; }
    /// <summary>Rows applied by the confirm — the idempotent outcome record.</summary>
    public int AppliedCount { get; set; }
    /// <summary>Rows the confirm skipped by resolution — persisted with the
    /// applied count (ERR-14) so an idempotent re-confirm reports the ORIGINAL
    /// outcome instead of claiming nothing was skipped.</summary>
    public int SkippedCount { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? ConfirmedAtUtc { get; set; }
    /// <summary>The client's idempotency key for the send that staged this
    /// session (CTO-03): a retried first part carrying the same key answers
    /// this session instead of staging a duplicate list. Null for sends
    /// that carry no key (the server CSV upload, older clients). Unique per
    /// store where present.</summary>
    public string? ClientStageKey { get; set; }
    public ICollection<CatalogImportRow> Rows { get; set; } = new List<CatalogImportRow>();
}

/// <summary>
/// One normalized staged row (CAT-13): what the parser read, what the merchant
/// edited it into, and how it will resolve at confirm. Grandchild row, reached
/// through the tenant-filtered session. VariantCandidatesJson carries the extra
/// price columns as [{name, price}] — created as variants only when the row's
/// AcceptVariants is set at confirm.
/// </summary>
public sealed class CatalogImportRow
{
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    public CatalogImportSession Session { get; set; } = null!;
    public string SheetName { get; set; } = null!;
    public int RowNumber { get; set; }
    public string? SectionName { get; set; }
    public string ProductName { get; set; } = null!;
    public string? Description { get; set; }
    public decimal? Price { get; set; }
    /// <summary>The price cell held a formula: the staged value is the cell's
    /// cached result, flagged for the merchant's review — never trusted.</summary>
    public bool PriceIsFormula { get; set; }
    public string? VariantCandidatesJson { get; set; }
    /// <summary>The row's product image URL (B-22, D-128): carried from the
    /// client-mapped row onto the created/updated product at confirm. The CSV
    /// path has no source column for it and always stages null.</summary>
    public string? ImageUrl { get; set; }
    /// <summary>The row's modifier-group spec (B-22, D-128), persisted as JSON
    /// in the VariantCandidatesJson pattern: validated at staging, applied to
    /// the product at confirm. Null = the row carries no modifier spec.</summary>
    public string? ModifierGroupsJson { get; set; }
    /// <summary>The row's prep notes (B-22/B-24, D-128): lands on the product's
    /// PrepNotes at confirm.</summary>
    public string? PrepNotes { get; set; }
    public CatalogImportRowResolution Resolution { get; set; } = CatalogImportRowResolution.Undecided;
    /// <summary>The existing product this row's name matched at staging time
    /// (the UpdateMatched target), or null for a genuinely new product.</summary>
    public Guid? MatchedProductId { get; set; }
    public bool AcceptVariants { get; set; }
    /// <summary>Row-level validation error; a row carrying one cannot apply
    /// until the merchant edits it clean.</summary>
    public string? Error { get; set; }
    /// <summary>What this row is (CTO-02 universal importer). Product rows
    /// staged before the universal importer read Product — the column
    /// default backfills them.</summary>
    public CatalogImportEntityKind EntityKind { get; set; } = CatalogImportEntityKind.Product;
    /// <summary>The kind-specific legs (CatalogImportEntityPayloadDto) as
    /// JSON, in the ModifierGroupsJson pattern. Null for product rows.</summary>
    public string? EntityPayloadJson { get; set; }
    /// <summary>The append part that staged this row (CTO-03): the client's
    /// idempotency key for that part, stamped on every row it carried, so
    /// a retried append is recognised and answered as a no-op instead of
    /// duplicating the part's rows. Null for first-part/CSV rows.</summary>
    public string? AppendPartKey { get; set; }
}

/// <summary>
/// One applied Prices smart batch (2027-01-02) — the idempotency record.
/// No generic idempotency store exists in Catalog (the import/first-food
/// keys are operation-specific), so the batch carries its own minimal
/// record: the client's key (unique per tenant), the payload fingerprint
/// (CoreKit.Shared.IdempotencyFingerprint, the money-key discipline), and
/// the exact result JSON a replay must return without re-applying. The
/// row lands in the SAME transaction as the difference changes and their
/// audit rows — a batch is never applied without its record, nor recorded
/// without applying. Tenant-owned (fail-closed filter + tenant-direct RLS
/// policy); purged with the tenant's catalog data.
/// </summary>
public sealed class CatalogBranchDifferenceBatch
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Guid MenuId { get; set; }
    public Guid TargetBranchId { get; set; }
    public string IdempotencyKey { get; set; } = null!;
    /// <summary>SHA-256 hex of the canonical request payload.</summary>
    public string RequestFingerprint { get; set; } = null!;
    /// <summary>The BranchDifferencesBatchResultDto as JSON (web defaults),
    /// returned verbatim on an idempotent replay.</summary>
    public string ResultJson { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
}

/// <summary>Catalog audit entry, mirroring Store's audit shape. StoreId is carried
/// so catalog operations audit into one table across the module's rounds.</summary>
public sealed class CatalogAuditLog
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public string Operation { get; set; } = null!;
    public string EntityType { get; set; } = null!;
    public string EntityId { get; set; } = null!;
    public Guid? ActorId { get; set; }
    public string? Reason { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}

/// <summary>
/// One structured menu-activity event ("Changes today", 2027-01-02):
/// the projection written in the SAME transaction as the catalog write
/// it describes — never parsed from audit text, and old audit rows are
/// never backfilled into it. Names/values are snapshots (a deleted
/// food stays readable). BranchId null = a shared-menu change (visible
/// to every branch manager it affects, i.e. all of them); a set
/// BranchId scopes the row to that branch. Tenant-owned (fail-closed
/// filter + tenant-direct RLS); purged with the tenant's catalog data.
/// </summary>
public sealed class CatalogMenuActivityEvent
{
    public Guid Id { get; set; }
    /// <summary>Monotonic insertion sequence (identity): the drawer
    /// cursor and newest-first order ride this, never the clock —
    /// same-instant events (bulk saves, fake clocks) stay ordered.</summary>
    public long Seq { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public DateTime OccurredAtUtc { get; set; }
    public Guid? ActorId { get; set; }
    public string ActorName { get; set; } = null!;
    public string ActorRole { get; set; } = null!;
    public Guid? BranchId { get; set; }
    public string? BranchName { get; set; }
    /// <summary>"prices" | "sold" | "menu".</summary>
    public string Category { get; set; } = null!;
    public string Title { get; set; } = null!;
    public string? Detail { get; set; }
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public bool IsLive { get; set; }
    public bool Risk { get; set; }
    /// <summary>Structured deleted/removed flag (Business activity
    /// "Deleted" filter) — never inferred from the title text.</summary>
    public bool IsDeleted { get; set; }
    public int BatchCount { get; set; } = 1;
    /// <summary>"prices" | "foods" | "menu" — the exact surface to open.</summary>
    public string TargetKind { get; set; } = null!;
    public Guid? TargetBranchId { get; set; }
    public string? TargetQuery { get; set; }
}

/// <summary>
/// Per-user seen state for menu activity (2027-01-02): one row per
/// (tenant, user); events at/before SeenThroughUtc read seen, and the
/// caller's own events never count as unseen. Marking seen never
/// deletes history. Tenant-owned like the events.
/// </summary>
public sealed class CatalogMenuActivitySeen
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Guid UserId { get; set; }
    public DateTime SeenThroughUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
