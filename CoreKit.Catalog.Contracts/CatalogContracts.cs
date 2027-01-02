using System.Text.Json.Serialization;

namespace CoreKit.Catalog.Contracts;

/// <summary>
/// How a product-wise discount (owner directive 2026-12-15) reduces the
/// variant-or-base price leg: Percentage takes that percent off the leg;
/// FixedAmount subtracts that amount from the leg (clamped at zero when
/// priced, so it may exceed a given leg). Modifier deltas are never
/// discounted. Serialized as its name ("Percentage" / "FixedAmount") on
/// every surface — the enum-level converter, so request, product, public
/// and staff DTOs and the published snapshot all carry the same spelling.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CatalogDiscountType
{
    Percentage = 1,
    FixedAmount = 2
}

/// <summary>
/// The working-copy lifecycle of a menu (D-076 decision 5): a menu is edited as a
/// Draft and may be Archived (retired; serves nothing, accepts no edits). "Published"
/// is deliberately NOT a state of this enum — publication is the presence of a
/// published snapshot the menu points at (see <see cref="CatalogMenuDto.IsPublished"/>),
/// so a menu can be simultaneously published AND have newer unpublished draft edits,
/// which is the normal state of a live restaurant menu.
/// </summary>
public enum CatalogMenuStatus { Draft, Archived }

/// <summary>
/// One ordering channel, mirroring Store's fixed channel set (BranchChannel in
/// Store.Contracts carries the same four values in the same order). Catalog.Contracts
/// references no other Contracts project (the module boundary matrix), so the set is
/// declared here for Catalog's own contracts — item channel applicability and the
/// order-validation channel. A new channel is a spec change in both modules, never
/// a configuration entry.
/// </summary>
public enum CatalogChannel
{
    DineIn = 0,
    Takeaway = 1,
    WhatsAppOrdering = 2,
    Delivery = 3
}

/// <summary>One component of a deal (bundle) product (owner directive
/// 2026-12-15, superseding the no-deals ruling): the component product and
/// how many of it the deal contains. ComponentName is the component's
/// CURRENT name on merchant reads. Components are distinct standard
/// products of the same store — never deals themselves (no nesting).</summary>
public sealed record CatalogDealComponentDto(Guid ComponentProductId, string ComponentName, int Quantity);

/// <summary>One component as written on a deal create/full-replace: the
/// component product and its quantity (1..20 per component, at least 2
/// items in total across the deal). List order is the display order.</summary>
public sealed record CatalogDealComponentRequest(Guid ComponentProductId, int Quantity);

/// <summary>One deal component as shown to customers/staff and frozen onto
/// a validated order line: name + quantity only, no ids, no price — the
/// deal's own price is the only price a deal carries.</summary>
public sealed record CatalogDealComponentSnapshotDto(string Name, int Quantity);

/// <summary>
/// A reusable food or drink definition (spec §7.1): identity is independent of any
/// menu placement — the same product appears on many menus and in many sections
/// without duplication. English name is required; the description
/// are optional Unicode. ImageUrl is a URL reference only (D-076 decision 8: the
/// platform has no file storage; uploads are deferred, as with Store's logo/cover).
/// BasePrice is the LAST price fallback (D-076 decision 3): a product may carry no
/// base price when every placement prices it. There is no SKU, no barcode and no
/// internal reference — none is mandatory in a food-service catalog.
/// </summary>
public sealed record CatalogProductDto(Guid Id, Guid TenantId, Guid StoreId, string Name, string? Description, string? ImageUrl, decimal? BasePrice, string Currency,
    bool IsActive, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc, Guid ConcurrencyStamp,
    // B-24 (D-128): the product's kitchen preparation notes — a staff/kitchen
    // fact, appended so existing constructions are untouched. It is projected
    // to staff surfaces only, never to the public menu or a customer receipt.
    string? PrepNotes = null,
    // Owner list summary (2026-12-14): active sizes/add-on groups so store
    // management can show "3 sizes from Rs X · 2 add-on groups" without a
    // detail fetch per food. Appended optional; 0/null when none/unloaded.
    int VariantCount = 0, decimal? VariantFromPrice = null, int ModifierGroupCount = 0,
    // Product-wise discount (2026-12-15): appended optional. Enabled means
    // Type/Value are both set (validated at write); disabled may still
    // carry a remembered type/value the editor can re-enable.
    bool DiscountEnabled = false, CatalogDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    // Deal/bundle product (2026-12-15), appended optional: IsDeal marks a
    // bundle whose price is this product's own price legs (discount may
    // apply); DealComponents lists what is inside (empty for a standard
    // product; null only on constructions that did not load them).
    bool IsDeal = false,
    IReadOnlyList<CatalogDealComponentDto>? DealComponents = null);

/// <summary>Creates a product in the tenant's store AND places it in
/// SectionId's group on that section's menu, in one save (owner rule
/// 2026-12-16: without a category/group, a food is not created — there is
/// no uncategorised create and no "No group" path; F-01). SectionId is
/// therefore required in effect: omitting it is refused with
/// catalog.validation, and a section outside the caller's store answers
/// catalog.not_found like a missing one. The description is at most
/// 100 characters (owner ruling 2026-12-15). Currency defaults to PKR (the
/// platform's one supported currency today, the Store STR-FR-032 set).</summary>
public sealed record CreateCatalogProductRequest(string Name, string? Description = null,
    string? ImageUrl = null, decimal? BasePrice = null, string? Currency = null,
    // B-24 (D-128): optional kitchen preparation notes (staff/kitchen only).
    string? PrepNotes = null,
    // Product-wise discount (2026-12-15), appended optional: omitted =
    // no discount, exactly the pre-discount create.
    bool DiscountEnabled = false, CatalogDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    // Deal (2026-12-15), appended optional: IsDeal true requires
    // DealComponents in the same request (distinct standard products of
    // this store, 1..20 each, at least 2 items total); a standard product
    // must not carry components. A deal has no sizes/add-on groups.
    bool IsDeal = false,
    IReadOnlyList<CatalogDealComponentRequest>? DealComponents = null,
    // Category/group placement (2026-12-16, F-01), appended optional in
    // shape only so older payloads still bind: the service refuses a
    // create without it. The placement lands on the section's menu with
    // default availability/channels; price stays the product base price.
    Guid? SectionId = null);

/// <summary>Full profile replace (PUT semantics). The active flag is NOT in this
/// record: it flips only through the dedicated activate/deactivate operations
/// (the Store STR-SEC-008 discipline).</summary>
public sealed record UpdateCatalogProductRequest(string Name, string? Description,
    string? ImageUrl, decimal? BasePrice, string? Currency,
    // B-24 (D-128): full replace carries the prep notes too, appended optional.
    string? PrepNotes = null,
    // D-146B: optimistic-concurrency guard for the full replace — the stamp
    // the editor loaded. When supplied and no longer current, the update
    // answers catalog.concurrency_conflict (409) instead of silently
    // reverting another editor's change. Null = legacy caller, no check
    // (the row's EF concurrency token still arbitrates true races).
    Guid? ConcurrencyStamp = null,
    // Product-wise discount (2026-12-15): full replace carries it like
    // every other profile field — an update that omits it turns the
    // discount off and clears type/value.
    bool DiscountEnabled = false, CatalogDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    // Deal (2026-12-15): full replace carries it like the discount — an
    // update that omits it turns a deal back into a standard product and
    // clears its components; turning a standard product into a deal
    // requires the components in this same request and is refused while
    // the product has sizes/add-on groups.
    bool IsDeal = false,
    IReadOnlyList<CatalogDealComponentRequest>? DealComponents = null);

/// <summary>
/// A menu: a collection of items offered to customers (spec §7.3). IsPublished /
/// PublishedVersion / PublishedAtUtc describe the published snapshot the menu
/// currently points at (D-076 decision 5); HasUnpublishedChanges is true when the
/// draft has been edited since that snapshot was taken. IsDefault marks the store's
/// lazily-initialized default draft menu (decision 6). (Publishing lands in
/// Phase 5 of the Catalog build; until then no menu has a snapshot and the
/// publication fields read as never-published.)
/// </summary>
public sealed record CatalogMenuDto(Guid Id, Guid TenantId, Guid StoreId, string Name, string? Description, int DisplayOrder, bool IsDefault, CatalogMenuStatus Status,
    bool IsPublished, int PublishedVersion, DateTime? PublishedAtUtc, bool HasUnpublishedChanges,
    DateTime CreatedAtUtc, DateTime? UpdatedAtUtc, Guid ConcurrencyStamp,
    // D-146B: non-blocking publish warnings (zero-price legs, N-19),
    // populated ONLY on the publish response so the operator sees them;
    // null on every other menu read. The result-level Warnings channel
    // existed but the HTTP mapping dropped it — the DTO now carries it.
    IReadOnlyList<string>? Warnings = null,
    // P5/BE-01 + M-4: populated on a publish response AND on menu-detail /
    // menu-list reads of a published menu when this menu will not be the
    // primary serving menu for every branch context (another published menu
    // wins selection there) — honesty about shadowing, no serving-model
    // change. Null when unpublished and when it serves everywhere it applies.
    string? ServingWarning = null,
    // Phase 4 (D5d, 2026-12-27): when the current draft first diverged from
    // the live snapshot — the honest "unpublished changes since …" stamp.
    // Null when the draft matches what is live, AND null when the age is
    // unknown (the menu already carried unpublished changes before the
    // stamp existed; the age is never invented). On an unpublished menu it
    // is when the draft first gained content / was taken offline, so the
    // owner can see how long the not-yet-live menu has been waiting; null
    // there means untouched or unknown, never "just now".
    DateTime? DraftChangedAtUtc = null);

/// <summary>Creates an additional menu. The description is at most 100
/// characters, like every Catalog description. The merchant never needs this
/// during onboarding — the default menu already exists by the time any Catalog
/// call returns (lazy initialization, D-076 decision 6).</summary>
public sealed record CreateCatalogMenuRequest(string Name, string? Description = null,
    int DisplayOrder = 0);

/// <summary>Full replace of a menu's editable fields. Status, the default flag and
/// the published pointer are NOT in this record — they change only through their
/// dedicated operations.</summary>
public sealed record UpdateCatalogMenuRequest(string Name, string? Description, int DisplayOrder,
    // D-146B: see UpdateCatalogProductRequest.ConcurrencyStamp.
    Guid? ConcurrencyStamp = null);

/// <summary>
/// One section of a menu (D-076 decision 1): the menu's own organization — "Burgers",
/// "Breakfast", "Drinks" — a name, a display order and an
/// active flag, and nothing more. There is no separate product-classification
/// Category system; a product is organized by its section placement on each menu.
/// This is NOT Store's BranchSection (a physical seating label): the two concepts
/// share no data. Deactivating a section excludes it (and its items) from the next
/// published snapshot; sections delete only through the explicit delete operation, which unsections their placements (2026-12-16).
/// </summary>
public sealed record CatalogMenuSectionDto(Guid Id, Guid MenuId, string Name, int DisplayOrder, bool IsActive, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    // D-146B: the row's concurrency stamp, for guarded full-replace updates.
    Guid? ConcurrencyStamp = null,
    // Seasonal window (Ramadan group): shop-local inclusive dates the
    // group shows to customers; null leg = open, both null = always.
    DateOnly? ShowFrom = null, DateOnly? ShowTo = null);

/// <summary>Creates a section on a menu. The name must be free within the menu,
/// among all its sections, active or not.</summary>
public sealed record CreateCatalogMenuSectionRequest(string Name, int DisplayOrder = 0,
    DateOnly? ShowFrom = null, DateOnly? ShowTo = null);

/// <summary>Full replace of a section's editable fields; the active flag flips only
/// through the dedicated operations.</summary>
public sealed record UpdateCatalogMenuSectionRequest(string Name, int DisplayOrder,
    Guid? ConcurrencyStamp = null,
    // Full replace: both null clears the seasonal window (always shows).
    DateOnly? ShowFrom = null, DateOnly? ShowTo = null);

/// <summary>
/// The placement of a product on a menu (spec §7.4): the product reference, the
/// optional section, display order, the placement's own optional price and
/// descriptions, its availability flag and its channel applicability. Placement
/// data never overwrites the shared product identity. PRICE-LEG SEPARATION
/// (review C-2/H-1/H-2): ResolvedPrice is the BASE LEG without a branch
/// context — item price, else product base price (nullable; NO variant
/// minimum, NO mandatory extras folded in). DisplayPrice is the separate
/// composed "from" price: (lowest active variant price when sized, else
/// the base leg) plus the cheapest mandatory modifier choices — the
/// cheapest one unit can actually cost; null when neither leg nor variant
/// prices it. HasVariants / VariantFromPrice (lowest ACTIVE variant price,
/// null when unsized) let the builder label a sized item without guessing
/// from the legs. Export reads the base leg, never DisplayPrice.
/// ProductName/ProductIsActive echo
/// the product so a menu read is one round trip for the Menu Builder and the
/// preview.
/// </summary>
public sealed record CatalogMenuItemDto(Guid Id, Guid MenuId, Guid? SectionId, Guid ProductId,
    string ProductName, bool ProductIsActive,
    int DisplayOrder, decimal? Price, decimal? ResolvedPrice,
    decimal? DisplayPrice, bool HasVariants, decimal? VariantFromPrice, string Currency,
    string? Description, bool IsAvailable,
    bool DineIn, bool Takeaway, bool WhatsAppOrdering, bool Delivery,
    DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    Guid? ConcurrencyStamp = null,
    // Sold out today only (2027-01-02): when IsAvailable is false with
    // an expiry, the food is back by itself at this instant (tomorrow
    // morning, shop timezone) — read-time, no job. Null = sold out
    // until turned back on (or available).
    DateTime? SoldOutUntilUtc = null);

