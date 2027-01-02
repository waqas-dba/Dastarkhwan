using CoreKit.Store.Contracts;

namespace CoreKit.Store.Domain;

/// <summary>
/// The tenant's one store (D-048): business identity shared by all of its branches.
/// Exactly one row per tenant — enforced by the UNIQUE(TenantId) index and the
/// advisory-locked creation path, never by convention.
/// </summary>
public sealed class Store
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Name { get; set; } = null!;
    /// <summary>Normalized public slug (lowercase, hyphenated). Globally unique: the
    /// public namespace is global even though ownership is per-tenant.</summary>
    public string Slug { get; set; } = null!;
    /// <summary>What kind of food business this is (STR-BR-002). Descriptive only —
    /// it never gates a capability (STR-BR-003) and is optional in every
    /// lifecycle state (owner ruling 2026-12-13): null means "not stated",
    /// never a silent default.</summary>
    public StoreBusinessType? BusinessType { get; set; }
    public string? DescriptionShort { get; set; }
    public string? DescriptionFull { get; set; }
    /// <summary>URL reference only — the platform has no file storage (D-048).</summary>
    public string? LogoUrl { get; set; }
    /// <summary>URL reference only — see <see cref="LogoUrl"/>.</summary>
    public string? CoverUrl { get; set; }
    /// <summary>Public contact phone. Not unique: the same number may serve as the
    /// owner's registration number, this store's number and several branches' numbers
    /// (owner's contact-number model, D-048).</summary>
    public string? Phone { get; set; }
    /// <summary>Public WhatsApp number; same non-uniqueness rule as <see cref="Phone"/>.</summary>
    public string? WhatsAppNumber { get; set; }
    public string? Email { get; set; }
    public string? WebsiteUrl { get; set; }
    /// <summary>Social identity links (store customization Phase 1,
    /// 2026-12-21): optional, ungated, domain-validated per platform
    /// (StoreSocialLinkRules), projected publicly when filled.</summary>
    public string? FacebookUrl { get; set; }
    public string? InstagramUrl { get; set; }
    public string? TiktokUrl { get; set; }
    public string? YoutubeUrl { get; set; }
    /// <summary>The customer announcement line (Phase 1): plain text,
    /// at most 80 characters, shown publicly only while
    /// <see cref="AnnouncementEnabled"/> and before
    /// <see cref="AnnouncementEndsAtUtc"/> (server-evaluated expiry).
    /// Ungated operational communication, like the contacts.</summary>
    public string? AnnouncementText { get; set; }
    public bool AnnouncementEnabled { get; set; }
    public DateTime? AnnouncementEndsAtUtc { get; set; }
    /// <summary>Cover visibility (Phase 0): lives with the cover
    /// picture on the branding replace — immediate and ungated, the
    /// same regime as the image. Default true; the migration carries
    /// a previously published theme's showCover=false across.</summary>
    public bool ShowCover { get; set; } = true;
    /// <summary>The store's ONE primary location marker (map editor,
    /// 2026-12-16): both coordinates null (not placed yet) or both set,
    /// range-validated in the service and by check constraints, exactly
    /// like a branch marker (STR-FR-011). This is the main store's own
    /// pin — separate from every branch pin and from the store/building
    /// boundary shape; it never decides delivery eligibility (branch
    /// zones do). Plain columns, no PostGIS (DEC-06).</summary>
    public decimal? Latitude { get; set; }
    /// <summary>See <see cref="Latitude"/>.</summary>
    public decimal? Longitude { get; set; }
    public string DefaultCurrency { get; set; } = "PKR";
    public string DefaultLocale { get; set; } = "en-PK";
    /// <summary>The store-wide sales-tax rate as a percentage (D-118, F1):
    /// one business = one tax registration/rate, so the rate lives here and
    /// never per branch. 0 (the default) means "not configured — orders are
    /// charged no tax", keeping every pre-F1 store back-compatible. Written
    /// only through the dedicated tax operation; Orders snapshot the rate
    /// onto each order at placement, so changing it never rewrites history.</summary>
    public decimal TaxRatePercent { get; set; }
    /// <summary>The store-wide service-charge rate as a percentage
    /// (D-133, A-05): one business = one service-charge policy, mirroring
    /// the one-tax-registration argument, so the rate lives here and
    /// never per branch. 0 (the default) means "not configured — orders
    /// are charged no service charge", keeping every pre-A-05 store
    /// back-compatible. Written only through the dedicated
    /// service-charge operation; Orders snapshot the rate onto each
    /// order at placement, so changing it never rewrites history.</summary>
    public decimal ServiceChargeRatePercent { get; set; }
    /// <summary>The discount-approval threshold as a percentage (D-124,
    /// B-03): while set, an order discount whose effective percentage of
    /// the subtotal exceeds it requires the discounts.approve permission
    /// at placement (enforced in Orders). Null (the default) means "no
    /// approval tier — orders.discount alone suffices", preserving the
    /// pre-B-03 behaviour for every existing store. Written only through
    /// the dedicated discount-threshold operation; Orders snapshot it onto
    /// each discounted order at placement.</summary>
    public decimal? DiscountApprovalThresholdPercent { get; set; }
    public bool IsPublic { get; set; }
    public StoreStatus Status { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<StoreSlugAlias> SlugAliases { get; set; } = new List<StoreSlugAlias>();
    public ICollection<StoreBranch> Branches { get; set; } = new List<StoreBranch>();
}

/// <summary>
/// One physical or operational location of the tenant's store (ST-03). A branch
/// belongs to exactly one store; TenantId is denormalized onto the row so the
/// fail-closed tenant query filter applies to branches directly, the same
/// discipline as the store row itself (STR-SEC-004).
/// </summary>
public sealed class StoreBranch
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Store Store { get; set; } = null!;
    public string Name { get; set; } = null!;
    /// <summary>
    /// The branch's public identity UNDER the store's slug (owner ruling D-049,
    /// resolving spec OD-01): public branch URLs are /s/{store-slug}/b/{code} at the
    /// data level — there is no branch slug namespace and no global branch slug.
    /// Normalized exactly like slugs (lowercase [a-z0-9-]) and unique per store via
    /// UNIQUE(StoreId, Code). Immutable in ST-03: no operation changes it, so printed
    /// branch links can never be silently repointed.
    /// </summary>
    public string Code { get; set; } = null!;
    /// <summary>Designated main branch (STR-FR-014): exactly one among the store's
    /// non-Closed branches — enforced by service logic plus the partial unique index
    /// (StoreId) WHERE IsMain AND Status &lt;&gt; 'Closed'. Main is an administrative
    /// default (storefront landing, fallback selection), NOT operational
    /// availability: the main branch can be closed right now while another is open.</summary>
    public bool IsMain { get; set; }
    /// <summary>Branch's own public contact phone — its own copy (owner's
    /// contact-number model): null means the branch has none; reads NEVER
    /// fall back to the store's number (C-A07). Never unique; may repeat the
    /// store's number and other branches' numbers verbatim.</summary>
    public string? Phone { get; set; }
    /// <summary>Branch's own public WhatsApp number; same own-copy rule as
    /// <see cref="Phone"/> (no store fallback, C-A07).</summary>
    public string? WhatsAppNumber { get; set; }
    public string? Email { get; set; }
    /// <summary>ISO 3166 alpha-2 country of the branch address; 'PK' is the platform
    /// default (the whole launch market is Pakistan/AJK).</summary>
    public string Country { get; set; } = "PK";
    public string? Province { get; set; }
    public string? District { get; set; }
    public string? City { get; set; }
    public string? Locality { get; set; }
    public string? Street { get; set; }
    public string? Building { get; set; }
    /// <summary>Landmark is a first-class address element in Pakistan/AJK practice
    /// ("near the old bus adda"), not an afterthought (STR-BR-007).</summary>
    public string? Landmark { get; set; }
    /// <summary>Optional by design — postal codes are unreliable in much of the
    /// launch market and are never mandatory (STR-FR-010).</summary>
    public string? PostalCode { get; set; }
    /// <summary>Location marker (STR-FR-011): both coordinates null (no marker) or
    /// both set, range-validated in the service and by check constraints. Plain
    /// columns, no PostGIS (DEC-06): in-store nearby search filters by store and
    /// computes distance in C# over a handful of rows.</summary>
    public decimal? Latitude { get; set; }
    /// <summary>See <see cref="Latitude"/>.</summary>
    public decimal? Longitude { get; set; }
    /// <summary>IANA timezone id the branch's hours are evaluated in (STR-FR-013).
    /// System-defaulted to Asia/Karachi — all of Pakistan/AJK is one zone today —
    /// validated at write time, and deliberately NOT a configuration surface the
    /// owner is expected to touch.</summary>
    public string Timezone { get; set; } = "Asia/Karachi";
    /// <summary>Capability CONFIGURATION columns (STR-DB-007): whether the branch is
    /// configured for each channel. ST-03 stored them (all false at creation);
    /// since ST-07 they flip only through the dedicated channel operation, which
    /// checks the channel's entitlement before enabling (STR-FR-017). The columns
    /// record configuration only — never entitlement or availability, which are
    /// separate concepts composed at read time (STR-FR-016).</summary>
    public bool DineInEnabled { get; set; }
    /// <summary>See <see cref="DineInEnabled"/>.</summary>
    public bool TakeawayEnabled { get; set; }
    /// <summary>See <see cref="DineInEnabled"/>.</summary>
    public bool WhatsAppOrderingEnabled { get; set; }
    /// <summary>Whether the branch accepts cash at the counter (D-125,
    /// B-07): one of the three payment-method toggles. Default TRUE — before
    /// B-07 every method was implicitly accepted, so an existing branch must
    /// wake up accepting all three. Written only through the dedicated
    /// payment-methods operation; Orders reads the trio through
    /// IBranchOrderingSettingsReader and validates a placement's stated
    /// payment intent against them.</summary>
    public bool CashAtCounterEnabled { get; set; } = true;
    /// <summary>Whether the branch accepts cash on delivery (D-125, B-07).
    /// See <see cref="CashAtCounterEnabled"/>.</summary>
    public bool CashOnDeliveryEnabled { get; set; } = true;
    // Q-17 (L12-10): manual-bank-transfer column dropped (D-149 COD-only); orphan doc removed.
    /// <summary>The branch's dine-in table-session lifetime in hours (D-126,
    /// B-14): how long an Open/BillRequested table session may live before
    /// Orders treats it as expired on next touch. Written only through the
    /// dedicated session-settings operation; Orders reads it through
    /// IBranchOrderingSettingsReader at session open and snapshots the
    /// resulting ExpiresAtUtc onto the session. Default 12.</summary>
    public int TableSessionLifetimeHours { get; set; } = 12;
    /// <summary>Manual pause (OB-14): when the owner paused orders on
    /// this branch, or null when not paused. A pause is an availability
    /// lever on an Active branch only — Status never changes — and any
    /// lifecycle transition clears both pause columns. Written only
    /// through the dedicated pause/resume operations.</summary>
    public DateTime? PausedAtUtc { get; set; }
    /// <summary>Auto-resume instant for the pause (OB-14): null with
    /// <see cref="PausedAtUtc"/> set means paused until the owner
    /// resumes by hand. Expiry needs no job — every verdict evaluates
    /// the pair at its own instant (BranchPause.IsPausedAt).</summary>
    public DateTime? PausedUntilUtc { get; set; }
    /// <summary>Delivery-channel pause (2027-01-02): true stops NEW
    /// delivery orders at this branch only — pickup/dine-in keep
    /// trading and delivery orders already placed continue. Written
    /// only through the dedicated delivery pause/resume operations;
    /// lifecycle transitions clear it with the whole-branch pause.</summary>
    public bool DeliveryPaused { get; set; }
    public StoreBranchStatus Status { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<BranchHours> Hours { get; set; } = new List<BranchHours>();
    public ICollection<BranchSpecialHours> SpecialHours { get; set; } = new List<BranchSpecialHours>();
    public ICollection<BranchSection> Sections { get; set; } = new List<BranchSection>();
    public ICollection<BranchTable> Tables { get; set; } = new List<BranchTable>();
}