/// <summary>Places a product on a menu. The placement description override is at
/// most 100 characters, like the product description it overrides. The product
/// must belong to the caller's store; the section, when supplied, must belong to
/// the same menu — a foreign id answers exactly like a missing one
/// (catalog.not_found). The same product may appear in several sections of one
/// menu, but never twice in the same section.</summary>
public sealed record CreateCatalogMenuItemRequest(Guid ProductId, Guid? SectionId = null, decimal? Price = null,
    string? Description = null, int DisplayOrder = 0, bool IsAvailable = true,
    bool DineIn = true, bool Takeaway = true, bool WhatsAppOrdering = true, bool Delivery = true);

/// <summary>Full replace of a placement's editable fields. The product is NOT in
/// this record: changing which product a placement sells is remove + add, so a
/// placement's product identity can never be silently repointed.</summary>
public sealed record UpdateCatalogMenuItemRequest(Guid? SectionId, decimal? Price, string? Description,
    int DisplayOrder, bool IsAvailable,
    bool DineIn, bool Takeaway, bool WhatsAppOrdering, bool Delivery,
    Guid? ConcurrencyStamp = null,
    // Sold-out mode (CatalogSoldOutModes): "today" | "until-turned-on";
    // null keeps the legacy meaning (until turned on). Only applies
    // when IsAvailable=false.
    string? SoldOutMode = null);

/// <summary>
/// A menu with its full draft content: the sections, the items (with resolved
/// prices) and the branch assignment (Phase 4). This read IS the merchant preview
/// of the draft (spec §9): what the Menu Builder edits and what a publish would
/// snapshot, before any publication happens.
/// </summary>
public sealed record CatalogMenuDetailDto(CatalogMenuDto Menu, IReadOnlyList<CatalogMenuSectionDto> Sections,
    IReadOnlyList<CatalogMenuItemDto> Items, IReadOnlyList<Guid> BranchIds);

/// <summary>Atomic menu reorder (P4/QA-04): the FULL ordered section ids of
/// the menu plus, per section (SectionId null = the unsectioned group), the
/// FULL ordered item ids placed there. Together they must be an exact
/// permutation of the menu's sections and items — anything else is refused
/// whole, nothing partially reorders. An item listed under a different
/// section than it currently sits in MOVES to that section. One transaction,
/// one draft-version bump, one audit row. ConcurrencyStamp is the menu stamp
/// the editor loaded; validated when supplied (409 on mismatch).</summary>
public sealed record ReorderCatalogMenuRequest(IReadOnlyList<Guid> SectionIds,
    IReadOnlyList<ReorderCatalogMenuSectionItems> ItemsBySection,
    Guid? ConcurrencyStamp = null);

/// <summary>One section's ordered items in a reorder (null SectionId = unsectioned).</summary>
public sealed record ReorderCatalogMenuSectionItems(Guid? SectionId, IReadOnlyList<Guid> ItemIds);

/// <summary>Optional body for menu publish/unpublish/archive (P7/SEC-05):
/// the menu concurrency stamp the caller loaded, validated when supplied.
/// The endpoints also accept ?concurrencyStamp= and an absent/empty body.</summary>
public sealed record CatalogMenuActionRequest(Guid? ConcurrencyStamp = null);

/// <summary>One structured publish-validation problem (P5/BE-05): a stable
/// code, the plain-words message (the same text the failure detail carries),
/// and the product it blames when one product is to blame.</summary>
public sealed record CatalogPublishProblemDto(string Code, string Message, string? ProductName = null,
    // Menu Builder (2026-12-16): record ids so the publish-check dialog can
    // link a problem straight to the food/placement/group to fix. Appended
    // optional; null when no single record is to blame.
    Guid? ProductId = null, Guid? MenuItemId = null, Guid? GroupId = null);

/// <summary>How one entry of the publish change-summary relates the draft
/// to what customers see now (Phase 4 D5d, 2026-12-27). Serialized as its
/// name ("Added" / "Removed" / "Changed") on every surface.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CatalogPublishChangeKind
{
    Added = 1,
    Removed = 2,
    Changed = 3
}

/// <summary>
/// One plain-words entry of the publish change-summary (Phase 4 D5d): a food
/// (or, when IsSection, a group/category) that publishing would add, remove
/// or change for customers, diffed server-side between the composed draft
/// and the live snapshot — the same composition a publish would freeze, so
/// turned-off foods/groups never appear as Added and a food customers see
/// today that the draft no longer composes reads Removed. Name is the
/// owner's own word for it (the draft name, or the live name for a removal);
/// SectionName is its group on the side that has it (null = no group).
/// OldPrice/NewPrice are the customer-facing price legs without a branch
/// context — the discounted display price (lowest size when sized, plus the
/// cheapest must-pick extra choices), exactly the "from" price the public
/// menu shows; OldPriceIsFrom/NewPriceIsFrom say when that leg is a
/// from-price (sizes or must-pick extras) rather than the one price. A null
/// leg means no price resolves on that side (a problem publish would
/// refuse, or a removal of an unpriced legacy item) — never zero invented.
/// Details carries the plain sub-changes of a Changed food (renamed, moved
/// group, sold out / back on sale, size added/removed/repriced, extra-choice
/// group added/removed/changed, deal contents changed, …); null for Added
/// and Removed, whose name + price leg say it all.
/// </summary>
public sealed record CatalogPublishChangeDto(
    CatalogPublishChangeKind Kind, string Name,
    string? SectionName = null, bool IsSection = false, bool IsDeal = false,
    decimal? OldPrice = null, decimal? NewPrice = null,
    bool OldPriceIsFrom = false, bool NewPriceIsFrom = false,
    string Currency = "PKR",
    IReadOnlyList<string>? Details = null);

/// <summary>The pre-publish check (Menu Builder 2026-12-16): the same
/// problems/warnings a publish would answer, plus the plain summary counts
/// for the confirmation dialog. The counts are DRAFT totals, not sellable
/// totals: SectionCount includes turned-off categories, ItemCount every
/// placement, DealCount every distinct placed deal including turned-off
/// ones — label them as draft totals, not as what will go live. Reading
/// it changes nothing — publish stays the explicit operation, and a
/// failed publish keeps the previous live snapshot exactly as before.
/// Phase 4 (D5d, 2026-12-27) adds the change-summary: Changes diffs the
/// composed draft against the live snapshot (added/removed/changed foods
/// and groups with price legs). When there is no usable live snapshot —
/// never published, taken offline, or unreadable — customers see nothing
/// from this menu, so every composed food/group reads Added. The list is
/// bounded (first 100, Added then Changed then Removed, by name within a
/// kind); TotalChangeCount is the exact total, so a truncated list is
/// always stated, never silent. Changes can be empty while
/// HasUnpublishedChanges is true (only the menu's own name/order or another
/// non-customer-facing detail moved) — say "menu details changed", never
/// "nothing changed". DraftChangedAtUtc is the same stamp the menu DTO
/// carries: when the draft first diverged, null = matches live or unknown
/// age (never invented).</summary>
public sealed record CatalogPublishCheckDto(
    IReadOnlyList<CatalogPublishProblemDto> Problems,
    IReadOnlyList<string> Warnings,
    int SectionCount, int ItemCount, int DealCount,
    bool HasUnpublishedChanges, bool IsPublished,
    IReadOnlyList<CatalogPublishChangeDto>? Changes = null,
    int TotalChangeCount = 0,
    DateTime? DraftChangedAtUtc = null);

public sealed record CatalogAuditDto(Guid Id, Guid TenantId, string Operation, string EntityType,
    string EntityId, Guid? ActorId, string? Reason, DateTime OccurredAtUtc);

public sealed record CatalogPage<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

/// <summary>OB-09: one field-level validation failure, additive beside the
/// failure's first-message detail. Field is the JSON (camelCase) name of the
/// caller's own input field ("" for a whole-form failure); Message is the
/// validator's plain words. The endpoint maps these into the canonical
/// problem's "errors" extension; existing clients reading only
/// errorCode/detail are unaffected.</summary>
public sealed record CatalogFieldError(string Field, string Message);

public sealed record CatalogFailure(string Code, string Message, int HttpStatus,
    // A-08 (D-132): the ids a whole-batch failure blames — the offending
    // item/product/branch ids ONLY (foreign ids are indistinguishable from
    // missing ones and are reported identically, so nothing cross-tenant
    // can leak). The endpoint maps them into the problem's extension data.
    // Null for every failure that blames no specific ids.
    IReadOnlyList<Guid>? OffendingIds = null,
    // P5/BE-05: structured publish problems, mapped by the endpoint into the
    // problem's "problems" extension. Null for every other failure; the
    // Message/detail shape is unchanged for existing consumers.
    IReadOnlyList<CatalogPublishProblemDto>? Problems = null,
    // OB-09: every field-level validation failure; Message stays the
    // first error. Null for non-validation failures.
    IReadOnlyList<CatalogFieldError>? FieldErrors = null);

public sealed class CatalogResult<T>
{
    private CatalogResult(T? value, CatalogFailure? failure, IReadOnlyList<string>? warnings = null)
    {
        Value = value;
        Failure = failure;
        Warnings = warnings ?? Array.Empty<string>();
    }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public CatalogFailure? Failure { get; }

    /// <summary>Non-blocking advisories carried by a successful result (today:
    /// publish's zero-price warnings, N-19). A warning never changes success —
    /// it surfaces a state the operator should confirm, not a state the gate
    /// forbids. Empty for every operation that raises none.</summary>
    public IReadOnlyList<string> Warnings { get; }
    public static CatalogResult<T> Success(T value) => new(value, null);
    public static CatalogResult<T> Success(T value, IReadOnlyList<string> warnings) => new(value, null, warnings);
    public static CatalogResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new CatalogFailure(code, message, httpStatus));

    /// <summary>OB-09: a validation failure carrying every field error;
    /// message stays the first error (first-error compatibility).</summary>
    public static CatalogResult<T> Fail(string code, string message, int httpStatus,
        IReadOnlyList<CatalogFieldError> fieldErrors)
        => new(default, new CatalogFailure(code, message, httpStatus, FieldErrors: fieldErrors));

    /// <summary>A failure that names the offending ids (A-08 whole-batch
    /// validation, D-132): ids only, carried on the failure and mapped by
    /// the endpoint into the problem's extension data.</summary>
    public static CatalogResult<T> Fail(string code, string message, int httpStatus, IReadOnlyList<Guid> offendingIds)
        => new(default, new CatalogFailure(code, message, httpStatus, offendingIds));

    /// <summary>A publish-validation failure carrying its structured problems
    /// (P5/BE-05) alongside the unchanged human-readable message.</summary>
    public static CatalogResult<T> FailWithProblems(string code, string message, int httpStatus,
        IReadOnlyList<CatalogPublishProblemDto> problems)
        => new(default, new CatalogFailure(code, message, httpStatus, Problems: problems));
}

/// <summary>Media lifecycle: catalog's stored-media references
/// (product/deal pictures) with plain where-used labels, for the
/// host photo library and delete guard. Trusted server callers only;
/// tenant id from the resolved tenant context.</summary>
public interface ICatalogMediaReferences
{
    Task<IReadOnlyList<CatalogMediaReference>> ListCatalogMediaReferencesAsync(
        Guid tenantId, CancellationToken ct = default);

    /// <summary>Media lifecycle Phase A: resolves a SAVED product/
    /// deal's name for the media display name, verifying the entity
    /// belongs to this tenant and matches the claimed kind
    /// ("product" = not a deal, "deal" = a deal). Null when the
    /// entity does not exist, belongs to another tenant, or the
    /// kind does not match — the host then treats the upload as a
    /// draft label only and never trusts a client-supplied entity
    /// name. Trusted server callers only. Default null for test
    /// doubles.</summary>
    Task<string?> ResolveMediaEntityNameAsync(
        Guid tenantId, string entityKind, Guid entityId,
        CancellationToken ct = default)
        => Task.FromResult<string?>(null);
}

/// <summary>One catalog media reference: exact URL + where-used label.</summary>
public sealed record CatalogMediaReference(string MediaUrl, string UsedWhere);

/// <summary>
/// Tenant-facing Catalog operations (spec §12). Tenant identity is derived from
/// trusted context, never from the request: every method acts on the catalog of
/// the caller's own store — the exactly-one store the tenant owns (D-048). Every
/// operation first ensures the store's default draft menu exists (lazy
/// initialization, D-076 decision 6) where a menu surface is involved.
/// </summary>
public interface ICatalogService
{
    // Products -------------------------------------------------------------