/// <summary>
/// One section of a branch (ST-08, STR-FR-020): a user-defined LABEL and nothing
/// more — name, display order, active flag. There is deliberately no capacity,
/// no hours, no channel or menu linkage on this row: a section exists solely so
/// tables can be grouped under it for display, and nothing in this schema may
/// let it grow behaviour without a deliberate redesign. Deactivating a section
/// touches nothing else — its tables keep the reference and their QR codes keep
/// validating (validation never consults the section). Grandchild row: no
/// TenantId and no tenant filter of its own — reached through the
/// tenant-filtered branch, like the hours rows (STR-SEC-004).
/// </summary>
public sealed class BranchSection
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public StoreBranch Branch { get; set; } = null!;
    public string Name { get; set; } = null!;
    /// <summary>Duplicate-arbitration form of Name (2026-12-16):
    /// trimmed, internal whitespace collapsed, upper-invariant —
    /// maintained by the service on every write and backfilled by
    /// migration, so the (BranchId, NormalizedName) unique index
    /// makes case/whitespace-variant duplicates structurally
    /// impossible, races included.</summary>
    public string NormalizedName { get; set; } = string.Empty;
    public int DisplayOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<BranchTable> Tables { get; set; } = new List<BranchTable>();
}

/// <summary>
/// One table of a branch (ST-08, STR-FR-021): furniture, not a session. The name
/// (the table's number — one field) is unique among the branch's ACTIVE tables
/// via a partial unique index, so a deactivated table's name is free for reuse.
/// Capacity is informational metadata only; Notes is the operator's own text.
/// There is no occupancy or reservation state here and there never will be in
/// Store — that is the Order module's domain. End-of-life is deactivation only
/// (no hard delete: order history will reference tables); deactivation does
/// NOT touch the table's QR code (stable-QR contract, 2027-01-02 — the code
/// simply stops resolving while the table is inactive and works again on
/// reactivation). Grandchild row: no TenantId,
/// no tenant filter — reached through the filtered branch (STR-SEC-004).
/// </summary>
public sealed class BranchTable
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public StoreBranch Branch { get; set; } = null!;
    /// <summary>The optional dumb-label grouping. The FK guarantees the section
    /// EXISTS and cannot be deleted under a table (Restrict); that it belongs to
    /// THIS branch is validated by the service under the branch scope, where a
    /// foreign section answers as store.not_found (STR-SEC-003) — a composite FK
    /// could only fail as a raw 500, which the non-enumeration rule forbids
    /// (D-052).</summary>
    public Guid? SectionId { get; set; }
    public BranchSection? Section { get; set; }
    public string Name { get; set; } = null!;
    /// <summary>Duplicate-arbitration form of Name — see
    /// BranchSection.NormalizedName. The partial unique index on
    /// (BranchId, NormalizedName) WHERE IsActive is the structural
    /// form of the active-table name rule.</summary>
    public string NormalizedName { get; set; } = string.Empty;
    public int? Capacity { get; set; }
    public string? Notes { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>Guest ordering paused at this table (2027-01-02): the
    /// printed QR still resolves and the menu/bill stay visible, but
    /// Orders refuses NEW guest orders/session creation; staff manual
    /// orders and an existing session/bill are unaffected. A plain
    /// staff lever (tables.manage), not lifecycle: independent of
    /// IsActive and of the QR code.</summary>
    public bool OrderingPaused { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<BranchTableQr> Qrs { get; set; } = new List<BranchTableQr>();
}

/// <summary>
/// One issued table QR code (ST-08, STR-DB-005), in the append-only mould of
/// Identity's RefreshToken: issue appends a row, owner Replace revokes the live
/// row (RevocationReason "replaced") and appends its successor, revocation
/// closes the live row — history is never rewritten and a revoked code can
/// never revive. Stable codes (QrVersion set, 2027-01-02) derive their token
/// deterministically (HMAC in TableQrToken) so the SAME card
/// can be reprinted without rotating; legacy codes (QrVersion null) carry a
/// random token that can never be re-derived. ONLY the SHA-256 hash of the
/// token is stored (lowercase hex, 64 chars — the raw token exists solely in
/// issue/print responses); the UNIQUE(TokenHash) index is the validation hot path.
/// BranchId is denormalized from the table at issue (a plain value, no FK — the
/// branch already cascades through the table) and cross-checked against the
/// table's branch at validation. At most one Active row per table, structurally
/// (partial unique index). No TenantId, no tenant filter: validation establishes
/// tenancy FROM this row's chain, it does not start from a tenant context.
/// </summary>
public sealed class BranchTableQr
{
    public Guid Id { get; set; }
    public Guid TableId { get; set; }
    public BranchTable Table { get; set; } = null!;
    public Guid BranchId { get; set; }
    public string TokenHash { get; set; } = null!;
    /// <summary>Stable-QR version (2027-01-02): set = the token derives
    /// from (tenant, store, branch, table, this version) under the
    /// server derivation key and can be reprinted byte-identical;
    /// null = legacy random token (pre-stable rows), which still
    /// validates but can never be reprinted. Versions only ever
    /// increase per table (max + 1 at issue/replace), so a replaced
    /// card's token can never be re-derived as a future live code.</summary>
    public int? QrVersion { get; set; }
    public BranchTableQrStatus Status { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    /// <summary>Closed, server-set value only: "replaced", "revoked", or
    /// the historical "rotated" / "table_deactivated" on pre-2027-01-02
    /// rows. Client text never lands here (an operator's free-text
    /// note goes to the audit row, never to this column).</summary>
    public string? RevocationReason { get; set; }
    /// <summary>Failed validation attempts against THIS token (D-126, B-15):
    /// incremented by the resolver on every failure path where the presented
    /// token's hash matched this row (revoked, inactive chain, not entitled…).
    /// Unknown/malformed tokens match no row and are counted nowhere — the
    /// counter must never become a reason to create attacker-steered rows.
    /// Staff-visible through BranchTableDto.FailedQrAttemptCount.</summary>
    public int FailedAttemptCount { get; set; }
    /// <summary>When the most recent failed attempt against this token landed.</summary>
    public DateTime? LastFailedAttemptAtUtc { get; set; }
}

/// <summary>
/// One issued store/branch QR code (A-02, PRD §2.2, D-134), in the same
/// append-only mould as <see cref="BranchTableQr"/>: issue appends a row,
/// rotation revokes the live row (RevocationReason "rotated") and appends
/// its successor, revocation closes the live row — history is never
/// rewritten and a revoked code can never revive. ONE table carries both
/// scopes: <see cref="StoreId"/> is always present (denormalized onto
/// branch rows from their branch at issue, exactly as BranchTableQr
/// denormalizes BranchId, and cross-checked at resolution);
/// <see cref="BranchId"/> is present iff Scope is Branch — the pairing is
/// a check constraint, not a convention. ONLY the SHA-256 hash of the token
/// is stored (lowercase hex, 64 chars); UNIQUE(TokenHash) is the
/// resolution hot path; at most one Active row per store (store scope) and
/// per branch (branch scope), structurally (partial unique indexes). No
/// TenantId, no tenant filter — the fourth sanctioned filter exception, on
/// exactly the BranchTableQr grounds (STR-SEC-006): public resolution
/// starts from the token; tenancy is established from the row's chain
/// (StoreId → Store.TenantId). No navigation collections on Store or
/// StoreBranch: the relationships are configured from this side only.
/// </summary>
public sealed class StoreQr
{
    public Guid Id { get; set; }
    public Guid StoreId { get; set; }
    public Store Store { get; set; } = null!;
    public Guid? BranchId { get; set; }
    public StoreBranch? Branch { get; set; }
    public StoreQrScope Scope { get; set; }
    public string TokenHash { get; set; } = null!;
    public StoreQrStatus Status { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    /// <summary>Closed, server-set value only: "rotated", "revoked",
    /// "store_closed" or "branch_closed". Client text never lands here (an
    /// operator's free-text note goes to the audit row, never to this
    /// column).</summary>
    public string? RevocationReason { get; set; }
}

/// <summary>
/// One weekly opening interval of a branch (ST-06, STR-DB-003): hours are ROWS,
/// never a JSONB blob — the schedule is relational data with a uniqueness rule
/// (one interval may not start twice on the same weekday), and a weekday with no
/// rows is a closed day (there is deliberately no IsClosed flag: a flag plus rows
/// would invite contradiction). Times are branch-local wall times; ClosesAt
/// earlier than OpensAt is an overnight interval closing after midnight. These
/// are grandchild rows reached through the tenant-filtered branch — like
/// Subscription's invoice lines they carry no tenant filter or TenantId of their
/// own. The manual availability override named in STR-FR-018 is NOT part of
/// ST-06 (deferred in D-050): temporary closure is expressed as special dates.
/// </summary>
public sealed class BranchHours
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public StoreBranch Branch { get; set; } = null!;
    public DayOfWeek DayOfWeek { get; set; }
    public TimeOnly OpenTime { get; set; }
    public TimeOnly CloseTime { get; set; }
}

/// <summary>
/// One row of a special date's override SET (ST-06, standards addendum A1): a
/// date's override is either a single closed-all-day marker row
/// (<see cref="IsClosed"/> with no times — Eid, a renovation day) or one or more
/// interval rows that replace the weekly schedule for that date entirely (the
/// Ramadan sehri + iftar pattern needs two). Uniqueness is (BranchId, Date,
/// OpenTime); a partial unique index additionally guarantees at most one marker
/// per date. Marker-versus-interval exclusivity within a date is enforced by the
/// service, which always replaces a date's whole set in one save. Grandchild row:
/// no tenant filter, reached via the filtered branch.
/// </summary>
public sealed class BranchSpecialHours
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public StoreBranch Branch { get; set; } = null!;
    public DateOnly Date { get; set; }
    public bool IsClosed { get; set; }
    public TimeOnly? OpenTime { get; set; }
    public TimeOnly? CloseTime { get; set; }
    /// <summary>Optional operator note stored with the date's set (Eid, Ramadan,
    /// renovation) — display data only, never evaluated.</summary>
    public string? Reason { get; set; }
}

/// <summary>
/// The store's storefront theme configuration (completion program, A5a):
/// ONE row per store (UNIQUE(StoreId)), created lazily by the first
/// draft save. The config is stored as JSON text in its pinned contract
/// shape (StorefrontThemeConfig) — the whole value is always read and
/// written whole, validated against the allow-list in code before every
/// write, and never queried by field, so portable text beats a column
/// per field or a provider-specific jsonb. Draft and published are two
/// columns on the ONE row (not two rows): publish is a column copy in
/// the same save, and the pair can never disagree about which store
/// they belong to. TenantId is denormalized like the branch rows
/// (STR-SEC-004) so the fail-closed tenant filter applies directly —
/// classification (a) tenant-direct for RLS. A store with no row has
/// never customized: both configs read null.
/// </summary>
public sealed class StorefrontConfig
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Store Store { get; set; } = null!;
    /// <summary>The working draft as JSON (StorefrontThemeConfig), or
    /// null when no draft exists.</summary>
    public string? DraftJson { get; set; }
    /// <summary>The live published config as JSON, or null when nothing
    /// has been published. This is the ONLY theme state the public
    /// profile ever projects.</summary>
    public string? PublishedJson { get; set; }
    /// <summary>One step of history (Phase 0): the config that was
    /// live before the most recent publish, tenant-plane only.</summary>
    public string? PreviousPublishedJson { get; set; }
    public DateTime? DraftUpdatedAtUtc { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>Mutable customer-policy draft state, one row per store and kind.
/// Published versions live separately and are immutable.
/// <see cref="CurrentVersionId"/> is the publication pointer: the version
/// customers currently see, or null when unpublished/withdrawn. Public,
/// profile, table and consent reads resolve the pointer — never merely
/// the latest version row — so unpublish and restore-to-older work.</summary>
public sealed class StoreCustomerPolicy
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Store Store { get; set; } = null!;
    public CoreKit.Store.Contracts.CustomerPolicyKind Kind { get; set; }
    public string? DraftContent { get; set; }
    public DateTime? DraftUpdatedAtUtc { get; set; }
    public Guid? DraftUpdatedBy { get; set; }
    public Guid? CurrentVersionId { get; set; }
    public StoreCustomerPolicyVersion? CurrentVersion { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<StoreCustomerPolicyVersion> Versions { get; set; } = new List<StoreCustomerPolicyVersion>();
}

/// <summary>Immutable published customer-policy content. The policy row's
/// CurrentVersionId pointer decides which version is public; older (and
/// withdrawn) versions remain for history/restore and order evidence.</summary>
public sealed class StoreCustomerPolicyVersion
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Guid PolicyId { get; set; }
    public StoreCustomerPolicy Policy { get; set; } = null!;
    public CoreKit.Store.Contracts.CustomerPolicyKind Kind { get; set; }
    public int Version { get; set; }
    public string Content { get; set; } = null!;
    public string ContentSha256 { get; set; } = null!;
    public DateTime PublishedAtUtc { get; set; }
    public Guid? PublishedBy { get; set; }
}

/// <summary>
/// One custom domain of a store (completion program, A5b): a hostname
/// the tenant owns elsewhere, pointed at this store. Host is stored
/// normalized (lowercase, no trailing dot — StoreDomainHostRules is the
/// one funnel) and is GLOBALLY unique: a hostname can name exactly one
/// store on the platform, so UNIQUE(Host) is the registration race
/// backstop. ONLY the SHA-256 hash of the verification token is stored
/// (lowercase hex, 64 chars — the TableQrToken pattern); the raw token
/// is disclosed exactly once, in the registration response, and
/// verification compares the hash of each published TXT string against
/// this column, so the raw value never needs to be re-readable.
/// TenantId is denormalized (STR-SEC-004, classification (a)
/// tenant-direct); anonymous resolution starts from the host and
/// establishes tenancy FROM this row's chain (the resolver runs in the
/// RLS system scope, like QR resolution). At most one primary per store
/// (partial unique index); the primary is always Active, and setting a
/// new primary demotes the old one to Verified in the same save.
/// </summary>
public sealed class StoreDomain
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Store Store { get; set; } = null!;
    public string Host { get; set; } = null!;
    public string VerificationTokenHash { get; set; } = null!;
    public StoreDomainStatus Status { get; set; }
    public bool IsPrimary { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? VerifiedAtUtc { get; set; }
    /// <summary>Q-08 (L4-07): last time DNS ownership was re-proven
    /// (the TXT proof seen again). Null on rows verified before
    /// revalidation existed — those read as due for a check, never
    /// as failed. Set at first verification too.</summary>
    public DateTime? LastOwnershipCheckAtUtc { get; set; }
    /// <summary>Q-08 (L4-07): when a revalidation first found the
    /// proof ABSENT (DNS answered; an unreachable resolver never
    /// stamps this). Starts the grace window: serving continues
    /// inside it with an owner warning, stops after it, and a
    /// re-proven check clears it.</summary>
    public DateTime? OwnershipCheckFailedSinceUtc { get; set; }
    /// <summary>Clean-address rule (2027-01-02): when this domain WAS
    /// the primary and a primary switch demoted it, the demotion
    /// moment. Non-null while not primary = an old address that
    /// 301-redirects to the current primary (or the free /{slug}
    /// address); null = proved-but-never-main, which does not open.
    /// Cleared when the domain is promoted to primary again. An
    /// ownership-lapse demotion does NOT stamp it (proof gone past
    /// grace must not keep redirecting).</summary>
    public DateTime? FormerPrimaryAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// A slug the store used to own. Kept forever so links and printed QR codes issued
/// under the old slug keep resolving (the public surface that resolves them is ST-09);
/// the old slug stays unavailable to every other store via UNIQUE(OldSlug).
/// </summary>
public sealed class StoreSlugAlias
{
    public Guid Id { get; set; }
    public Guid StoreId { get; set; }
    public Store Store { get; set; } = null!;
    public string OldSlug { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// Store audit entry, mirroring Subscription's audit shape. BranchId is carried from
/// the foundation so branch operations (ST-03 onward) audit into the same table
/// without a later migration; it stays null for store-level entries.
/// </summary>
public sealed class StoreAuditLog
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Guid? BranchId { get; set; }
    public string Operation { get; set; } = null!;
    public string EntityType { get; set; } = null!;
    public string EntityId { get; set; } = null!;
    public Guid? ActorId { get; set; }
    public string? Reason { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}

/// <summary>The store/building boundary: ONE row per store (unique
/// StoreId), a circle (centre + radius) OR one drawn polygon. Store-owned
/// and deliberately separate from branch delivery zones and branch pins —
/// it describes the building/site, never delivery eligibility.</summary>
public sealed class StoreBoundary
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public string ShapeType { get; set; } = StoreBoundaryShapeTypes.Circle;
    public decimal? CenterLatitude { get; set; }
    public decimal? CenterLongitude { get; set; }
    public decimal? RadiusKm { get; set; }
    public string? PolygonJson { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>One branch's dine-in verification configuration (table
/// ordering, 2026-12-16): ONE row per branch (unique BranchId), the
/// area a QR guest's phone location is checked against at placement
/// (radius circle in whole metres XOR one drawn polygon, or
/// disabled) plus the policy (qr_only | check | strict) and the
/// accuracy ceiling. An absent row means disabled + qr_only — the
/// pre-verification behaviour, so existing branches need no
/// backfill. TenantId is denormalized (STR-SEC-004) so the
/// fail-closed tenant filter applies directly; BranchId is a plain
/// value (the StoreBoundary posture — no FK, deleted explicitly on
/// tenant purge). Geometry is configuration only: it is never
/// projected to guests (validate exposes policy/mode/accuracy).</summary>
public sealed class BranchDineInVerification
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BranchId { get; set; }
    public string AreaMode { get; set; } = DineInVerificationAreaModes.Disabled;
    public string Policy { get; set; } = DineInVerificationPolicies.QrOnly;
    public decimal? CenterLatitude { get; set; }
    public decimal? CenterLongitude { get; set; }
    /// <summary>Whole metres (10..5000) — building scale, unlike the
    /// km/2dp radii delivery areas use.</summary>
    public int? RadiusMeters { get; set; }
    /// <summary>The ring as JSON [{latitude, longitude}, ...]
    /// (the wire shape), polygon mode only.</summary>
    public string? PolygonJson { get; set; }
    public int MaxAccuracyMeters { get; set; } = 100;
    /// <summary>Table-ordering start rule (E-01, 2026-12-17):
    /// scan_and_order (the default — a QR scan opens/joins the
    /// session, no staff action) or waiter_activation (staff open
    /// the table first). Lives on this row because it is the
    /// branch's one dine-in configuration row; an absent row reads
    /// the default, so existing branches need no backfill.</summary>
    public string ActivationMode { get; set; } = DineInActivationModes.ScanAndOrder;
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}