    Task<CatalogResult<CatalogProductDto>> CreateProductAsync(CreateCatalogProductRequest request, CancellationToken ct = default);
    /// <summary>Paged products; optional selling filter (isActive) and sort
    /// (name | priceAsc | priceDesc; unknown values fall back to name).</summary>
    Task<CatalogResult<CatalogPage<CatalogProductDto>>> ListProductsAsync(int page, int pageSize, string? search,
        bool? isActive = null, string? sort = null, bool? isDeal = null, CancellationToken ct = default);
    Task<CatalogResult<CatalogProductDto>> GetProductAsync(Guid productId, CancellationToken ct = default);
    Task<CatalogResult<CatalogProductDto>> UpdateProductAsync(Guid productId, UpdateCatalogProductRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogProductDto>> DeactivateProductAsync(Guid productId, CancellationToken ct = default);
    Task<CatalogResult<CatalogProductDto>> ActivateProductAsync(Guid productId, CancellationToken ct = default);

    /// <summary>Copies a product (B-23, D-128; reusable groups 2026-12-16):
    /// profile, prep notes, variants and menu placements (with their branch
    /// overrides) under a new identity, name suffixed " (Copy)". Add-on
    /// groups are SHARED, not deep-copied: the copy is assigned the same
    /// store-level groups, so editing a group later changes both foods —
    /// exactly the reusable-group rule. The copy starts INACTIVE so nothing
    /// goes live accidentally.</summary>
    Task<CatalogResult<CatalogProductDetailDto>> CopyProductAsync(Guid productId, CancellationToken ct = default);

    /// <summary>Permanently deletes a product (B-25(a), D-128; owner
    /// reversal 2026-12-16): allowed even when the product has been
    /// ordered — order lines snapshot name/variant/modifiers/prices as
    /// sold and hold no FK to Catalog, so history is untouched. The one
    /// refusal is a product inside a deal: catalog.product_in_deal
    /// (409), naming the blocking deal(s) in the message and carrying
    /// their ids as offending ids; delete/update the deal first. The
    /// product's placements (with branch overrides), variants and own
    /// deal composition are removed with it in one save; add-on groups
    /// used only by this product are removed, groups shared with other
    /// foods survive (only this product's assignment goes). Published
    /// snapshot rows are kept as history, but the live reads check
    /// product existence, so the deleted food stops selling from the
    /// live menu immediately without a republish. A repeat delete
    /// answers catalog.not_found (404).</summary>
    Task<CatalogResult<bool>> DeleteProductAsync(Guid productId, CancellationToken ct = default);

    // Menus ----------------------------------------------------------------

    /// <summary>The store's default draft menu, created lazily and idempotently on
    /// first use (D-076 decision 6): the merchant never performs a Create-Menu step
    /// during onboarding.</summary>
    Task<CatalogResult<CatalogMenuDto>> GetDefaultMenuAsync(CancellationToken ct = default);
    /// <summary>Lists the store's menus; the optional search (B-25(b), D-128)
    /// matches the products/orders pattern — a case-insensitive contains over
    /// the menu name.</summary>
    Task<CatalogResult<CatalogPage<CatalogMenuDto>>> ListMenusAsync(int page, int pageSize, string? search = null, CancellationToken ct = default);

    /// <summary>Deep-copies a menu (B-23, D-128): sections, items and the
    /// branch assignment under a new identity, name suffixed " (Copy)". The
    /// copy is an unpublished DRAFT (never the store's default, no published
    /// pointer) even when the source is live — publishing stays the explicit
    /// publish operation.</summary>
    Task<CatalogResult<CatalogMenuDetailDto>> CopyMenuAsync(Guid menuId, CancellationToken ct = default);
    Task<CatalogResult<CatalogMenuDto>> CreateMenuAsync(CreateCatalogMenuRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogMenuDetailDto>> GetMenuAsync(Guid menuId, CancellationToken ct = default);
    Task<CatalogResult<CatalogMenuDto>> UpdateMenuAsync(Guid menuId, UpdateCatalogMenuRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogMenuDto>> ArchiveMenuAsync(Guid menuId, Guid? concurrencyStamp = null, CancellationToken ct = default);

    /// <summary>Publishes the menu's draft (CAT-12): validates the composed menu,
    /// then ATOMICALLY writes the immutable snapshot and flips the menu's
    /// published pointer. No auto-publish ever happens on edit — this explicit
    /// operation is the only way draft content reaches customers.</summary>
    Task<CatalogResult<CatalogMenuDto>> PublishMenuAsync(Guid menuId, Guid? concurrencyStamp = null, CancellationToken ct = default);

    /// <summary>Single-menu facade read (Phase 2): every non-archived
    /// legacy menu merged into one groups+foods list — see
    /// CatalogMergedMenuDto. Read-only; creates nothing (the default
    /// menu lazy-init stays on its own surface).</summary>
    Task<CatalogResult<CatalogMergedMenuDto>> GetMergedMenuAsync(CancellationToken ct = default);

    /// <summary>Publish-all-serving (Phase 2): validates every serving
    /// menu (default + already-published) first, then publishes them
    /// in one transaction — all live or none changed. A validation
    /// failure on any serving menu refuses the whole operation with
    /// that menu's problems; no menu is half-published.</summary>
    Task<CatalogResult<CatalogPublishAllResultDto>> PublishAllServingAsync(CancellationToken ct = default);

    /// <summary>Takes a published menu offline (D-146B): clears the published
    /// pointer so customers stop seeing it, WITHOUT archiving or touching the
    /// draft. The snapshot rows and the monotonic PublishedVersion are kept
    /// (history; the next publish continues the version sequence), and
    /// re-publishing is the ordinary publish operation. Idempotent: an
    /// already-unpublished menu answers success unchanged. This is the exit
    /// the publish gate otherwise lacks — a menu whose last sellable item is
    /// removed cannot re-publish, so without unpublish its stale snapshot
    /// stayed live forever.</summary>
    Task<CatalogResult<CatalogMenuDto>> UnpublishMenuAsync(Guid menuId, Guid? concurrencyStamp = null, CancellationToken ct = default);

    /// <summary>The menus placing one product (D-146B) — the read a product
    /// editor needs to republish exactly the live menus its edit touched,
    /// instead of guessing from the full menu list. A foreign/missing
    /// product answers catalog.not_found like every product read.</summary>
    Task<CatalogResult<IReadOnlyList<CatalogMenuDto>>> ListMenusContainingProductAsync(Guid productId, CancellationToken ct = default);

    // Sections -------------------------------------------------------------

    Task<CatalogResult<CatalogMenuSectionDto>> CreateSectionAsync(Guid menuId, CreateCatalogMenuSectionRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogMenuSectionDto>> UpdateSectionAsync(Guid menuId, Guid sectionId, UpdateCatalogMenuSectionRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogMenuSectionDto>> DeactivateSectionAsync(Guid menuId, Guid sectionId, CancellationToken ct = default);
    Task<CatalogResult<CatalogMenuSectionDto>> ActivateSectionAsync(Guid menuId, Guid sectionId, CancellationToken ct = default);
    /// <summary>Deletes a category (Menu Builder 2026-12-16): its placements
    /// become unsectioned and the foods themselves are kept. Refused when a
    /// placement would duplicate an existing unsectioned placement of the
    /// same food on this menu (move/remove that one first).</summary>
    Task<CatalogResult<bool>> DeleteSectionAsync(Guid menuId, Guid sectionId, CancellationToken ct = default);
    /// <summary>Duplicates a category (Menu Builder 2026-12-16): placements
    /// and their branch overrides are copied into the new category, name
    /// suffixed " (Copy)", active state preserved.</summary>
    Task<CatalogResult<CatalogMenuSectionDto>> CopySectionAsync(Guid menuId, Guid sectionId, CancellationToken ct = default);
    /// <summary>The pre-publish check: problems (linked to records),
    /// warnings and summary counts, with no state change.</summary>
    Task<CatalogResult<CatalogPublishCheckDto>> GetPublishCheckAsync(Guid menuId, CancellationToken ct = default);
    /// <summary>Every branch override on the menu in one read (Branch
    /// Pricing screen — kills the per-item N+1).</summary>
    Task<CatalogResult<IReadOnlyList<CatalogBranchItemOverrideDto>>> ListMenuBranchOverridesAsync(Guid menuId, CancellationToken ct = default);

    // Menu items -----------------------------------------------------------

    Task<CatalogResult<CatalogMenuItemDto>> AddMenuItemAsync(Guid menuId, CreateCatalogMenuItemRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogMenuItemDto>> UpdateMenuItemAsync(Guid menuId, Guid itemId, UpdateCatalogMenuItemRequest request, CancellationToken ct = default);
    Task<CatalogResult<bool>> RemoveMenuItemAsync(Guid menuId, Guid itemId, CancellationToken ct = default);

    /// <summary>Atomically reorders a menu's sections and items (P4/QA-04) —
    /// see <see cref="ReorderCatalogMenuRequest"/>. Answers the full menu detail.</summary>
    Task<CatalogResult<CatalogMenuDetailDto>> ReorderMenuAsync(Guid menuId, ReorderCatalogMenuRequest request, CancellationToken ct = default);

    // Variants (Phase 3) -----------------------------------------------------

    Task<CatalogResult<CatalogProductDetailDto>> GetProductDetailAsync(Guid productId, CancellationToken ct = default);
    Task<CatalogResult<CatalogProductVariantDto>> CreateVariantAsync(Guid productId, CreateCatalogVariantRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogProductVariantDto>> UpdateVariantAsync(Guid productId, Guid variantId, UpdateCatalogVariantRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogProductVariantDto>> DeactivateVariantAsync(Guid productId, Guid variantId, CancellationToken ct = default);
    Task<CatalogResult<CatalogProductVariantDto>> ActivateVariantAsync(Guid productId, Guid variantId, CancellationToken ct = default);
    /// <summary>Hard-deletes a variant. Order history is unaffected: order
    /// lines snapshot the variant name/price as sold and hold no FK here.</summary>
    Task<CatalogResult<bool>> DeleteVariantAsync(Guid productId, Guid variantId, CancellationToken ct = default);

    // Modifier groups and modifiers (Phase 3) --------------------------------

    Task<CatalogResult<CatalogModifierGroupDto>> CreateModifierGroupAsync(Guid productId, CreateCatalogModifierGroupRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierGroupDto>> UpdateModifierGroupAsync(Guid productId, Guid groupId, UpdateCatalogModifierGroupRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierGroupDto>> DeactivateModifierGroupAsync(Guid productId, Guid groupId, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierGroupDto>> ActivateModifierGroupAsync(Guid productId, Guid groupId, CancellationToken ct = default);
    /// <summary>Removes a group FROM THIS PRODUCT ONLY (reusable groups
    /// 2026-12-16): the group, its choices and its assignments to other
    /// foods survive. Deleting the group itself is the store-level
    /// DeleteStoreModifierGroupAsync.</summary>
    Task<CatalogResult<bool>> DeleteModifierGroupAsync(Guid productId, Guid groupId, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierDto>> CreateModifierAsync(Guid productId, Guid groupId, CreateCatalogModifierRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierDto>> UpdateModifierAsync(Guid productId, Guid groupId, Guid modifierId, UpdateCatalogModifierRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierDto>> DeactivateModifierAsync(Guid productId, Guid groupId, Guid modifierId, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierDto>> ActivateModifierAsync(Guid productId, Guid groupId, Guid modifierId, CancellationToken ct = default);
    Task<CatalogResult<bool>> DeleteModifierAsync(Guid productId, Guid groupId, Guid modifierId, CancellationToken ct = default);

    // Store-level reusable add-on groups (Menu Builder 2026-12-16) ----------
    // One group, assigned to many foods. Editing a group (or its choices)
    // changes every assigned food and bumps every menu placing one.
    // Assignment can be set from either side: group -> foods, or food ->
    // groups. A group name must be free within the store for a NEW
    // store-level group (legacy per-food duplicates keep working).

    Task<CatalogResult<IReadOnlyList<CatalogModifierGroupDto>>> ListModifierGroupsAsync(
        string? search = null, bool? isActive = null, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierGroupDto>> CreateStoreModifierGroupAsync(
        CreateCatalogModifierGroupRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierGroupDto>> UpdateStoreModifierGroupAsync(
        Guid groupId, UpdateCatalogModifierGroupRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierGroupDto>> DeactivateStoreModifierGroupAsync(Guid groupId, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierGroupDto>> ActivateStoreModifierGroupAsync(Guid groupId, CancellationToken ct = default);
    /// <summary>Deletes the group itself: assignments, choices and branch
    /// choice prices go with it; every affected menu's draft bumps.</summary>
    Task<CatalogResult<bool>> DeleteStoreModifierGroupAsync(Guid groupId, CancellationToken ct = default);
    /// <summary>Duplicates a group with its choices, unassigned, name
    /// suffixed " (Copy)". Branch choice prices are not copied.</summary>
    Task<CatalogResult<CatalogModifierGroupDto>> CopyModifierGroupAsync(Guid groupId, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierDto>> CreateGroupModifierAsync(
        Guid groupId, CreateCatalogModifierRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierDto>> UpdateGroupModifierAsync(
        Guid groupId, Guid modifierId, UpdateCatalogModifierRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierDto>> DeactivateGroupModifierAsync(Guid groupId, Guid modifierId, CancellationToken ct = default);
    Task<CatalogResult<CatalogModifierDto>> ActivateGroupModifierAsync(Guid groupId, Guid modifierId, CancellationToken ct = default);
    Task<CatalogResult<bool>> DeleteGroupModifierAsync(Guid groupId, Guid modifierId, CancellationToken ct = default);
    /// <summary>Sets the foods a group is assigned to (replace-set; deals
    /// refuse add-on groups). Answers the group with its assigned foods.</summary>
    Task<CatalogResult<CatalogModifierGroupDto>> SetModifierGroupProductsAsync(
        Guid groupId, SetCatalogModifierGroupProductsRequest request, CancellationToken ct = default);
    /// <summary>Sets the groups assigned to one food (replace-set, list
    /// order is the display order). Answers the food's groups.</summary>
    Task<CatalogResult<IReadOnlyList<CatalogModifierGroupDto>>> SetProductModifierGroupsAsync(
        Guid productId, SetCatalogProductModifierGroupsRequest request, CancellationToken ct = default);

    // Branch add-on choice prices (Menu Builder 2026-12-16) ------------------
    // One branch may charge a different delta for one choice; clearing it
    // returns the choice to the one store price. Branch-scoped
    // catalog.manage on that branch suffices, like branch item overrides.

    Task<CatalogResult<IReadOnlyList<CatalogBranchModifierOverrideDto>>> ListBranchModifierOverridesAsync(
        Guid branchId, CancellationToken ct = default);
    Task<CatalogResult<CatalogBranchModifierOverrideDto>> SetBranchModifierPriceAsync(
        Guid branchId, Guid modifierId, SetCatalogBranchModifierPriceRequest request, CancellationToken ct = default);
    Task<CatalogResult<bool>> ClearBranchModifierPriceAsync(
        Guid branchId, Guid modifierId, Guid? concurrencyStamp = null, CancellationToken ct = default);

    // Branch size prices (Q-09, 2026-12-17) ----------------------------------
    // One branch may charge a different absolute price for one size;
    // clearing it returns the size to the one store price. Branch-scoped
    // catalog.manage on that branch suffices, like branch choice prices.

    Task<CatalogResult<IReadOnlyList<CatalogBranchVariantOverrideDto>>> ListBranchVariantOverridesAsync(
        Guid branchId, CancellationToken ct = default);
    Task<CatalogResult<CatalogBranchVariantOverrideDto>> SetBranchVariantPriceAsync(
        Guid branchId, Guid variantId, SetCatalogBranchVariantPriceRequest request, CancellationToken ct = default);
    Task<CatalogResult<bool>> ClearBranchVariantPriceAsync(
        Guid branchId, Guid variantId, Guid? concurrencyStamp = null, CancellationToken ct = default);

    // Branch assignment (Phase 4) ----------------------------------------------

    Task<CatalogResult<CatalogMenuDto>> SetMenuBranchesAsync(Guid menuId, SetCatalogMenuBranchesRequest request, CancellationToken ct = default);

    // Bulk edits (A-08, D-132) ----------------------------------------------

    /// <summary>Sets one availability leg on up to 200 placements of one
    /// menu in ONE transaction (catalog.manage, fresh re-check): drafts
    /// only, all-or-nothing — see <see cref="BulkAvailabilityRequest"/>.</summary>
    Task<CatalogResult<BulkOperationResultDto>> BulkSetAvailabilityAsync(BulkAvailabilityRequest request, CancellationToken ct = default);

    /// <summary>Adjusts one price leg on up to 200 placements of one menu
    /// in ONE transaction (catalog.manage, fresh re-check): drafts only,
    /// all-or-nothing — see <see cref="BulkPriceRequest"/>.</summary>
    Task<CatalogResult<BulkOperationResultDto>> BulkAdjustPricesAsync(BulkPriceRequest request, CancellationToken ct = default);

    /// <summary>Prices smart batch (2027-01-02): copy / bulk / reset /
    /// restore one branch's differences from this menu in ONE transaction
    /// (catalog.manage, fresh re-check, branch-scoped manage on the target
    /// — and on the copy source — suffices; the plan's digital-menu
    /// entitlement fails closed like every catalog write). Idempotent by
    /// the request key; the answer carries the full difference state
    /// before and after so Undo is Restore(Previous) exactly — see
    /// <see cref="BranchDifferencesBatchRequest"/>.</summary>
    Task<CatalogResult<BranchDifferencesBatchResultDto>> ApplyBranchDifferencesBatchAsync(
        Guid menuId, BranchDifferencesBatchRequest request, CancellationToken ct = default);

    // Branch item overrides (Phase 3) -----------------------------------------

    Task<CatalogResult<IReadOnlyList<CatalogBranchItemOverrideDto>>> ListBranchOverridesAsync(Guid menuId, Guid itemId, CancellationToken ct = default);
    Task<CatalogResult<CatalogBranchItemOverrideDto>> SetBranchOverrideAsync(Guid menuId, Guid itemId, Guid branchId, SetCatalogBranchOverrideRequest request, CancellationToken ct = default);
    Task<CatalogResult<bool>> ClearBranchOverrideAsync(Guid menuId, Guid itemId, Guid branchId, Guid? concurrencyStamp = null, CancellationToken ct = default);

    // Staff published menu (B7, 2026-12-11) ----------------------------------

    /// <summary>The PUBLISHED menu resolved for one branch (or store-wide
    /// when branchId is null), for staff order-taking: the same primary-menu
    /// selection and branch assignment the order validator prices from, with
    /// branch override price/availability already composed and Guids carried
    /// so lines can reference items/variants/modifiers. Before this read,
    /// staff screens could only load the DRAFT menu detail — unpublished
    /// edits and un-resolved branch prices — so what staff saw was not what
    /// checkout charged. Authorized by any of catalog.view / orders.create /
    /// orders.update (the people who take orders), re-checked in-layer.
    /// No usable published snapshot answers catalog.menu_not_published.</summary>
    Task<CatalogResult<CatalogStaffMenuDto>> GetStaffPublishedMenuAsync(Guid? branchId = null, CancellationToken ct = default);

    // Audit ----------------------------------------------------------------

    Task<CatalogResult<CatalogPage<CatalogAuditDto>>> ListAuditAsync(int page, int pageSize, CancellationToken ct = default);

    // Structured menu activity ("Changes today", 2027-01-02) -----------
    // Scope is server-enforced: tenant catalog.view/manage holders see
    // every branch + shared changes; branch-only catalog holders see
    // their assigned branches + shared changes; everyone else (cashier/
    // waiter/kitchen templates hold no catalog permission) is refused
    // 403. Unseen excludes the caller's own changes.

    Task<CatalogResult<CatalogMenuActivityTodayDto>> GetMenuActivityTodayAsync(CancellationToken ct = default);
    Task<CatalogResult<CatalogMenuActivityPageDto>> ListMenuActivityAsync(
        string? cursor, string? q, string? kind, CancellationToken ct = default);
    Task<CatalogResult<bool>> MarkMenuActivitySeenAsync(CancellationToken ct = default);
}

/// <summary>One modifier on the staff published menu (B7): Guid + delta, as frozen.</summary>
public sealed record CatalogStaffModifierDto(Guid ModifierId, string Name, decimal PriceDelta);

/// <summary>One modifier group on the staff published menu (B7), rules as frozen.</summary>
public sealed record CatalogStaffModifierGroupDto(Guid GroupId, string Name, bool IsRequired, int MinSelections, int MaxSelections,
    IReadOnlyList<CatalogStaffModifierDto> Modifiers);

/// <summary>One size/variant on the staff published menu (B7): absolute price as frozen.
/// Price is the DISCOUNTED variant price when the product discount is on
/// (2026-12-15); OriginalPrice is the frozen undiscounted price (equal to
/// Price when no discount applies).</summary>
public sealed record CatalogStaffVariantDto(Guid VariantId, string Name, decimal Price,
    decimal? OriginalPrice = null);

/// <summary>One item on the staff published menu (B7). PRICE-LEG
/// SEPARATION (review C-2/H-1/H-2): Price is the BASE LEG for the requested
/// branch context (branch override, else item price, else product base
/// price; nullable, NO variant minimum, NO mandatory extras).
/// DisplayPrice is the composed "from" price — (lowest variant price when
/// sized, else the base leg) plus the mandatory-modifier minimum — the
/// cheapest unit checkout can charge; null when no leg/variant prices it.
/// Variant prices themselves are unchanged. IsAvailable is the EFFECTIVE availability
/// for the branch (item leg AND branch leg); channel flags are the item's
/// frozen applicability.</summary>
public sealed record CatalogStaffMenuItemDto(Guid MenuItemId, Guid ProductId, string Name, string? Description, string? ImageUrl,
    decimal? Price, decimal? DisplayPrice, string Currency, bool IsAvailable,
    bool DineIn, bool Takeaway, bool WhatsAppOrdering, bool Delivery,
    IReadOnlyList<CatalogStaffVariantDto> Variants,
    IReadOnlyList<CatalogStaffModifierGroupDto> ModifierGroups,
    // Product-wise discount (2026-12-15), appended optional, same
    // semantics as the public menu: Price/DisplayPrice above are the
    // DISCOUNTED legs (modifier minimum never discounted);
    // OriginalPrice/OriginalDisplayPrice are the undiscounted twins.
    decimal? OriginalPrice = null, decimal? OriginalDisplayPrice = null,
    bool DiscountEnabled = false, CatalogDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    // Deal (2026-12-15), appended optional, same semantics as the public
    // menu: Components is what is inside; SavingsAmount is what the
    // customer saves vs buying the components separately at their
    // publish-frozen payable prices (FQA-016), or null when that cannot
    // be proven (including pre-fix snapshots awaiting republish).
    // A deal whose component was deactivated after publish reads
    // IsAvailable=false (Finished) here, exactly as customers see it.
    bool IsDeal = false,
    IReadOnlyList<CatalogDealComponentSnapshotDto>? Components = null,
    decimal? SavingsAmount = null,
    // Sold out today only (2027-01-02): the expiry still in force for
    // this branch context, or null. IsAvailable already composes it.
    DateTime? SoldOutUntilUtc = null);

/// <summary>One section of the staff published menu (B7); the leading
/// unsectioned group has a null name.</summary>
public sealed record CatalogStaffMenuSectionDto(string? Name, IReadOnlyList<CatalogStaffMenuItemDto> Items);

/// <summary>The staff published menu (B7): which published version staff are
/// looking at, the branch context prices were resolved for, and the sections.</summary>
public sealed record CatalogStaffMenuDto(Guid MenuId, int PublishedVersion, DateTime? PublishedAtUtc,
    Guid? BranchId, IReadOnlyList<CatalogStaffMenuSectionDto> Sections);

/// <summary>The permission names Catalog operations are authorized against. They are
/// the same names the HTTP endpoints require; the service layer re-checks them (the
/// D-030 pattern) so a caller that bypasses the endpoint layer gets nothing for free.</summary>
public static class CatalogPermissionNames
{
    /// <summary>Tenant scope: view the tenant's products, menus and audit history.</summary>
    public const string View = "catalog.view";
    /// <summary>Tenant scope: manage products, menus, prices, variants, modifiers,
    /// publication and import/export (D-076 decision 9: publish and import/export
    /// fold under manage for the MVP).</summary>
    public const string Manage = "catalog.manage";
}

/// <summary>
/// Answers whether a tenant is Active, for the suspended-tenant fail-closed rule
/// (T-3): a non-Active tenant's catalog operations fail with
/// catalog.tenant_suspended. Tenant is the authority for tenant status, so the
/// implementation is provided by Tenant through Integration — the Catalog module
/// never references Tenant's implementation or DbContext, only Tenant.Contracts.
/// The contract is fail-closed by construction: the service treats "not wired"
/// (for an authenticated actor), "tenant unknown" and a throwing checker exactly
/// like "not Active". Mirrors IStoreTenantStatusChecker.
/// </summary>
public interface ICatalogTenantStatusChecker
{
    Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>
/// Checks whether the current user holds a Catalog permission. Access is the
/// authority for permissions, so the implementation is provided by Access through
/// Integration — the Catalog module never references Access. Mirrors
/// IStorePermissionChecker, including the fail-closed contract: no user, no
/// checker answer or no permission all mean false.
/// </summary>
public interface ICatalogPermissionChecker
{
    Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default);

    /// <summary>
    /// Fresh permission check that bypasses the effective-access cache. Use for write
    /// operations so a permission just revoked is not still honored through a remembered copy.
    /// </summary>
    Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default);

    /// <summary>
    /// Checks whether the current user has a platform-level permission. Always answered
    /// against the fixed platform scope rather than the ambient request scope.
    /// Fail closed: no user, or no permission, means false.
    /// </summary>
    Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default);
}

/// <summary>
/// A selectable version of a product (spec §7.5): Small / Regular / Large. Price is
/// ABSOLUTE (D-076 decision 2): selecting the variant replaces the resolved item
/// price entirely. No SKU is carried or required.
/// </summary>
public sealed record CatalogProductVariantDto(Guid Id, Guid ProductId, string Name, decimal Price, int DisplayOrder, bool IsActive, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    Guid? ConcurrencyStamp = null);

/// <summary>Creates a variant on a product. The name must be free within the product.</summary>
public sealed record CreateCatalogVariantRequest(string Name, decimal Price = 0m, int DisplayOrder = 0);

/// <summary>Full replace of a variant's editable fields; the active flag flips only
/// through the dedicated operations.</summary>
public sealed record UpdateCatalogVariantRequest(string Name, decimal Price, int DisplayOrder,
    Guid? ConcurrencyStamp = null);

/// <summary>
/// One choice inside a modifier group (spec §7.6). PriceDelta is ADDED to the line
/// when the modifier is selected (≥ 0) — additive, unlike variant pricing.
/// </summary>
public sealed record CatalogModifierDto(Guid Id, Guid GroupId, string Name, decimal PriceDelta, int DisplayOrder, bool IsActive, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    Guid? ConcurrencyStamp = null);

/// <summary>Creates a modifier in a group. The name must be free within the group.</summary>
public sealed record CreateCatalogModifierRequest(string Name, decimal PriceDelta = 0m, int DisplayOrder = 0);

/// <summary>Full replace of a modifier's editable fields.</summary>
public sealed record UpdateCatalogModifierRequest(string Name, decimal PriceDelta, int DisplayOrder,
    Guid? ConcurrencyStamp = null);

/// <summary>
/// A set of related customer choices on a product (spec §7.6), with its modifiers.
/// The selection rules are enforced server-side at configuration time and again
/// against every order line by the order-validation contract: IsRequired implies
/// MinSelections ≥ 1, and MinSelections ≤ MaxSelections always.
/// </summary>
/// <summary>One food a reusable add-on group is assigned to — the
/// shared-edit impact list ("used by N foods").</summary>
public sealed record CatalogAssignedProductDto(Guid ProductId, string ProductName);

public sealed record CatalogModifierGroupDto(Guid Id, Guid? ProductId, string Name, bool IsRequired, int MinSelections, int MaxSelections, int DisplayOrder, bool IsActive,
    IReadOnlyList<CatalogModifierDto> Modifiers, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    Guid? ConcurrencyStamp = null,
    // Reusable groups (2026-12-16): ProductId above is now only the ORIGIN
    // food the group was first created on (null for a store-level group);
    // AssignedProducts is the truth about which foods use it. The service
    // always populates it (empty = assigned nowhere); null only on
    // constructions that did not load assignments.
    IReadOnlyList<CatalogAssignedProductDto>? AssignedProducts = null);

/// <summary>Creates a modifier group — on a product (per-product endpoint)
/// or store-level (reusable-groups endpoint). Choices may ride the create
/// so a group is built in one call; omitted = a group with no choices yet.</summary>
public sealed record CreateCatalogModifierGroupRequest(string Name, bool IsRequired,
    int MinSelections, int MaxSelections, int DisplayOrder = 0,
    IReadOnlyList<CreateCatalogModifierRequest>? Choices = null);

/// <summary>Replace-set of the foods one group is assigned to.</summary>
public sealed record SetCatalogModifierGroupProductsRequest(IReadOnlyList<Guid> ProductIds);

/// <summary>Replace-set of the groups assigned to one food; list order is
/// the order the groups show on that food.</summary>
public sealed record SetCatalogProductModifierGroupsRequest(IReadOnlyList<Guid> GroupIds);

/// <summary>One branch's different price for one add-on choice
/// (2026-12-16): PriceDelta replaces the choice's store delta at that
/// branch only. GroupId rides along so the Branch Pricing screen can
/// group choices without a second read.</summary>
public sealed record CatalogBranchModifierOverrideDto(Guid Id, Guid ModifierId, Guid GroupId,
    Guid BranchId, decimal PriceDelta, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    Guid? ConcurrencyStamp = null);

/// <summary>Sets (creates or replaces) one branch's price for one choice.</summary>
public sealed record SetCatalogBranchModifierPriceRequest(decimal PriceDelta,
    Guid? ConcurrencyStamp = null);

/// <summary>One branch's different price for one size (Q-09): Price
/// replaces the size's store price at that branch only. ProductId rides
/// along so the Branch Pricing screen can group sizes under their food
/// without a second read.</summary>
public sealed record CatalogBranchVariantOverrideDto(Guid Id, Guid VariantId, Guid ProductId,
    Guid BranchId, decimal Price, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    Guid? ConcurrencyStamp = null);

/// <summary>Sets (creates or replaces) one branch's price for one size.</summary>
public sealed record SetCatalogBranchVariantPriceRequest(decimal Price,
    Guid? ConcurrencyStamp = null);

/// <summary>Full replace of a modifier group's editable fields (its modifiers are
/// managed through their own operations).</summary>
public sealed record UpdateCatalogModifierGroupRequest(string Name, bool IsRequired,
    int MinSelections, int MaxSelections, int DisplayOrder,
    Guid? ConcurrencyStamp = null);

/// <summary>A product with its full sellable configuration: variants and modifier
/// groups (with their modifiers) — the Menu Builder's product editor read.</summary>
public sealed record CatalogProductDetailDto(CatalogProductDto Product,
    IReadOnlyList<CatalogProductVariantDto> Variants, IReadOnlyList<CatalogModifierGroupDto> ModifierGroups);

/// <summary>
/// A branch's override of one menu item (spec §8): the branch-specific price
/// (null = no price override — never "unavailable") and the branch-specific
/// availability leg, kept as separate concepts (D-076 decisions 3 and 4).
/// </summary>
public sealed record CatalogBranchItemOverrideDto(Guid Id, Guid MenuItemId, Guid BranchId,
    decimal? Price, bool IsAvailable, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    // P7/SEC-05: the row's concurrency stamp, for guarded replace/clear.
    Guid? ConcurrencyStamp = null,
    // Sold out today only at this branch (2027-01-02): expiry instant
    // when IsAvailable=false in "today" mode; null otherwise.
    DateTime? SoldOutUntilUtc = null);

/// <summary>Sets (creates or replaces) a branch's override for one menu item.</summary>
public sealed record SetCatalogBranchOverrideRequest(decimal? Price, bool IsAvailable = true,
    // P7/SEC-05: stamp of the override being replaced; validated when supplied.
    Guid? ConcurrencyStamp = null,
    // Sold-out mode (CatalogSoldOutModes), branch leg: "today" |
    // "until-turned-on"; null = until turned on. Only when
    // IsAvailable=false.
    string? SoldOutMode = null);

// ---------------------------------------------------------------------------
// Bulk menu edits (A-08, D-132 — PRD §3)
// ---------------------------------------------------------------------------

/// <summary>Which availability leg a bulk availability edit writes (A-08,
/// D-132). The four channel members name the placement's channel
/// APPLICABILITY booleans (D-076 decision 4): there is no per-channel
/// availability flag separate from applicability — flipping a channel
/// member changes whether the item is offered on that channel at all,
/// and the naming must never suggest anything softer.</summary>
public enum BulkAvailabilityTarget
{
    /// <summary>The placement's own availability leg (sold out today).</summary>
    Overall,
    /// <summary>Channel applicability: offered for dine-in.</summary>
    DineIn,
    /// <summary>Channel applicability: offered for takeaway.</summary>
    Takeaway,
    /// <summary>Channel applicability: offered for WhatsApp ordering.</summary>
    WhatsAppOrdering,
    /// <summary>Channel applicability: offered for delivery.</summary>
    Delivery,
    /// <summary>One branch's override availability leg (upsert).</summary>
    BranchOverride
}

/// <summary>Which of the three existing price legs (D-076 decision 3:
/// branch override &gt; menu-item price &gt; product base price) a bulk
/// price adjustment writes (A-08, D-132). Variant and modifier prices are
/// NOT bulk targets — they carry their own editors.</summary>
public enum BulkPriceTarget
{
    /// <summary>The placements' own prices, on the one named menu.</summary>
    MenuItemPrice,
    /// <summary>The DISTINCT products behind the named placements: their
    /// shared base prices — this reprices every menu placing them (the
    /// result's Changes make that cross-menu effect visible).</summary>
    ProductBasePrice,
    /// <summary>One branch's override prices (upsert).</summary>
    BranchOverridePrice
}

/// <summary>How a bulk price adjustment computes each new price (A-08,
/// D-132).</summary>
public enum BulkPriceMode
{
    /// <summary>new = old + Value (Value may be negative).</summary>
    FixedDelta,
    /// <summary>new = old × (1 + Value/100), Value in (−100, +1000];
    /// the computed result rounds to 2 dp (MidpointRounding.AwayFromZero)
    /// and must then pass the D-100 money standard.</summary>
    PercentDelta,
    /// <summary>new = Value for every item — the only mode allowed on a
    /// currently-null price leg (it CREATES that leg's price).</summary>
    SetFixed
}

/// <summary>
/// One bulk availability edit over placements of ONE menu (A-08, D-132).
/// Batches are all-or-nothing: at most 200 item ids (duplicates are
/// de-duplicated before counting; an empty list is catalog.validation);
/// any id that does not resolve inside the caller's store/menu fails the
/// WHOLE request with the single catalog.not_found, the offending ids
/// named in the problem's extension data (ids only). BranchId is required
/// iff Target is BranchOverride and forbidden otherwise. Drafts only —
/// nothing reaches customers until the next explicit publish (D-076
/// decision 5). Product activation (CatalogProduct.IsActive) is NOT a
/// target: it is store-wide and already has an idempotent single
/// operation.
/// </summary>
public sealed record BulkAvailabilityRequest(Guid MenuId, IReadOnlyList<Guid> MenuItemIds,
    BulkAvailabilityTarget Target, bool IsAvailable, Guid? BranchId = null,
    // Sold-out mode (CatalogSoldOutModes) for Overall/BranchOverride
    // targets turning sold out on; ignored for channel legs.
    string? SoldOutMode = null);

/// <summary>One bulk price adjustment over placements of ONE menu (A-08,
/// D-132); the same all-or-nothing batch discipline as
/// <see cref="BulkAvailabilityRequest"/>. BranchId is required iff Target
/// is BranchOverridePrice and forbidden otherwise. A delta mode against a
/// currently-null price leg fails the WHOLE batch at validation, naming
/// the item — a base is never invented, because inventing one would
/// silently change which fallback leg prices the item.</summary>
public sealed record BulkPriceRequest(Guid MenuId, IReadOnlyList<Guid> MenuItemIds,
    BulkPriceTarget Target, BulkPriceMode Mode, decimal Value, Guid? BranchId = null);

/// <summary>One row of a bulk price result's change list (A-08, D-132):
/// the affected row's id (the menu-item id for the MenuItemPrice and
/// BranchOverridePrice targets; the PRODUCT id for ProductBasePrice,
/// whose rows are per affected product), the price before (null when
/// SetFixed created the leg) and after. OtherMenusBumped is meaningful
/// only for ProductBasePrice: how many OTHER menus placing the product
/// had their draft revision bumped by the change — the cross-menu effect
/// of a shared-base-price edit, stated rather than hidden. It is 0 for
/// the other targets.</summary>
public sealed record BulkPriceChangeDto(Guid ItemId, decimal? OldPrice, decimal NewPrice,
    int OtherMenusBumped = 0);

/// <summary>The outcome of a bulk edit (A-08, D-132): Requested counts
/// the de-duplicated selection (for ProductBasePrice, the DISTINCT
/// affected products); Changed rows were actually mutated (and audited,
/// one row each); AlreadyInState rows already held the target state and
/// are no-ops (never failures, never audited). Changes lists the price
/// changes (empty for availability edits and for no-op rows).</summary>
public sealed record BulkOperationResultDto(int Requested, int Changed, int AlreadyInState,
    IReadOnlyList<BulkPriceChangeDto> Changes);

/// <summary>
/// THE price rules (D-076 decisions 2 and 3), as pure functions every Catalog
/// surface composes identically — the admin preview, the published menu and the
/// order validator can never diverge on what an item costs (the BranchHoursEvaluator
/// precedent: one evaluator, many consumers).
/// </summary>
public static class CatalogPricing
{
    /// <summary>Base price resolution: branch override → menu-item price → product
    /// base price; first non-null wins. Null means NOT ORDERABLE — the item has no
    /// price anywhere (order validation answers catalog.price_missing).</summary>
    public static decimal? ResolveBasePrice(decimal? branchOverridePrice, decimal? menuItemPrice, decimal? productBasePrice)
        => branchOverridePrice ?? menuItemPrice ?? productBasePrice;

    /// <summary>Unit price for a line: a selected variant's ABSOLUTE price replaces
    /// the resolved base price entirely; each selected modifier's delta then adds.</summary>
    public static decimal? ComposeUnitPrice(decimal? resolvedBasePrice, decimal? variantPrice,
        IEnumerable<decimal> modifierDeltas)
    {
        var unit = variantPrice ?? resolvedBasePrice;
        if (unit is null) return null;
        foreach (var delta in modifierDeltas) unit += delta;
        return unit;
    }

    /// <summary>
    /// The product-wise discount (2026-12-15) applied to ONE price leg (the
    /// variant price when sized, else the resolved base leg): disabled, a
    /// missing type/value, a non-positive value or an undefined type all
    /// answer the leg unchanged — a malformed frozen discount can never
    /// RAISE a price. Percentage takes that percent off; FixedAmount
    /// subtracts that amount. The result clamps at zero (a fixed discount
    /// may exceed the leg; a 100% discount is free) and rounds to 2 dp
    /// AwayFromZero, the money standard's scale.
    /// </summary>
    public static decimal ApplyDiscount(decimal price, bool discountEnabled,
        CatalogDiscountType? discountType, decimal? discountValue)
    {
        if (!discountEnabled || discountType is null || discountValue is not { } value || value <= 0)
            return price;
        var discounted = discountType.Value switch
        {
            CatalogDiscountType.Percentage => price * (1m - value / 100m),
            CatalogDiscountType.FixedAmount => price - value,
            _ => price
        };
        return decimal.Round(Math.Max(0m, discounted), 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Unit price with the product discount: the discount applies
    /// to the variant-or-base leg BEFORE modifier deltas add — modifiers
    /// are never discounted. Null leg stays null (not orderable).</summary>
    public static decimal? ComposeUnitPrice(decimal? resolvedBasePrice, decimal? variantPrice,
        IEnumerable<decimal> modifierDeltas,
        bool discountEnabled, CatalogDiscountType? discountType, decimal? discountValue)
    {
        var leg = variantPrice ?? resolvedBasePrice;
        if (leg is null) return null;
        var unit = ApplyDiscount(leg.Value, discountEnabled, discountType, discountValue);
        foreach (var delta in modifierDeltas) unit += delta;
        return unit;
    }

    /// <summary>
    /// The DISPLAY price for a public read — and, by its null-ness, the item's
    /// public visibility (D-078, closing review finding F-1). One rule, shared
    /// by every surface: an item is publicly visible iff it has at least one
    /// valid price leg — a resolved base price OR at least one active priced
    /// variant (the same legs publish validation accepts and the order
    /// validator can sell). B6 (2026-12-11): when the item HAS variants, a
    /// variant is REQUIRED at order time and its absolute price replaces the
    /// base leg entirely (ComposeUnitPrice) — so the base leg (branch
    /// override included) is never what a sized item charges, and displaying
    /// it made display price != charged price. The display value for a sized
    /// item is therefore the LOWEST variant price — the "from" price — while
    /// the variant list itself carries every leg's exact price. Only an
    /// unsized item displays its resolved base price. Null means no price
    /// leg at all: the item is not publicly visible and not orderable.
    /// </summary>
    public static decimal? ResolveDisplayPrice(decimal? branchOverridePrice, decimal? menuItemPrice,
        decimal? productBasePrice, IEnumerable<decimal> variantPrices)
    {
        decimal? lowest = null;
        foreach (var price in variantPrices)
            lowest = lowest is null || price < lowest.Value ? price : lowest;
        return lowest ?? ResolveBasePrice(branchOverridePrice, menuItemPrice, productBasePrice);
    }

    /// <summary>
    /// A deal's honest saving (2026-12-15; FQA-016): sum(quantity x
    /// component payable unit price — lower-of-base/cheapest-variant leg
    /// with the component's own discount applied, frozen at publish)
    /// minus the final discounted deal price leg. Null — never an
    /// invented number — when the deal leg is unpriced, any component's
    /// frozen payable price is unknown, or the result is not positive
    /// (a deal that saves nothing claims nothing). Callers must also
    /// suppress the claim for pre-FQA-016 snapshots whose frozen
    /// component prices predate the payable semantics (the published
    /// item's DealComponentPricesPayable marker).
    /// </summary>
    public static decimal? DealSavings(
        IEnumerable<(int Quantity, decimal? UnitPrice)> components, decimal? dealPriceLeg)
    {
        if (dealPriceLeg is not { } leg) return null;
        var separate = 0m;
        foreach (var (quantity, unitPrice) in components)
        {
            if (unitPrice is not { } price || quantity < 1) return null;
            separate += quantity * price;
        }
        var savings = separate - leg;
        return savings > 0 ? savings : null;
    }

    /// <summary>The cheapest mandatory-modifier addition a customer cannot
    /// avoid (P5/BE-03): per group, the sum of the MinSelections cheapest
    /// deltas (clamped to the choices offered — an unsatisfiable group is a
    /// publish problem, not a display-price invention). Optional groups
    /// (MinSelections 0) add nothing.</summary>
    public static decimal MandatoryModifierMinimum(
        IEnumerable<(int MinSelections, IEnumerable<decimal> Deltas)> groups)
    {
        var total = 0m;
        foreach (var (min, deltas) in groups)
        {
            if (min <= 0) continue;
            total += deltas.OrderBy(d => d).Take(min).Sum();
        }
        return total;
    }

    /// <summary>Display price INCLUDING the mandatory-modifier minimum
    /// (P5/BE-03): the cheapest amount a customer can actually be charged
    /// for one unit — lowest variant (or resolved base) plus the cheapest
    /// required choices. Charged pricing (ComposeUnitPrice) is unchanged;
    /// a null base/variant leg stays null however large the deltas are.</summary>
    public static decimal? ResolveDisplayPrice(decimal? branchOverridePrice, decimal? menuItemPrice,
        decimal? productBasePrice, IEnumerable<decimal> variantPrices, decimal mandatoryModifierMinimum)
    {
        var display = ResolveDisplayPrice(branchOverridePrice, menuItemPrice, productBasePrice, variantPrices);
        return display is null ? null : display.Value + mandatoryModifierMinimum;
    }
}

/// <summary>Replaces a menu's branch assignment (CAT-10): the full set of branch
/// ids the menu is assigned to. An EMPTY set means the menu applies to ALL of the
/// store's branches (decision 4) — assignment narrows, never widens.</summary>
public sealed record SetCatalogMenuBranchesRequest(IReadOnlyList<Guid> BranchIds,
    // P7/SEC-05: the menu stamp the editor loaded; validated when supplied.
    Guid? ConcurrencyStamp = null);

/// <summary>The lifecycle of an Excel import session (CAT-13): Staged (uploaded,
/// parsed, awaiting the merchant's review) → Confirmed (applied into a DRAFT
/// menu — never published by import) or Discarded.</summary>
public enum CatalogImportStatus { Staged, Confirmed, Discarded }

/// <summary>How one staged import row will be applied at confirm. Undecided rows
/// take the suggested resolution at confirm: UpdateMatched when the product name
/// already exists in the store, AddNew otherwise. Duplicates are NEVER silently
/// overwritten — UpdateMatched is an explicit, visible resolution.</summary>
public enum CatalogImportRowResolution { Undecided, AddNew, UpdateMatched, Skip }

/// <summary>What one staged import row IS (CTO-02, universal importer
/// 2026-12-17). Product is the original row — a food with its group, sizes
/// and extras spec. The other kinds are the standalone entities a menu file
/// can now carry on their own sheets (or a Type column): a category
/// (section) by itself, a reusable add-on group by itself, one
/// group-to-food assignment, a deal (bundle) naming its components by food
/// name, a product discount, and one branch price/availability override.
/// Every kind stages, reviews and confirms through the same session flow;
/// confirm applies kinds in dependency order (categories, foods, groups,
/// assignments, deals, discounts, branch overrides) inside the one atomic
/// confirm transaction, so a file can define a food and then reference it
/// by name from a later sheet. References are by NAME (the merchant's own
/// words), resolved against this store only — a name that resolves to
/// nothing this store owns refuses the confirm plainly before anything is
/// written, never a silent skip.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CatalogImportEntityKind
{
    Product = 0,
    Category = 1,
    AddOnGroup = 2,
    AddOnAssignment = 3,
    Deal = 4,
    Discount = 5,
    BranchOverride = 6
}

/// <summary>One deal component as an import row names it: the component
/// FOOD'S NAME (resolved in this store at confirm — the food may already
/// exist or be defined by a product row in the same file) and how many of
/// it the deal contains.</summary>
public sealed record CatalogImportDealComponentSpecDto(string ProductName, int Quantity);

/// <summary>The kind-specific legs of a non-product import row (CTO-02),
/// appended optional everywhere it rides: a product row carries null and
/// behaves exactly as before. Only the legs its kind uses are read —
/// Category: DisplayOrder/IsActive (the name rides SectionName/ProductName);
/// AddOnGroup: the spec rides the row's ModifierGroups (one group);
/// AddOnAssignment: GroupName + the row's ProductName (the food);
/// Deal: Components (name/price/group/description ride the row itself);
/// Discount: DiscountEnabled/Type/Value on the row's ProductName food;
/// BranchOverride: BranchCode and/or BranchName + IsAvailable, the price
/// rides the row's Price (null = availability only).</summary>
public sealed record CatalogImportEntityPayloadDto(
    int? DisplayOrder = null,
    bool? IsActive = null,
    string? GroupName = null,
    IReadOnlyList<CatalogImportDealComponentSpecDto>? Components = null,
    bool? DiscountEnabled = null,
    CatalogDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    string? BranchCode = null,
    string? BranchName = null,
    bool? IsAvailable = null);

/// <summary>One extra price column found in a spreadsheet (a "Large" or "Family"
/// column beside the main price): staged as a candidate variant for the row's
/// product, created only when the merchant accepts variants for that row —
/// multiple price columns are ambiguous, so the file's guess is never trusted
/// silently (spec §10.4).</summary>
public sealed record CatalogImportVariantCandidateDto(string ColumnName, decimal? Price);

/// <summary>One staged import row: the normalized product data read from the
/// sheet, the row-level validation error when the row cannot apply as-is, and
/// the merchant's resolution. A price read from a FORMULA cell is flagged
/// (PriceIsFormula) — its cached value is shown for review, never trusted
/// blindly.</summary>
public sealed record CatalogImportRowDto(Guid Id, string SheetName, int RowNumber, string? SectionName,
    string ProductName, string? Description, decimal? Price, bool PriceIsFormula,
    IReadOnlyList<CatalogImportVariantCandidateDto> VariantCandidates,
    CatalogImportRowResolution Resolution, Guid? MatchedProductId, bool AcceptVariants, string? Error,
    // B-22 (D-128): the row's richer product data, appended optional — a row
    // staged before this extension (or by the CSV path, which has no source
    // for them) reads null/empty here and behaves exactly as before.
    string? ImageUrl = null,
    IReadOnlyList<CatalogImportModifierGroupSpecDto>? ModifierGroups = null,
    string? PrepNotes = null,
    // P6/BE-09: non-blocking staging warnings computed from the row itself
    // (duplicate variant candidates / modifier groups / modifiers that
    // confirm will skip and report). Null when the row carries none. These
    // never block confirm — unlike Error, which does.
    IReadOnlyList<string>? Warnings = null,
    // CTO-02: what this row is. Product (the default) reads exactly as
    // before; the other kinds carry their legs in Entity.
    CatalogImportEntityKind EntityKind = CatalogImportEntityKind.Product,
    CatalogImportEntityPayloadDto? Entity = null);

/// <summary>One modifier inside an import row's modifier-group spec (B-22,
/// D-128): the product modifier contract's shape, simplified for the import
/// boundary — a name, the additive price delta and a
/// display order.</summary>
public sealed record CatalogImportModifierSpecDto(string Name, decimal PriceDelta = 0m, int DisplayOrder = 0);

/// <summary>One modifier group inside an import row's spec (B-22, D-128): the
/// product modifier-group contract's shape, simplified — the same selection
/// rules the product CRUD enforces (IsRequired implies MinSelections ≥ 1;
/// MinSelections ≤ MaxSelections), validated at staging so a bad spec is a
/// row error in review, never a silent loss at confirm.</summary>
public sealed record CatalogImportModifierGroupSpecDto(string Name, bool IsRequired,
    int MinSelections, int MaxSelections, int DisplayOrder,
    IReadOnlyList<CatalogImportModifierSpecDto> Modifiers);

/// <summary>An import session: one uploaded workbook, staged for review.</summary>
public sealed record CatalogImportSessionDto(Guid Id, string FileName, CatalogImportStatus Status,
    Guid? TargetMenuId, int RowCount, int AppliedCount, DateTime CreatedAtUtc, DateTime? ConfirmedAtUtc);

/// <summary>A session with its staged rows — the review screen's read.</summary>
public sealed record CatalogImportSessionDetailDto(CatalogImportSessionDto Session,
    IReadOnlyList<CatalogImportRowDto> Rows);

/// <summary>The merchant's edit of one staged row before confirming.</summary>
public sealed record UpdateCatalogImportRowRequest(string? SectionName, string ProductName, string? Description, decimal? Price, CatalogImportRowResolution Resolution, bool AcceptVariants,
    // B-22 (D-128): the richer fields are editable in review too, appended
    // optional — an edit that omits them clears them, exactly like the other
    // full-replace fields above.
    string? ImageUrl = null,
    IReadOnlyList<CatalogImportModifierGroupSpecDto>? ModifierGroups = null,
    string? PrepNotes = null,
    // CTO-02: the row's kind and its kind-specific legs. An edit that
    // OMITS Entity keeps the staged legs (a name/price fix in review must
    // never wipe a deal's components); an edit that supplies it replaces
    // them whole, like every other full-replace field. EntityKind is
    // read-only in review — a row cannot change what it is; delete it and
    // stage the right kind instead.
    CatalogImportEntityKind? EntityKind = null,
    CatalogImportEntityPayloadDto? Entity = null);

/// <summary>One client-mapped import row (D-100): a spreadsheet row the CLIENT
/// parsed and column-mapped — in the future frontend's menu editor mapper —
/// submitted as structured data. The server never receives or parses the file.
/// SheetName carries the source sheet for genuine Excel-origin rows and may be
/// omitted (the row stages under "Sheet1", the CSV convention).</summary>
public sealed record StageCatalogImportRowDto(string? SheetName, string? SectionName, string? ProductName,
    string? Description, decimal? Price, bool PriceIsFormula,
    IReadOnlyList<CatalogImportVariantCandidateDto>? VariantCandidates,
    // B-22 (D-128): the richer product data a mapped Excel menu can carry —
    // an image URL, the product's modifier groups, and its prep notes
    // (B-24's field). All appended optional: a row without them stages,
    // reviews and confirms exactly as it did before this extension.
    string? ImageUrl = null,
    IReadOnlyList<CatalogImportModifierGroupSpecDto>? ModifierGroups = null,
    string? PrepNotes = null,
    // CTO-02: what this row is (default Product — every pre-universal
    // client stages exactly as before) and its kind-specific legs.
    CatalogImportEntityKind EntityKind = CatalogImportEntityKind.Product,
    CatalogImportEntityPayloadDto? Entity = null);

/// <summary>Stages client-mapped rows into an import session (D-100): the same
/// stage → review → confirm flow as a CSV upload, entered with structured rows
/// instead of a file. SourceLabel names the origin for the session list (the
/// client's own file name); when absent the session is labelled
/// "client-import".</summary>
public sealed record StageCatalogImportRowsRequest(string? SourceLabel,
    IReadOnlyList<StageCatalogImportRowDto> Rows,
    // CTO-03 idempotency: the client's own key for THIS send. On the
    // first part it names the whole staged list — re-sending the first
    // part with the same key (a lost response, a retry) answers the
    // session already staged instead of staging a second copy. On an
    // append part it names that part — re-appending with the same key
    // is a no-op answering the session as it stands, so a retried part
    // can never duplicate its rows. Omitted = the pre-CTO-03 behaviour.
    string? PartKey = null);

/// <summary>Confirms an import into a target menu (null = the store's default
/// menu). Imports land in DRAFT only — publishing stays the explicit publish
/// operation. Confirming an already-confirmed session is an idempotent no-op
/// that reports the original outcome.</summary>
/// <summary>MVP-11: OrderedRowIds is the owner's review order; when
/// present it decides the order rows are applied in (within each kind).
/// Absent, rows apply in file order (RowNumber is the global sequence,
/// so sheet order is preserved — never alphabetical by sheet name).</summary>
public sealed record ConfirmCatalogImportRequest(
    Guid? TargetMenuId = null,
    IReadOnlyList<Guid>? OrderedRowIds = null);

/// <summary>What a successful confirm did: rows applied and rows skipped by
/// resolution. Failed is always 0 on a returned result — confirm is atomic
/// (D-078/F-2): a confirm that cannot apply in full fails as a whole
/// (catalog.import_rows_invalid before anything is written, or
/// catalog.import_confirm_failed with a full rollback) and applies nothing,
/// leaving the session staged for a corrected retry.</summary>
public sealed record CatalogImportConfirmResultDto(Guid SessionId, int Applied, int Skipped, int Failed,
    // P6/BE-09: everything confirm skipped or did not apply while still
    // counting the row applied — duplicate/invalid variant candidates,
    // duplicate modifier groups/modifiers, and price changes to EXISTING
    // variants/groups that import deliberately does not overwrite. Plain
    // words, one entry per skip. Null on an idempotent re-confirm (the
    // recorded outcome carries counts only) and when nothing was skipped.
    IReadOnlyList<string>? Details = null);

/// <summary>A generated file (export): content bytes, download name, media type.</summary>
public sealed record CatalogFileDto(byte[] Content, string FileName, string ContentType);

/// <summary>
/// CSV import/export (CAT-13/CAT-14, D-076 decision 10). Import is a staged
/// workflow — upload → inspect → the merchant reviews and edits staged rows
/// → confirm applies them through the Catalog services into a DRAFT menu.
/// Security limits: 1 MB per file, 10,000 staged rows per session; beyond
/// the .csv extension check the file is simply decoded as UTF-8 text (there
/// is no content sniffing — invalid bytes decode as replacement characters);
/// no binary parsing, macros or formulas — every cell is plain text.
/// D-100 adds the structured-rows entry (StageImportRowsAsync): rows a client
/// parsed and column-mapped itself (the future frontend's menu editor mapper)
/// stage into the identical flow — the server never receives the file, and
/// the 10,000-row cap applies there as a request-level rejection.
/// CTO-01 (2026-12-17): a full 10,000-row list is several MB as JSON — far
/// over the host's 1 MB request-body ceiling — so the client sends it in
/// bounded parts: the first part stages the session, later parts append to
/// it (AppendImportRowsAsync). The 10,000-row cap is on the SESSION total
/// across parts, enforced server-side; no single request needs a raised
/// body limit and the spreadsheet itself still never reaches the server.
/// </summary>
public interface ICatalogExcelService
{
    Task<CatalogResult<CatalogImportSessionDetailDto>> StageImportAsync(Stream content, string? fileName, CancellationToken ct = default);
    /// <summary>Stages client-mapped rows (D-100) — the structured-rows entry
    /// to the same import-session flow, with no file parsing on the server.</summary>
    Task<CatalogResult<CatalogImportSessionDetailDto>> StageImportRowsAsync(StageCatalogImportRowsRequest request, CancellationToken ct = default);
    /// <summary>Appends one bounded part of a chunked structured-rows import
    /// (CTO-01) to a still-Staged session. Row numbers continue from the
    /// session's existing rows; the 10,000-row cap applies to the session
    /// total, so parts cannot be used to stage past it. Returns the session
    /// summary only — the client reads the full review list once, after the
    /// last part, instead of receiving it after every part.</summary>
    Task<CatalogResult<CatalogImportSessionDto>> AppendImportRowsAsync(Guid sessionId, StageCatalogImportRowsRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogImportSessionDetailDto>> GetImportSessionAsync(Guid sessionId, CancellationToken ct = default);
    Task<CatalogResult<CatalogImportRowDto>> UpdateImportRowAsync(Guid sessionId, Guid rowId, UpdateCatalogImportRowRequest request, CancellationToken ct = default);
    Task<CatalogResult<CatalogImportConfirmResultDto>> ConfirmImportAsync(Guid sessionId, ConfirmCatalogImportRequest request, CancellationToken ct = default);
    Task<CatalogResult<bool>> DiscardImportAsync(Guid sessionId, CancellationToken ct = default);
    /// <summary>Exports a menu (null = default) as CSV with formula-injection
    /// escaping on every cell.</summary>
    Task<CatalogResult<CatalogFileDto>> ExportMenuCsvAsync(Guid? menuId, CancellationToken ct = default);
}

/// <summary>
/// One variant on the public menu: name, its ABSOLUTE price and
/// currency. No id — the public surface addresses sellable options by their
/// position in the published snapshot (ST-09 discipline: no internal Guids).
/// OrderCode (D-123, B-01) is the opaque public address of this variant within
/// its item, scoped to the published version the menu was read from: a client
/// echoes it back at placement and Catalog resolves it to the variant's Guid
/// server-side. It is positional data from a public menu, not a security token.
/// </summary>
public sealed record CatalogPublicVariantDto(string Name, decimal Price,
    string OrderCode,
    // Product-wise discount (2026-12-15): Price above is the DISCOUNTED
    // variant price; OriginalPrice is the frozen undiscounted price
    // (equal to Price when no discount applies).
    decimal? OriginalPrice = null);

/// <summary>One modifier on the public menu: name and the delta it ADDS when selected.
/// OrderCode is its opaque public address (D-123, B-01) — see
/// <see cref="CatalogPublicVariantDto"/>.</summary>
public sealed record CatalogPublicModifierDto(string Name, decimal PriceDelta,
    string OrderCode);

/// <summary>One modifier group on the public menu, with its selection rules —
/// customers (and the future storefront) render the choice UI from these.</summary>
public sealed record CatalogPublicModifierGroupDto(string Name, bool IsRequired,
    int MinSelections, int MaxSelections, IReadOnlyList<CatalogPublicModifierDto> Modifiers);

/// <summary>
/// One orderable item on the public menu: the product's display identity, the
/// prices FOR THIS READ (branch context applied — decision 3), currency,
/// and the sellable configuration (variants, modifier groups). PRICE-LEG
/// SEPARATION (review C-2/H-1/H-2): Price is the BASE LEG (branch override,
/// else item price, else product base price; nullable — a variant-only item
/// carries null here, NO variant minimum and NO mandatory extras folded
/// in). DisplayPrice is the composed "from" price: (lowest variant price
/// when sized, else the base leg) plus the mandatory-modifier minimum,
/// with every variant's exact price carried in Variants. AVAILABILITY
/// (GloriaFood mission 2026-12-13, superseding the D-076(4) absence rule
/// for this leg only): an item whose published item-level leg is
/// unavailable (sold out) IS projected, with IsAvailable=false, so the
/// storefront can show it greyed instead of the dish vanishing; every
/// other non-orderable state stays absent exactly as before — channel-off
/// (in a channel-filtered read), branch-off (a branch override marking
/// the item not sold at that branch), and no price leg. IsAvailable is
/// therefore the published item leg in this read context (the branch leg
/// has already filtered), reflects the PUBLISHED snapshot only (a draft
/// sold-out toggle reaches customers at the next publish, like every
/// menu edit), and is display truth, never an ordering grant: placement
/// re-validates and refuses a sold-out item fail-closed
/// (catalog.item_unavailable). No
/// product/menu/item Guids — the snapshot's own ordering is the address,
/// made explicit by OrderCode (D-123, B-01): an opaque token encoding the
/// item's position (section, item) within the PUBLISHED VERSION it was read
/// from. The position is taken from the CHANNEL-AGNOSTIC projection of
/// this branch context (D-143): a channel-filtered menu (?channel=…)
/// carries the SAME codes as the unfiltered menu, so a code names the same
/// dish on every channel view and placement resolves it against that one
/// address space. Codes are not stable across republishes — placement
/// re-resolves them against the current published version and a version
/// mismatch is a refusal, never a wrong-item order. A SOLD-OUT item's
/// OrderCode is deliberately NOT an address in that orderable space: it
/// carries an "x" marker ("{version}-x{section}.{item}", position in the
/// channel-agnostic DISPLAY projection) so including sold-out dishes can
/// never shift the codes of orderable items within a published version,
/// and presenting one at placement refuses as an invalid code. It is a
/// stable display identity (list key) for that version, nothing more;
/// its variant/modifier codes derive from it on the same terms.
/// </summary>
public sealed record CatalogPublicMenuItemDto(string Name, string? Description,
    string? ImageUrl, decimal? Price, decimal? DisplayPrice, string Currency,
    IReadOnlyList<CatalogPublicVariantDto> Variants, IReadOnlyList<CatalogPublicModifierGroupDto> ModifierGroups,
    string OrderCode,
    // GloriaFood mission 2026-12-13: appended at the end (the house
    // additive pattern). The resolver always populates it; the default
    // keeps pre-projection constructions reading as orderable, which is
    // what every item those constructions described was.
    bool IsAvailable = true,
    // Product-wise discount (2026-12-15), appended optional: Price and
    // DisplayPrice above are the DISCOUNTED legs (the mandatory-modifier
    // minimum inside DisplayPrice is never discounted);
    // OriginalPrice/OriginalDisplayPrice are their undiscounted twins
    // (equal when no discount applies), and the discount triple says
    // what produced the difference so the storefront can label it.
    decimal? OriginalPrice = null, decimal? OriginalDisplayPrice = null,
    bool DiscountEnabled = false, CatalogDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    // Deal (2026-12-15), appended optional: IsDeal + Components say what
    // is inside the bundle; SavingsAmount = sum(quantity x the
    // component's publish-frozen payable price, FQA-016) minus the final
    // discounted deal price leg, carried only when every component price
    // is known, the snapshot froze payable component prices (not a
    // pre-FQA-016 snapshot awaiting republish), and the saving is positive
    // — otherwise null, never invented. A
    // deal with a component deactivated after publish is Finished:
    // projected with IsAvailable=false (greyed, x-marked display code),
    // never orderable.
    bool IsDeal = false,
    IReadOnlyList<CatalogDealComponentSnapshotDto>? Components = null,
    decimal? SavingsAmount = null,
    // Sold out today only (2027-01-02): back-by-itself instant while
    // IsAvailable=false in today mode; null otherwise.
    DateTime? SoldOutUntilUtc = null);

/// <summary>One section of the public menu with its displayable items
/// (orderable items plus sold-out ones flagged IsAvailable=false). A section
/// with no displayable items in this context does not appear. The leading section
/// carrying the menu's UNSECTIONED items has a null name.</summary>
public sealed record CatalogPublicMenuSectionDto(string? Name, IReadOnlyList<CatalogPublicMenuItemDto> Items);

/// <summary>
/// The published menu a customer sees (CAT-09): the store's display name, the
/// branch context the prices were resolved for (null = store-wide read), the
/// publication time and version, and the sections with their displayable items.
/// Served ONLY from the immutable published snapshot — never from draft rows —
/// and only while the store is publicly visible and entitled to the digital
/// menu (store.digital_menu). Sold-out items appear flagged
/// IsAvailable=false; channel-off, branch-off and no-price items are absent;
/// unsectioned items appear in a leading section with a null name.
/// </summary>
public sealed record CatalogPublicMenuDto(string StoreName, string? BranchCode, string? BranchName,
    DateTime PublishedAtUtc, int PublishedVersion, IReadOnlyList<CatalogPublicMenuSectionDto> Sections);

/// <summary>
/// The anonymous published-menu surface (CAT-09). Inputs are exactly what an
/// anonymous request carries — the public slug and optionally a branch code —
/// and every non-servable state answers the SAME null: unknown or hidden store,
/// digital menu not entitled, no published menu, menu not assigned to that
/// branch, unknown branch. No existence oracle, no internal ids in or out.
/// </summary>
public interface ICatalogPublicMenu
{
    /// <summary>The store-wide published menu for a slug (prices resolved
    /// without a branch context), or the generic null. When
    /// <paramref name="channel"/> is supplied (D-125, B-09), the projection
    /// additionally applies the per-channel availability leg — an item not
    /// offered on that channel is absent, exactly as order validation would
    /// refuse it; when absent, the menu is the channel-agnostic display
    /// menu (the digital-menu use case, unchanged). Order codes are minted
    /// from the agnostic projection either way (D-143), so filtering never
    /// re-points a code at another item.</summary>
    Task<CatalogPublicMenuDto?> GetPublicMenuAsync(string? slug, CatalogChannel? channel = null, CancellationToken ct = default);

    /// <summary>The published menu for one branch of the store behind a slug,
    /// prices resolved with that branch's overrides, or the generic null.
    /// <paramref name="channel"/> behaves exactly as on
    /// <see cref="GetPublicMenuAsync"/>.</summary>
    Task<CatalogPublicMenuDto?> GetPublicBranchMenuAsync(string? slug, string? branchCode, CatalogChannel? channel = null, CancellationToken ct = default);

    /// <summary>The dine-in menu behind a table QR token (table
    /// ordering, 2026-12-16): the SAME payload as
    /// <see cref="GetPublicBranchMenuAsync"/> with the DineIn
    /// channel, but addressed by the trusted table context the
    /// caller resolved from the token — so a store that is not
    /// publicly listed (IsPublic off) still serves its seated
    /// guests. The digital-menu entitlement leg and the
    /// branch-assignment leg still apply; every non-servable state
    /// answers the same null. Default: not served (implementations
    /// that cannot judge the legs fail closed).</summary>
    Task<CatalogPublicMenuDto?> GetTableTokenMenuAsync(
        Guid tenantId, Guid storeId, string storeName,
        Guid branchId, string? branchCode, string? branchName,
        CancellationToken ct = default)
        => Task.FromResult<CatalogPublicMenuDto?>(null);
}

/// <summary>One line an order wants to buy: the placement (menu item) it refers
/// to, the chosen variant (optional) and the chosen modifiers, with a quantity.</summary>
public sealed record CatalogOrderLineRequest(Guid MenuItemId, Guid? VariantId,
    IReadOnlyList<Guid> ModifierIds, int Quantity);

/// <summary>A whole order-validation request (CAT-11): the store and branch the
/// order belongs to, the channel it arrives on, and its lines. Tenant and store
/// identity come from the caller's own resolution — never from a public slug.</summary>
public sealed record CatalogOrderValidationRequest(Guid TenantId, Guid StoreId, Guid? BranchId,
    CatalogChannel Channel, IReadOnlyList<CatalogOrderLineRequest> Lines);

/// <summary>One chosen modifier on a validated line, snapshotted from the
/// SAME published content the validator priced (name + delta as sold).</summary>
public sealed record CatalogValidatedModifier(Guid ModifierId, string ModifierName, decimal PriceDelta);

/// <summary>One validated line: the server-computed unit price and line total.
/// The server's price is the only price an order may carry — a client-supplied
/// price is never an input to this contract. The snapshot payload (product /
/// variant names, prep notes, modifier names+deltas) rides the SAME single
/// published-snapshot read that priced the line (Phase 2 single-read rule):
/// consumers snapshot names from here and must never re-read the published
/// menu to name what was charged — a republish between two reads could name
/// a different version than the one priced. The payload fields are appended
/// optional so test fakes constructing bare lines keep compiling; the real
/// validator always populates them.</summary>
public sealed record CatalogValidatedLine(Guid MenuItemId, Guid? VariantId, decimal UnitPrice,
    int Quantity, decimal LineTotal, string Currency,
    string? ProductName = null, string? VariantName = null, string? PrepNotes = null,
    IReadOnlyList<CatalogValidatedModifier>? Modifiers = null,
    // Deal (2026-12-15), appended optional: a deal line charges the deal
    // price (discount applied, no modifiers) and carries its frozen
    // components so Orders can snapshot them onto the order line for the
    // kitchen — the same single-read rule as the names above.
    bool IsDeal = false,
    IReadOnlyList<CatalogDealComponentSnapshotDto>? DealComponents = null,
    // Q-03 (L12-05), appended optional: the price-history snapshot from
    // THIS read — undiscounted unit (leg + deltas), the product discount
    // as frozen, and a deal's genuine per-unit saving vs its components
    // bought separately (null when unknown/not positive, never invented).
    // Orders freezes these onto the line so receipts/WhatsApp can show
    // was/Save after the menu changes; nulls on payload-less fakes.
    decimal? OriginalUnitPrice = null,
    CatalogDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    decimal? SavingsAmount = null);

/// <summary>
/// The outcome of order validation: either every line validated with
/// server-computed prices (IsValid, Lines, Total), or the FIRST failure with a
/// catalog.* code (branch_not_found, item_not_found, item_unavailable,
/// variant_required, variant_invalid, modifier_invalid, selection_rules,
/// price_missing, channel_not_offered, menu_not_published, menu_not_assigned,
/// empty_order, invalid_quantity, mixed_currency). Validation runs against the
/// PUBLISHED snapshot — the same content customers see — never the draft.
/// </summary>
public sealed record CatalogOrderValidationResult(bool IsValid, string? FailureCode,
    IReadOnlyList<CatalogValidatedLine> Lines, decimal Total, string? Currency,
    // The published version the lines were priced from (provenance for the
    // order snapshot); null on failure / from fakes that do not set it.
    int? PublishedVersion = null)
{
    public static CatalogOrderValidationResult Valid(IReadOnlyList<CatalogValidatedLine> lines, string? currency,
        int? publishedVersion = null)
        => new(true, null, lines, lines.Sum(x => x.LineTotal), currency, publishedVersion);

    public static CatalogOrderValidationResult Invalid(string failureCode)
        => new(false, failureCode, Array.Empty<CatalogValidatedLine>(), 0m, null);
}

/// <summary>
/// The Order module's validation contract (CAT-11): Catalog is the authority for
/// whether a line can be sold and what it costs. Existence, ownership (the
/// tenant/store/branch named in the request — a named branch is re-verified
/// through Store's branch resolver), published state, availability composition,
/// variant/modifier validity, selection rules, channel applicability and the
/// CURRENT published price are all checked here, against the published
/// snapshot. No Order module exists yet; this contract is its integration
/// seam, implemented and tested now so the Order build consumes a proven
/// surface.
///
/// TWO RECORDED LIMITS of the MVP implementation: (1) like the public surface,
/// validation considers the store's PRIMARY published menu (the default menu
/// first, then display order) — a store serving several published menus at
/// once is a later extension, and a line naming an item of a non-primary menu
/// answers item_not_found; (2) the channel leg composed here is the ITEM's
/// channel applicability only — the branch's own channel configuration and
/// open/closed state are Store legs (ST-06/ST-07) that the Order module
/// composes through Store's eligibility surface, not through Catalog.
/// </summary>
public interface ICatalogOrderValidator
{
    Task<CatalogOrderValidationResult> ValidateAsync(CatalogOrderValidationRequest request, CancellationToken ct = default);
}

/// <summary>One public-plane order line addressed by order codes (D-123, B-01):
/// the item code from <see cref="CatalogPublicMenuItemDto.OrderCode"/>, the
/// optional variant code and the chosen modifier codes, with a quantity. This
/// is the ONLY shape in which public order codes enter Catalog — Guids never
/// cross the public surface in either direction.</summary>
public sealed record CatalogPublicOrderLineRequest(string ItemOrderCode, string? VariantOrderCode,
    IReadOnlyList<string> ModifierOrderCodes, int Quantity);

/// <summary>A whole public-order resolution request (D-123, B-01): the store
/// and branch the order belongs to and its code-addressed lines. Tenant and
/// store identity come from the caller's own public resolution (slug / table
/// token), exactly as for <see cref="CatalogOrderValidationRequest"/>.</summary>
public sealed record CatalogPublicOrderResolutionRequest(Guid TenantId, Guid StoreId, Guid? BranchId,
    IReadOnlyList<CatalogPublicOrderLineRequest> Lines);

/// <summary>
/// The outcome of public-order resolution: either every line resolved to its
/// Guid line set (Lines, in request order — ready to feed the existing
/// <see cref="ICatalogOrderValidator"/> funnel unchanged), or the FIRST
/// failure with a catalog.order_code_* code (order_code_stale: the codes were
/// minted from a published version that is no longer current — the menu was
/// republished between view and order; order_code_invalid: a code is
/// malformed, out of range, or its variant/modifier codes do not belong to
/// the item code they ride on). Resolution NEVER guesses: a code that does
/// not address exactly one sellable option of the current published snapshot
/// fails, so a stale or tampered code can never become a wrong-item order.
/// </summary>
public sealed record CatalogPublicOrderResolution(bool IsResolved, string? FailureCode,
    IReadOnlyList<CatalogOrderLineRequest> Lines)
{
    public static CatalogPublicOrderResolution Resolved(IReadOnlyList<CatalogOrderLineRequest> lines)
        => new(true, null, lines);

    public static CatalogPublicOrderResolution Failed(string failureCode)
        => new(false, failureCode, Array.Empty<CatalogOrderLineRequest>());
}

/// <summary>
/// The public-order resolver (D-123, B-01): turns the order codes a customer
/// client echoes back from the public menu into the Guid line set the
/// existing validator prices. Implemented by the same CatalogResolver as
/// <see cref="ICatalogPublicMenu"/> and <see cref="ICatalogOrderValidator"/>,
/// reading the SAME published snapshot and the SAME projection the public
/// menu serves, so a code addresses exactly the option the customer saw.
/// Pricing authority is unchanged: resolution yields identities only, and
/// every resolved line still passes through the validator before an order
/// exists.
/// </summary>
public interface ICatalogPublicOrderResolver
{
    Task<CatalogPublicOrderResolution> ResolveAsync(CatalogPublicOrderResolutionRequest request, CancellationToken ct = default);
}

/// <summary>One variant on the trusted-plane published-menu read: its Guid (so an
/// order line can reference it and an order can snapshot WHICH variant was sold),
/// and its display names. Price is deliberately NOT carried here — prices come
/// only from <see cref="ICatalogOrderValidator"/>, the single pricing authority.</summary>
public sealed record CatalogPublishedVariantReadDto(Guid VariantId, string Name);

/// <summary>One modifier on the trusted-plane published-menu read: its Guid,
/// display names and the snapshot's additive price delta — carried so an order
/// can snapshot the delta AS SOLD; it is read from the same frozen snapshot the
/// validator prices from, never from draft rows or client input.</summary>
public sealed record CatalogPublishedModifierReadDto(Guid ModifierId, string Name, decimal PriceDelta);

/// <summary>
/// One item on the trusted-plane published-menu read (design §11 option (a)):
/// the placement's Guid, its display names, and its sellable configuration's
/// Guids + names — exactly what the Order module needs to snapshot names onto
/// order lines after the validator has priced them. Read from the published
/// snapshot only, never from draft rows.
/// </summary>
public sealed record CatalogPublishedMenuItemReadDto(Guid MenuItemId, string Name, IReadOnlyList<CatalogPublishedVariantReadDto> Variants,
    IReadOnlyList<CatalogPublishedModifierReadDto> Modifiers,
    // B-24 (D-128): the product's prep notes, frozen in the published snapshot
    // like the names — carried so Orders can snapshot them onto the order line
    // for the kitchen. Trusted-plane only: the public menu DTOs never carry it.
    string? PrepNotes = null,
    // Deal (2026-12-15), appended optional: the frozen bundle composition,
    // carried for the same kitchen snapshot when a validator payload is
    // absent (the validated line is the primary source).
    bool IsDeal = false,
    IReadOnlyList<CatalogDealComponentSnapshotDto>? DealComponents = null);

/// <summary>The trusted-plane published menu for one store (and branch, when
/// named): every item of the store's primary published menu, flattened across
/// sections, with the menu's currency.</summary>
public sealed record CatalogPublishedMenuReadDto(IReadOnlyList<CatalogPublishedMenuItemReadDto> Items, string? Currency);

/// <summary>
/// The trusted-plane Guid-bearing published-menu read (design §11 option (a),
/// approved at Orders implementation): the public menu DTOs stay Guid-free
/// (ST-09 no-oracle discipline), but a trusted server-side consumer — the Order
/// module — needs the snapshot's Guids and names to build validator requests
/// and to snapshot display names onto order lines. Callers are trusted server
/// code naming tenant/store explicitly (the validator's own posture); a store
/// with no usable published snapshot, or a menu not assigned to the named
/// branch, answers null. This surface must never be projected into an
/// anonymous response.
/// </summary>
public interface ICatalogPublishedMenuReader
{
    Task<CatalogPublishedMenuReadDto?> GetPublishedMenuAsync(Guid tenantId, Guid storeId, Guid? branchId,
        CancellationToken ct = default);
}

/// <summary>Q-02 (L1-11): published-menu usage for Subscription's
/// downgrade guard, composed in Integration (Subscription never
/// references Catalog). Trusted server callers naming the tenant
/// explicitly; true iff any menu of the tenant has a published
/// snapshot live.</summary>
public interface ICatalogUsageReader
{
    Task<bool> HasPublishedMenuAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>Audit F-04: permanent tenant deletion purge. Trusted system
/// callers only (Integration TenantDeleted handler); idempotent. Audit
/// logs are retained (forensic basis, no customer PII); everything else
/// tenant-owned in this module is deleted, releasing slug/host names.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
