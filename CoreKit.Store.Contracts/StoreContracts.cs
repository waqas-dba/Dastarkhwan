using CoreKit.Delivery.Contracts;

namespace CoreKit.Store.Contracts;

/// <summary>
/// Store lifecycle (DK-STORE-01): a store is created as Draft, trades as Active, can be
/// Suspended (blocked, history preserved) and reactivated, and ends Closed — the only
/// terminal state. Transitions are validated server-side; Closed never reopens.
/// </summary>
public enum StoreStatus { Draft, Active, Suspended, Closed }

/// <summary>
/// What kind of food business a store is (STR-BR-002): a controlled application-level
/// enum — no free text, no admin-managed taxonomy, no multi-select flags. The value is
/// DESCRIPTIVE ONLY (STR-BR-003) and OPTIONAL (owner ruling 2026-12-13): it never
/// blocks onboarding, profile save, completeness, activation or reactivation, and may
/// be cleared while Active/Suspended. It serves discovery, reporting and overridable
/// onboarding defaults, and must never grant, deny or force any branch capability —
/// a restaurant may run takeaway-only and a bakery may deliver. Persisted
/// string-converted like every other Store enum.
/// </summary>
public enum StoreBusinessType
{
    Restaurant, Cafe, FastFood, Bakery, DessertShop, PizzaShop, CloudKitchen, TakeawayOutlet, OtherFoodBusiness
}

/// <summary>
/// Branch lifecycle (ST-03): the same four-state vocabulary as the store lifecycle —
/// created as Draft, trades as Active, can be Suspended (blocked, history preserved)
/// and reactivated, and ends Closed, the only terminal state. This is the
/// ADMINISTRATIVE axis only: whether a branch is open right now (hours, temporary
/// closures, manual overrides) is operational availability, computed in ST-06 and
/// never a lifecycle state (spec §D.4). The spec's fifth "Inactive" state is
/// deliberately not in this round (D-049): the column is a string, so adding it
/// later is a code change, not a schema change.
/// </summary>
public enum StoreBranchStatus { Draft, Active, Suspended, Closed }

public sealed record StoreDto(Guid Id, Guid TenantId, string Name, string Slug,
    string? DescriptionShort, string? DescriptionFull, string? LogoUrl, string? CoverUrl,
    string? Phone, string? WhatsAppNumber, string? Email, string? WebsiteUrl,
    string DefaultCurrency, string DefaultLocale, bool IsPublic, StoreStatus Status,
    DateTime CreatedAtUtc, DateTime? UpdatedAtUtc, StoreBusinessType? BusinessType,
    // D-118 (F1): the store-wide sales-tax rate, appended at the end. One
    // business = one tax registration/rate, so the rate lives on the store,
    // never per branch. Changed only through the dedicated tax operation.
    decimal TaxRatePercent = 0m,
    // D-124 (B-03): the discount-approval threshold percentage, appended at
    // the end. Null (the default) means no approval tier — any holder of
    // orders.discount may apply any discount, the pre-B-03 behaviour.
    // Changed only through the dedicated discount-threshold operation.
    decimal? DiscountApprovalThresholdPercent = null,
    // D-133 (A-05): the store-wide service-charge rate, appended at the
    // end. One business = one service-charge policy, so the rate lives
    // on the store, never per branch. Changed only through the dedicated
    // service-charge operation.
    decimal ServiceChargeRatePercent = 0m,
    // Map editor (2026-12-16): the store's ONE primary location marker,
    // appended at the end. Both null = not placed yet; both set = the
    // main store pin. Written only through PUT /store/location.
    decimal? Latitude = null, decimal? Longitude = null,
    // MVP-20 write-safety stamp (appended).
    Guid? ConcurrencyStamp = null,
    // Store customization Phase 1 (2026-12-21), appended: social identity
    // links + the customer announcement (ungated identity/communication,
    // written through the profile replace) and cover visibility, which
    // now lives with the cover picture itself on the branding replace
    // (immediate, ungated — the same regime as the image, ending the
    // split-brain where visibility was entitlement-gated draft/publish).
    string? FacebookUrl = null, string? InstagramUrl = null,
    string? TiktokUrl = null, string? YoutubeUrl = null,
    string? AnnouncementText = null, bool AnnouncementEnabled = false,
    DateTime? AnnouncementEndsAtUtc = null, bool ShowCover = true);

/// <summary>Creates the tenant's one store (D-048). Slug is optional: when omitted it is
/// derived from the name; when supplied it is normalized the same way. The store starts
/// as Draft with the platform defaults (PKR / en-PK) until the profile is updated.</summary>
public sealed record CreateStoreRequest(string Name, string? Slug = null);
/// <summary>J-02 resumable onboarding step: ensure the tenant's one store
/// AND its main branch exist, exactly once. Safe to retry after an
/// interruption at any point: an existing store/branch is returned as-is
/// (the first write wins; later names are ignored), a store stranded
/// without a branch gains its main branch, and a fresh tenant gets both
/// in one transaction — the store-without-branch dead state cannot be
/// created through this operation. BranchName defaults to the store
/// name. Creating the branch still requires the store.max_branches
/// entitlement; without it nothing is created and the refusal names the
/// plan, so the step can be resumed after plan selection.</summary>
public sealed record EnsureStoreWithMainBranchRequest(string Name, string? Slug = null,
    string? BranchName = null, string? BranchCode = null);
public sealed record StoreWithMainBranchDto(StoreDto Store, StoreBranchDto MainBranch,
    bool StoreCreated, bool BranchCreated);

/// <summary>Full profile replace (PUT semantics): the shared business identity every
/// branch inherits — never duplicated per branch. Contact numbers are the store's PUBLIC
/// numbers; they are not unique and may repeat across stores and branches (owner's
/// contact-number model, D-048).</summary>
public sealed record UpdateStoreProfileRequest(string Name, string? DescriptionShort, string? DescriptionFull,
    string? Phone, string? WhatsAppNumber, string? Email, string? WebsiteUrl,
    string? DefaultCurrency, string? DefaultLocale, bool IsPublic, StoreBusinessType? BusinessType = null,
    // MVP-20: when supplied, a stale editor gets 409 instead of wiping
    // fields another tab just saved.
    Guid? ExpectedConcurrencyStamp = null,
    // Store customization Phase 1 (2026-12-21), appended: social links
    // (domain-validated, ungated) and the announcement line (at most 80
    // characters, on/off, optional auto-off instant; ungated). Full-
    // replace like every profile field: an omitted/null link clears it,
    // AnnouncementEnabled omitted reads false.
    string? FacebookUrl = null, string? InstagramUrl = null,
    string? TiktokUrl = null, string? YoutubeUrl = null,
    string? AnnouncementText = null, bool AnnouncementEnabled = false,
    DateTime? AnnouncementEndsAtUtc = null);

/// <summary>Branding replace: logo/cover must be the tenant's OWN uploaded
/// media ("/media/files/{ownTenantScope}/{guid}.{ext}", the POST
/// /media/upload result) — external https URLs and another tenant's media
/// are refused for any NEW value (store customization Phase 0, 2026-12-21;
/// a value already stored unchanged is grandfathered so a legacy external
/// logo never traps the owner out of saving). ShowCover is cover
/// VISIBILITY, deliberately on this same immediate, ungated replace as
/// the cover picture itself: null keeps the current visibility (older
/// clients that only replace pictures), an explicit true/false applies
/// at once. It is no longer part of the entitlement-gated theme draft.</summary>
public sealed record UpdateStoreBrandingRequest(string? LogoUrl, string? CoverUrl,
    bool? ShowCover = null);

/// <summary>Changes the store's public slug. The previous slug is kept as a permanent
/// alias (STO_StoreSlugAliases) so printed links and QR codes survive the change; an
/// aliased slug stays unavailable to every other store forever.</summary>
public sealed record ChangeStoreSlugRequest(string Slug);

/// <summary>
/// Reserved first-path-segment names (2027-01-02 clean-address rule):
/// the free shop address is /{slug} at the platform root, so a slug may
/// never name a Dastarkhwan page or route prefix — app, platform, login,
/// pricing, features, contact, privacy, terms, t (table QR) and s (the
/// legacy shop prefix) above all — plus every storefront sub-page and
/// auth route that also lives at the root (menu, checkout, order,
/// branches, hours, about, ordering-terms, faq, how-it-works,
/// design-system, verify-email, forgot-password, reset-password,
/// activate-employee, change-password, google). ONE set shared by slug create/rename
/// (refused store.slug_reserved), derived slugs (suffixed, never the
/// bare word), branch codes, public resolution (a legacy row carrying a
/// reserved slug never resolves as a shop, so /{reserved} can never
/// clash with the platform page of the same name) and the serving
/// layer's route matching. Input is the NORMALIZED slug (lowercase);
/// comparison is ordinal.
/// </summary>
public static class StoreSlugRules
{
    public static IReadOnlySet<string> Reserved { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "about", "account", "activate-employee", "admin", "api", "app",
        "assets", "branches", "change-password", "checkout", "contact",
        "dashboard", "design-system", "faq", "features", "forgot-password",
        "google", "health", "help", "hours", "how-it-works", "login",
        "mail", "menu", "onboarding", "order", "ordering-terms", "platform",
        "pricing", "privacy", "public", "qr", "register", "reset-password",
        "s", "settings", "signup", "static", "store", "stores",
        "subscription", "subscriptions", "support", "t", "tenants",
        "terms", "users", "verify-email", "www"
    };

    public static bool IsReserved(string? normalizedSlug)
        => normalizedSlug is not null && Reserved.Contains(normalizedSlug);
}

/// <summary>Optional operator note recorded on the audit entry of a lifecycle transition.</summary>
public sealed record ChangeStoreStatusRequest(string? Reason = null);

public sealed record StoreAuditDto(Guid Id, Guid TenantId, string Operation, string EntityType,
    string EntityId, Guid? ActorId, string? Reason, DateTime OccurredAtUtc);

/// <summary>
/// Trusted shop-activity feed read for the Business tab's unified
/// shop+menu activity (2027-01-02): Store audit rows enriched into
/// plain structured rows. Explicit tenant, server callers only — the
/// composer authorizes the owner first. Kind is the Business filter
/// vocabulary ("all" | "shop" | "deleted"; menu/price rows live in
/// Catalog). BranchId narrows to that branch PLUS store-level
/// (BranchId null) changes. Old audit rows carry no actor name/role
/// or old/new values — those stay null in the composer, never faked;
/// Detail is the audit reason only where the writer recorded a plain
/// descriptive reason. Counts respect window/branch/search but not
/// kind/cursor.
/// </summary>
public sealed record StoreActivityFeedQuery(
    Guid TenantId, DateTime? SinceUtc, Guid? BranchId, string? Search,
    string Kind, DateTime? CursorOccurredAtUtc, Guid? CursorId, int Limit);

public sealed record StoreActivityFeedRow(
    Guid Id, DateTime OccurredAtUtc, Guid? ActorId,
    Guid? BranchId, string? BranchName, string Category,
    string Operation, string Title, string? Detail,
    bool? IsLive, bool Risk, bool IsDeleted,
    string TargetKind, Guid? TargetBranchId, string? TargetQuery);

public sealed record StoreActivityFeedPage(
    IReadOnlyList<StoreActivityFeedRow> Rows, int ShopCount, int DeletedCount);

public interface IStoreActivityReader
{
    Task<StoreActivityFeedPage> QueryStoreActivityAsync(
        StoreActivityFeedQuery query, CancellationToken ct = default);
}

/// <summary>
/// A branch's structured address (STR-FR-010), shaped for Pakistan/AJK practice:
/// province/region accepts values like "AJK" / "Azad Jammu &amp; Kashmir" as
/// first-class data, the landmark is a real navigation element, and the postal code
/// is optional — never mandatory. When an address is asserted (branch creation with
/// an address, or the address update), Country, Province, District, City and Street
/// are required; the rest may be null.
/// </summary>
public sealed record StoreBranchAddressDto(string? Country, string? Province, string? District, string? City,
    string? Locality, string? Street, string? Building, string? Landmark, string? PostalCode);

/// <summary>
/// One branch of the tenant's store (ST-03). Phone/WhatsAppNumber/Email are the
/// branch's OWN public contact copies (null when unset). Contact numbers are
/// per-level copies, never linked (C-A07): ResolvedPhone/ResolvedWhatsAppNumber
/// are retained for wire compatibility and now simply echo the branch's own
/// values — there is no store fallback. The capability flags are configuration state
/// (STR-DB-007): reported here as configured; they change only through the
/// dedicated entitlement-checked channel operation (ST-07, STR-FR-017), and
/// whether a configured channel can actually trade is the separate eligibility
/// verdict (see <see cref="BranchChannelEligibilityDto"/>). Code is the branch's
/// public identity under the store slug (D-049) and is immutable — no request
/// record carries it after creation.
/// </summary>
public sealed record StoreBranchDto(Guid Id, Guid StoreId, Guid TenantId, string Name, string Code, bool IsMain,
    string? Phone, string? WhatsAppNumber, string? Email, string? ResolvedPhone, string? ResolvedWhatsAppNumber,
    StoreBranchAddressDto Address, decimal? Latitude, decimal? Longitude, string Timezone,
    bool DineInEnabled, bool TakeawayEnabled, bool WhatsAppOrderingEnabled,
    StoreBranchStatus Status, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    // Delivery configuration (enabled/fee/area) lives in CoreKit.Delivery
    // (GET/PUT /delivery/branches/{id}/settings), not on this DTO.
    // Accepted payment methods (D-149): cash at counter for takeaway/dine-in
    // and cash on delivery for delivery orders only. No manual-transfer or
    // online payment method exists for orders.
    bool CashAtCounterEnabled = true, bool CashOnDeliveryEnabled = true,
    // D-126 (B-14): the branch's dine-in table-session lifetime in hours,
    // appended — written by the dedicated session-settings operation.
    int TableSessionLifetimeHours = 12,
    // OB-14 manual pause, appended: PausedAtUtc set = the owner paused
    // orders on this (Active) branch; PausedUntilUtc null with a pause
    // set = paused until the owner resumes, a future instant = auto-
    // resume then. Lifecycle Status is untouched by a pause.
    DateTime? PausedAtUtc = null, DateTime? PausedUntilUtc = null,
    Guid? ConcurrencyStamp = null,
    // Delivery-channel pause (2027-01-02), appended: true = new
    // delivery orders refused at this branch; pickup/dine-in and
    // existing delivery orders unaffected.
    bool DeliveryPaused = false)
    // Branch print policy is NOT on this DTO — CoreKit.Printing owns it
    // (D-173; GET/PUT /printing/branches/{id}/settings).
{
    /// <summary>True while the manual pause is in force right now
    /// (OB-14). Derived from the two instants — never stored — so an
    /// expired pause reads resumed with no background job.</summary>
    public bool IsPaused => BranchPause.IsPausedAt(PausedAtUtc, PausedUntilUtc, DateTime.UtcNow);
}

/// <summary>
/// The ONE manual-pause evaluation (OB-14), shared by the branch DTO,
/// the availability verdict and the public projection so they can never
/// disagree: paused iff a pause was set and its resume instant (when
/// given) is still ahead of the evaluated instant. The resume instant
/// itself is open (auto-resume AT PausedUntilUtc).
/// </summary>
public static class BranchPause
{
    public static bool IsPausedAt(DateTime? pausedAtUtc, DateTime? pausedUntilUtc, DateTime utcInstant)
        => pausedAtUtc is not null
           && (pausedUntilUtc is null || utcInstant < pausedUntilUtc.Value);
}

/// <summary>
/// Pauses orders on an Active branch (OB-14): PausedUntilUtc null =
/// paused until the owner resumes by hand; a future instant = orders
/// resume automatically then. Reason rides the audit row only.
/// </summary>
public sealed record PauseBranchRequest(DateTime? PausedUntilUtc = null, string? Reason = null);

/// <summary>
/// Creates a branch under the tenant's one store. Code is optional: when omitted it
/// is derived from the name (normalized like a slug); when supplied it is normalized
/// the same way and must be free within the store. Address, marker and timezone are
/// all optional at creation — a branch can be created as a bare Draft and located
/// later; the timezone defaults to Asia/Karachi. Contact numbers are the branch's
/// own copies; omitting them leaves them unset (no store inheritance).
/// </summary>
public sealed record CreateBranchRequest(string Name, string? Code = null, string? Phone = null,
    string? WhatsAppNumber = null, string? Email = null, StoreBranchAddressDto? Address = null,
    decimal? Latitude = null, decimal? Longitude = null, string? Timezone = null);

/// <summary>
/// Full replace (PUT semantics) of a branch's editable scalar fields: name, its own
/// contact copies and its timezone. A null contact CLEARS the branch's own
/// copy; it never inherits the store's number. Code, address, marker,
/// status and capability flags are NOT in this record: they change only through
/// their dedicated operations (STR-SEC-008).
/// </summary>
public sealed record UpdateBranchRequest(string Name, string? Phone, string? WhatsAppNumber, string? Email, string? Timezone,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>Full replace of the branch's address block; the required set of
/// STR-FR-010 applies (country, province, district, city, street) to an
/// asserted address. A null address — or one whose fields are all empty —
/// CLEARS the saved address back to the bare-Draft state (D-146A): the
/// address is optional at branch creation, so it must be removable too.
/// A partially-filled address is still refused by the required set.</summary>
public sealed record UpdateBranchAddressRequest(StoreBranchAddressDto? Address,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>Sets or clears the branch's location marker: both coordinates set, or
/// both null to clear. A lone coordinate and the (0,0) placeholder are rejected
/// (STR-FR-011).</summary>
public sealed record UpdateBranchLocationRequest(decimal? Latitude, decimal? Longitude);

/// <summary>Sets or clears the store's ONE primary location marker:
/// both coordinates set, or both null to clear. A lone coordinate and
/// the (0,0) placeholder are rejected (the branch-marker rules,
/// STR-FR-011). Separate from every branch pin and from the
/// store/building boundary.</summary>
public sealed record UpdateStoreLocationRequest(decimal? Latitude, decimal? Longitude);

/// <summary>
/// The branch's channel configuration (ST-07, STR-FR-017): the full desired set of
/// the four capability flags, carried by their OWN dedicated operation — never a
/// field on the full-replace profile record (STR-SEC-008). Each flag that flips
/// false → true is an enable and requires the channel's subscription entitlement
/// (see <see cref="StoreFeatureKeys"/>); a flag that flips true → false is a
/// disable and is always allowed. Entitlement loss never rewrites this
/// configuration: the flags stay as set, and only eligibility (see
/// <see cref="BranchChannelEligibilityDto"/>) stops honouring them.
/// </summary>
public sealed record UpdateBranchChannelsRequest(bool DineInEnabled, bool TakeawayEnabled,
    bool WhatsAppOrderingEnabled);

/// <summary>
/// The store's tax rate (D-118, F1): a percentage, 0–100 with at most two
/// decimal places, carried by its OWN dedicated operation (STR-SEC-008) —
/// never a field on the full-replace profile record. Orders read the rate
/// through <see cref="IBranchOrderingSettingsReader"/> and snapshot it onto
/// each order at placement; changing the rate never rewrites placed orders.
/// Zero (the default) means "no tax configured — orders are charged none".
/// </summary>
public sealed record UpdateStoreTaxRequest(decimal TaxRatePercent);

/// <summary>Store/building boundary shapes: one circle OR one drawn
/// polygon for the whole store (owner ruling 2026-12-16, Store-owned —
/// separate from branch delivery zones and from any branch pin).</summary>
public static class StoreBoundaryShapeTypes
{
    public const string Circle = "circle";
    public const string Polygon = "polygon";
}

/// <summary>The store's one boundary. Circle carries centre + radius;
/// polygon carries the [lat,lng] ring. IsActive=false keeps the saved
/// shape switched off without deleting it.</summary>
public sealed record StoreBoundaryDto(Guid StoreId, string ShapeType,
    decimal? CenterLatitude, decimal? CenterLongitude, decimal? RadiusKm,
    IReadOnlyList<GeoPointDto>? Polygon, bool IsActive, Guid ConcurrencyStamp);

public sealed record SaveStoreBoundaryRequest(string ShapeType,
    decimal? CenterLatitude = null, decimal? CenterLongitude = null,
    decimal? RadiusKm = null, IReadOnlyList<GeoPointDto>? Polygon = null,
    bool IsActive = true, Guid? ExpectedConcurrencyStamp = null);

/// <summary>Dine-in verification area modes (table ordering,
/// 2026-12-16): the branch-level area a QR guest's phone location is
/// checked against. Wire values are these exact strings.</summary>
public static class DineInVerificationAreaModes
{
    public const string Disabled = "disabled";
    public const string Radius = "radius";
    public const string Polygon = "polygon";
}

/// <summary>Dine-in verification policies: qr_only never asks for
/// location (the pre-verification behaviour); check asks, refuses a
/// guest certainly outside the area, and lets an uncertain / denied /
/// unavailable fix order with the outcome snapshotted for staff;
/// strict refuses unless the fix is certainly inside with accuracy
/// at most MaxAccuracyMeters.</summary>
public static class DineInVerificationPolicies
{
    public const string QrOnly = "qr_only";
    public const string Check = "check";
    public const string Strict = "strict";
}

/// <summary>The verification outcome snapshotted onto a dine-in order
/// (never raw guest coordinates). not_required = qr_only/disabled or
/// a staff-placed order; verified = certainly inside; uncertain =
/// the accuracy circle straddles the boundary (or accuracy worse
/// than the branch maximum under check); denied / unavailable = no
/// usable fix under check.</summary>
public static class DineInVerificationOutcomes
{
    public const string NotRequired = "not_required";
    public const string Verified = "verified";
    public const string Uncertain = "uncertain";
    public const string Denied = "denied";
    public const string Unavailable = "unavailable";
}

/// <summary>How a table session starts at a branch (E-01,
/// 2026-12-17): scan_and_order is the DEFAULT — a guest scanning the
/// printed table QR opens/joins the session and orders with no staff
/// action; waiter_activation keeps the old control — staff must open
/// the table before a guest can send. Wire values are these exact
/// strings. An absent configuration row reads scan_and_order, so
/// every existing branch and printed QR moves to the default with no
/// backfill and no reprint.</summary>
public static class DineInActivationModes
{
    public const string ScanAndOrder = "scan_and_order";
    public const string WaiterActivation = "waiter_activation";
}

/// <summary>One polygon corner on the dine-in verification wire:
/// an object {latitude, longitude} (deliberately NOT the delivery
/// [lat, lng] array shape — this contract is its own surface).</summary>
public sealed record DineInPolygonPointDto(decimal Latitude, decimal Longitude);

/// <summary>One branch's dine-in verification configuration. An
/// absent stored row reads as disabled + qr_only + 100 m +
/// scan_and_order. Radius mode carries centre + RadiusMeters (whole
/// metres, building scale); polygon mode carries the ring; the
/// unused legs are null. ActivationMode (E-01, appended) is the
/// branch's table-ordering start rule — see
/// <see cref="DineInActivationModes"/>.</summary>
public sealed record BranchDineInVerificationDto(Guid BranchId, string AreaMode, string Policy,
    decimal? CenterLatitude, decimal? CenterLongitude, int? RadiusMeters,
    IReadOnlyList<DineInPolygonPointDto>? Polygon, int MaxAccuracyMeters,
    string ActivationMode = DineInActivationModes.ScanAndOrder);

/// <summary>The PUT body for the same configuration (branchId rides
/// the route; a body branchId is accepted and must agree when sent).
/// ActivationMode is optional: null preserves the stored mode (an
/// older client saving only the location check must never silently
/// flip a waiter-activation branch back to scan-and-order); a new
/// row with no mode starts at the scan_and_order default.</summary>
public sealed record SaveBranchDineInVerificationRequest(string AreaMode, string Policy,
    decimal? CenterLatitude = null, decimal? CenterLongitude = null,
    int? RadiusMeters = null, IReadOnlyList<DineInPolygonPointDto>? Polygon = null,
    int MaxAccuracyMeters = 100, Guid? BranchId = null,
    string? ActivationMode = null);

/// <summary>
/// The store's service-charge rate (D-133, A-05): a percentage, 0–100
/// with at most two decimal places, carried by its OWN dedicated
/// operation (STR-SEC-008) — never a field on the full-replace profile
/// record. Orders read the rate through
/// <see cref="IBranchOrderingSettingsReader"/> and snapshot it onto
/// each order at placement; changing the rate never rewrites placed
/// orders. Zero (the default) means "no service charge configured —
/// orders are charged none".
/// </summary>
public sealed record UpdateStoreServiceChargeRequest(decimal ServiceChargeRatePercent);

/// <summary>
/// The store's discount-approval threshold (D-124, B-03): a percentage,
/// 0–100 with at most two decimal places, or NULL to clear the tier,
/// carried by its OWN dedicated operation (STR-SEC-008) — never a field on
/// the full-replace profile record. While a threshold is set, an order
/// discount whose effective percentage of the subtotal EXCEEDS it requires
/// the caller to also hold discounts.approve at placement (enforced in
/// Orders' discount guard); discounts at or below it need only
/// orders.discount. Orders read the threshold through
/// <see cref="IBranchOrderingSettingsReader"/> and snapshot it onto each
/// discounted order at placement; changing it never rewrites placed
/// orders. Null (the default) means "no approval tier".
/// </summary>
public sealed record UpdateStoreDiscountThresholdRequest(decimal? DiscountApprovalThresholdPercent);

/// <summary>
/// One branch's accepted payment methods (D-149): cash at the counter
/// (takeaway/dine-in) and cash on delivery (delivery orders only). No
/// manual-transfer/online order payment exists.
/// </summary>
public sealed record UpdateBranchPaymentMethodsRequest(bool CashAtCounterEnabled,
    bool CashOnDeliveryEnabled);
/// One branch's dine-in table-session settings (D-126, B-14): the session
/// lifetime in hours, carried by its OWN dedicated operation (STR-SEC-008)
/// like the delivery settings. Orders read the value through
/// <see cref="IBranchOrderingSettingsReader"/> when a session is opened and
/// snapshot the resulting expiry onto the session, so changing it never
/// moves a session already open. Range 1–720 hours; the default is 12.
/// </summary>
public sealed record UpdateBranchSessionSettingsRequest(int TableSessionLifetimeHours);

/// <summary>
/// One ordering channel a branch can be configured for (ST-07). The four values are
/// the fixed, known channel set of STR-FR-017 — channels are columns on the branch
/// (STR-DB-007), not a plugin registry; a new channel is a spec change, not a
/// configuration entry. Member order is the fixed evaluation order for
/// multi-channel enable checks.
/// </summary>
public enum BranchChannel
{
    DineIn = 0,
    Takeaway = 1,
    WhatsAppOrdering = 2,
    Delivery = 3
}

/// <summary>Optional operator note recorded on the audit entry of a branch lifecycle transition.</summary>
public sealed record ChangeBranchStatusRequest(string? Reason = null);

/// <summary>
/// A page of branches plus the entitlement picture the owner needs (STR-FR-009):
/// BranchCount is the number of NON-Closed branches (the counting rule), BranchLimit
/// the configured limit (null when IsUnlimited), and IsOverLimit is true when a
/// downgrade has left the store with more live branches than its plan now allows —
/// existing branches are never deleted or deactivated by a downgrade; only creation
/// is blocked.
/// </summary>
public sealed record StoreBranchListDto(IReadOnlyList<StoreBranchDto> Items, int Page, int PageSize, int TotalCount,
    int BranchCount, int? BranchLimit, bool IsUnlimited, bool IsOverLimit);

/// <summary>One branch's identity only (B6, 2026-12-11): id, name, code,
/// main flag, status — the branch-chip/picker read for callers who work
/// WITH branches but hold no store-settings access (a catalog-only manager
/// setting branch availability/prices). Deliberately carries NO contacts,
/// address, delivery settings or channel configuration: those stay behind
/// store.view on the full branch list.</summary>
public sealed record StoreBranchSummaryDto(Guid Id, string Name, string Code, bool IsMain,
    StoreBranchStatus Status,
    // Delivery-channel pause (2027-01-02), appended.
    bool DeliveryPaused = false);

/// <summary>
/// One open interval of a branch day, in branch-local wall time (ST-06, STR-FR-018).
/// The interval is open-inclusive / close-exclusive: the branch is open at OpensAt
/// and closed at ClosesAt. ClosesAt earlier than OpensAt is an OVERNIGHT interval —
/// it closes after local midnight (18:00–02:00 is the canonical late-night food
/// pattern). OpensAt equal to ClosesAt is not a valid interval and is rejected at
/// write time: it cannot be distinguished from a zero-length data-entry error, and
/// there is deliberately no "24-hour" encoding (D-050).
/// </summary>
public sealed record BranchHoursIntervalDto(TimeOnly OpensAt, TimeOnly ClosesAt);

/// <summary>The weekly schedule for one weekday: zero or more intervals (an absent
/// day, or a day with an empty list, is a closed day — there is no IsClosed flag on
/// weekly hours, because a flag plus rows would invite contradiction, STR-DB-003).</summary>
public sealed record BranchDayHoursDto(DayOfWeek Day, IReadOnlyList<BranchHoursIntervalDto> Intervals);

/// <summary>
/// One special date's override SET (standards addendum A1): either the date is
/// closed all day (IsClosed, no intervals — Eid, a renovation day), or it carries
/// its own interval list that REPLACES the weekly schedule for that date entirely
/// (a Ramadan date with a sehri window and an iftar-to-close window is the named
/// two-interval case). Temporary closures are expressed as closed special dates,
/// never as lifecycle states.
/// </summary>
public sealed record BranchSpecialDateHoursDto(DateOnly Date, bool IsClosed,
    IReadOnlyList<BranchHoursIntervalDto> Intervals, string? Reason = null);

/// <summary>
/// A branch's complete hours picture: the IANA timezone every wall time is read in,
/// the weekly schedule and the special-date overrides. This is the evaluator's
/// input shape (see <see cref="BranchHoursEvaluator"/>) and the management read-back
/// of the hours operations — the raw rule rows travel only inside this management
/// shape, never to availability consumers, who receive the verdict instead
/// (STR-FR-019).
/// </summary>
public sealed record BranchHoursDto(string Timezone, IReadOnlyList<BranchDayHoursDto> Weekly,
    IReadOnlyList<BranchSpecialDateHoursDto> SpecialDates,
    // Q-11: the backend owner-status verdict, appended at the end so older
    // constructions stay valid. Null on compositions that are evaluator
    // input only (public availability carries its own verdict).
    BranchOwnerStatusDto? Status = null);

/// <summary>
/// Q-11: the single backend open/closed truth for owner surfaces — the
/// schedule leg evaluated on the SERVER clock in the branch timezone
/// (never the owner's device clock) plus the plan leg. Lifecycle
/// (branch/store status) travels on the branch/store reads the owner
/// surface already holds; the words compose lifecycle, then plan, then
/// hours. NextOpeningUtc is set only while closed and NextClosingUtc
/// only while open, mirroring the public availability verdict; the
/// shape deliberately does not foreclose wider next-opening or
/// split-shift detail later (L7-08 seam, not built). PlanPaused: true
/// = no entitled plan (ordering paused), false = entitled, null =
/// could not be read — unknown is never assumed either way. No billing
/// facts travel.
/// </summary>
public sealed record BranchOwnerStatusDto(bool WithinHours, bool? PlanPaused,
    DateTime? NextOpeningUtc, DateTime? NextClosingUtc, DateTime EvaluatedAtUtc);

/// <summary>Full replace (PUT semantics) of a branch's WEEKLY schedule: the request
/// carries the whole week; days omitted from the list become closed days. At most
/// one entry per weekday and at most four intervals per day; intervals must not
/// overlap once overnight spill is accounted for (D-050).</summary>
public sealed record UpdateBranchHoursRequest(IReadOnlyList<BranchDayHoursDto> Days);

/// <summary>
/// Replaces ONE special date's override set (A1): IsClosed with no intervals stores
/// the closed-all-day marker; intervals store that date's replacement schedule;
/// IsClosed = false with NO intervals CLEARS the date's override, reverting it to
/// the weekly schedule. Reason is an optional operator note (Eid, Ramadan,
/// renovation) stored with the set.
/// </summary>
public sealed record UpdateBranchSpecialHoursRequest(DateOnly Date, bool IsClosed,
    IReadOnlyList<BranchHoursIntervalDto> Intervals, string? Reason = null);

/// <summary>MVP-20 range entry (Eid/Ramadan closures): the same override
/// applied to every date from StartDate to EndDate inclusive, at most 31
/// days, through the one-date operation so window/spill/audit rules are
/// identical per date.</summary>
public sealed record UpdateBranchSpecialHoursRangeRequest(DateOnly StartDate, DateOnly EndDate,
    bool IsClosed, IReadOnlyList<BranchHoursIntervalDto> Intervals, string? Reason = null);

/// <summary>
/// The availability VERDICT (STR-FR-019): a computed answer, never raw rule rows,
/// so no consumer can re-implement timezone/overnight/special-date logic and
/// diverge. TodayIntervals are branch-local wall-time pairs for display.
/// NextOpeningUtc is set only while closed (while open it would be ambiguous);
/// NextClosingUtc is set only while open. Both are UTC instants. A branch whose
/// lifecycle is not Active, or whose store is not Active, verdicts closed with no
/// intervals and no next opening — closed, never an error.
/// E-10 additive display truth: TodayHasSpecialHours says a special-date
/// override (closed marker or replacement intervals) governs branch-local
/// today, so a timetable can annotate/replace its Today row instead of
/// contradicting the verdict — the operator's free-text Reason is NOT
/// projected (it may hold private notes). OpenFromPreviousDay +
/// CurrentInterval describe a live overnight stint that opened yesterday:
/// TodayIntervals stays today's effective set (possibly empty on a
/// special-closed today) while the branch is still serving last night's
/// interval, and consumers must say so rather than reading empty as closed.
/// </summary>
public sealed record BranchAvailabilityDto(Guid BranchId, bool IsOpen,
    IReadOnlyList<BranchHoursIntervalDto> TodayIntervals, DateTime? NextOpeningUtc, DateTime? NextClosingUtc,
    bool TodayHasSpecialHours = false, bool OpenFromPreviousDay = false,
    BranchHoursIntervalDto? CurrentInterval = null,
    // E-10: the next special date after today inside the evaluated
    // window (holiday tomorrow must be visible before it bites), with
    // the operator Reason stripped. Null when none is scheduled.
    BranchSpecialDateHoursDto? UpcomingSpecial = null,
    // OB-14 manual pause, appended: IsPaused distinguishes "owner
    // paused orders" from closed-by-hours/lifecycle; PausedUntilUtc is
    // the auto-resume instant (null while paused = until resumed by
    // hand; null while not paused = no pause). While paused IsOpen is
    // false and NextOpeningUtc carries the resume instant when known.
    bool IsPaused = false, DateTime? PausedUntilUtc = null);

/// <summary>
/// The channel ELIGIBILITY verdict (ST-07, STR-FR-016/STR-SEC-013): the four
/// concepts, kept separate as legs so a consumer can tell WHY a channel cannot
/// take an order right now. <see cref="IsEntitled"/> is the tenant's subscription
/// leg (the plan grants the channel's feature), <see cref="IsConfigured"/> is the
/// branch's own capability flag, <see cref="IsOpen"/> is the availability verdict
/// (lifecycle + tenant status + hours, exactly as
/// <see cref="BranchAvailabilityDto"/> composes it) — and
/// <see cref="IsEligible"/> is their AND, the only leg an order-accepting surface
/// may act on. A downgrade is visible here as IsConfigured = true with
/// IsEntitled = false: the configuration survives, the function stops.
///
/// TRUSTED-INTERNAL ONLY: this DTO carries entitlement state, which the public
/// surface must never expose (§D.10 / STR-SEC-010). Consumers are trusted server
/// code resolving branches from server-side association (STR-SEC-017); an
/// outward-facing surface may project <see cref="IsEligible"/> only, never the
/// legs. Store reports eligibility; order ACCEPTANCE remains Order's own
/// enforcement at placement time.
/// </summary>
public sealed record BranchChannelEligibilityDto(Guid BranchId, BranchChannel Channel,
    bool IsEntitled, bool IsConfigured, bool IsOpen, bool IsEligible,
    // E-09 additive: the closed leg's next opening + the branch zone it is
    // read in, so a refusal can name "closed — opens …" in branch time
    // instead of a remedy-blind generic sentence. Trusted-internal like
    // the legs themselves; public surfaces project only the plain refusal.
    DateTime? NextOpeningUtc = null, string? Timezone = null,
    // Delivery-channel pause (2027-01-02), appended: the branch's
    // delivery pause state; IsEligible is false for the Delivery
    // channel while it is set. Trusted-internal like the legs.
    bool DeliveryPaused = false);

/// <summary>
/// Server-side availability verdicts for other modules (ST-06), on the same terms
/// as <see cref="IBranchResolver"/>: explicit tenant, trusted server callers only,
/// a missing branch answers null. The instant is supplied by the caller (the repo's
/// TimeProvider discipline stays at call sites); evaluation happens in the branch's
/// own timezone. Resolver inputs must come from server-side association, never from
/// request data (STR-SEC-017).
/// </summary>
public interface IStoreAvailability
{
    Task<BranchAvailabilityDto?> GetBranchAvailabilityAsync(Guid tenantId, Guid branchId, DateTime utcInstant, CancellationToken ct = default);

    /// <summary>
    /// The composed channel-eligibility verdict (ST-07): entitlement (through the
    /// ST-02 gate, fail closed) AND branch capability configuration AND the
    /// availability verdict above, for one channel at one instant. A missing
    /// branch answers null, on the same terms as the availability verdict; an
    /// undefined <paramref name="channel"/> value answers all-legs-false rather
    /// than throwing or silently mapping onto a real channel. Entitlement is
    /// re-read on every call (STR-SEC-013: use-time re-validation), memoised only
    /// within the caller's scope.
    /// </summary>
    Task<BranchChannelEligibilityDto?> GetBranchChannelEligibilityAsync(Guid tenantId, Guid branchId,
        BranchChannel channel, DateTime utcInstant, CancellationToken ct = default);
}

/// <summary>
/// One section of a branch (ST-08, STR-FR-020): a user-defined label and NOTHING
/// more — a name, a display order and an active flag. A section carries no menu,
/// no channels, no hours and no service rules; it exists solely so tables can be
/// grouped under it for display ("Family Hall", "Rooftop"). A branch must work
/// with zero sections, and a table's section is optional. Deactivating a section
/// changes nothing about its tables: the label renders inactive, the tables keep
/// their grouping reference, and table QR validation never consults the section
/// at all — a grouping tidy-up must not be able to kill live table codes.
/// </summary>
public sealed record BranchSectionDto(Guid Id, Guid BranchId, string Name, int DisplayOrder, bool IsActive,
    DateTime CreatedAtUtc, DateTime? UpdatedAtUtc);

/// <summary>Creates a section label under a branch. The name must be free within
/// the branch — among ALL its sections, active or not (STR-DB-004 states the
/// sections unique without the active-only qualifier it gives tables): a
/// deactivated section's name stays taken until the section is renamed.</summary>
public sealed record CreateBranchSectionRequest(string Name, int DisplayOrder = 0);

/// <summary>Full replace of a section's editable fields (name + display order).
/// The active flag is NOT in this record: it flips only through the dedicated
/// activate/deactivate operations (STR-SEC-008).</summary>
public sealed record UpdateBranchSectionRequest(string Name, int DisplayOrder);

/// <summary>
/// One table of a branch (ST-08, STR-FR-021): furniture, not a session — Store
/// records that the table EXISTS, never whether it is occupied (occupancy is the
/// Order module's state). Name/number is one field, unique among the branch's
/// ACTIVE tables (a deactivated table's name is free for reuse). SectionId is the
/// optional dumb-label grouping; SectionName is its display echo. Capacity is
/// informational metadata only — nothing validates party size against it.
/// HasActiveQr reports whether a live table QR code currently exists for the
/// table (metadata only). Deactivation is the only end-of-life: tables are
/// never hard-deleted, and deactivating a table does NOT revoke its QR
/// (stable-QR contract, 2027-01-02 — the code stops resolving while the
/// table is inactive and works again on reactivation).
/// </summary>
public sealed record BranchTableDto(Guid Id, Guid BranchId, Guid? SectionId, string? SectionName,
    string Name, int? Capacity, string? Notes, bool IsActive, bool HasActiveQr,
    DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    // D-126 (B-15): failed QR validation attempts recorded against this
    // table's issued tokens (summed over its QR rows), appended — staff can
    // see a table code being probed without any public-surface change.
    int FailedQrAttemptCount = 0,
    // MVP-04 (L5-20): when the most recent failed QR try happened, so
    // staff can tell fresh probing from an old incident. Null = none.
    DateTime? LastFailedQrAttemptAtUtc = null,
    // Stable QR + pause (2027-01-02), appended optional: guest ordering
    // paused at this table (menu/bill visible, new guest orders refused),
    // and the live QR's stable version — null with HasActiveQr=true means
    // a legacy random card (works, cannot be reprinted; owner Replace
    // mints a reprintable one), null with HasActiveQr=false means no card.
    bool OrderingPaused = false,
    int? QrVersion = null);

/// <summary>Creates a table under a branch. SectionId, when supplied, must name a
/// section OF THE SAME BRANCH — a foreign section answers exactly like a missing
/// one (store.not_found), never a validation error that would confirm it exists
/// elsewhere (STR-SEC-003). No entitlement gates table creation: store.max_tables
/// is not an adopted key (§D.7), and a takeaway-only branch may hold tables
/// harmlessly — the zero-table rule is a non-requirement, not a prohibition.</summary>
public sealed record CreateBranchTableRequest(string Name, Guid? SectionId = null,
    int? Capacity = null, string? Notes = null);

/// <summary>Full replace of a table's editable fields (name, section, capacity,
/// notes). A null SectionId un-groups the table. The active flag is NOT in this
/// record (dedicated operations, STR-SEC-008), and neither is any QR state.</summary>
public sealed record UpdateBranchTableRequest(string Name, Guid? SectionId = null,
    int? Capacity = null, string? Notes = null);

/// <summary>The lifecycle of one issued table QR code (ST-08, STR-DB-005): a code
/// is Active from issue until it is Revoked — replacement is not a third state:
/// a replaced predecessor is Revoked with RevocationReason "replaced" (older
/// rows may carry the historical "rotated" / "table_deactivated"). There is no
/// expiry: owner Replace and owner Revoke are the only lifetime controls.</summary>
public enum BranchTableQrStatus { Active, Revoked }

/// <summary>
/// The metadata of one table QR code (ST-08). NEVER carries the token or its
/// hash. QrVersion (appended, 2027-01-02): set = stable card, reprintable
/// byte-identical through the print operation; null = legacy random card,
/// which still validates but can never be reprinted.
/// RevocationReason is a closed, server-set value, never client input.
/// </summary>
public sealed record BranchTableQrDto(Guid Id, Guid TableId, BranchTableQrStatus Status,
    DateTime CreatedAtUtc, DateTime? RevokedAtUtc, string? RevocationReason,
    int? QrVersion = null);

/// <summary>
/// The result of issuing / reprinting / replacing a table QR code: the code's
/// metadata plus the RAW TOKEN (43-char base64url; only its SHA-256 hash is
/// ever stored). Stable-QR contract (2027-01-02): the print operation
/// (IssueTableQrAsync) issues a stable code when none is live and otherwise
/// re-derives and returns the SAME token — it never rotates. ReplaceTableQrAsync
/// (owner only) is the one operation that kills the live card and mints the
/// next version; the old token is invalid the moment it commits.
/// </summary>
public sealed record IssueBranchTableQrResult(BranchTableQrDto Qr, string RawToken);

/// <summary>Optional operator note for a QR revocation, recorded on the AUDIT row
/// only (through the module's reason cleaning). The QR row's own RevocationReason
/// stays the closed server value "revoked" — client text never lands on it.</summary>
public sealed record RevokeBranchTableQrRequest(string? Reason = null);

/// <summary>Which level a store/branch QR code (A-02, D-134) belongs to:
/// the store itself, or one of its branches. String-stored like every Store
/// enum (STR-DB-001).</summary>
public enum StoreQrScope { Store, Branch }

/// <summary>The lifecycle of one issued store/branch QR code (A-02): Active
/// from issue until Revoked — rotation is not a third state (a rotated
/// predecessor is Revoked with RevocationReason "rotated"). No expiry.</summary>
public enum StoreQrStatus { Active, Revoked }

/// <summary>
/// The metadata of one store/branch QR code (A-02, PRD §2.2). NEVER carries
/// the token or its hash: the raw token is disclosed exactly once, in
/// <see cref="IssueStoreQrResult"/>, and cannot be re-read — a lost token
/// (or a lost print) is recovered by rotation, never by re-reading.
/// RevocationReason is a closed, server-set value ("rotated", "revoked",
/// "store_closed", "branch_closed"), never client input.
/// </summary>
public sealed record StoreQrDto(Guid Id, StoreQrScope Scope, Guid StoreId, Guid? BranchId,
    StoreQrStatus Status, DateTime CreatedAtUtc, DateTime? RevokedAtUtc, string? RevocationReason);

/// <summary>
/// The result of issuing (or rotating) a store/branch QR code: the new
/// code's metadata plus the RAW TOKEN, disclosed here and nowhere else,
/// exactly once (43-char base64url; only its SHA-256 hash is stored).
/// Issue and rotate are ONE operation: with no live code it issues; with a
/// live code it revokes that code as "rotated" and issues the new one in
/// the same save — no grace window.
/// </summary>
public sealed record IssueStoreQrResult(StoreQrDto Qr, string RawToken);

/// <summary>Optional operator note for a store/branch QR revocation,
/// recorded on the AUDIT row only. The QR row's own RevocationReason stays
/// the closed server value "revoked" — client text never lands on it.</summary>
public sealed record RevokeStoreQrRequest(string? Reason = null);

/// <summary>
/// The verified context a valid store/branch QR token resolves to (A-02):
/// the chain token → store (→ branch), every link checked against its
/// parent. TRUSTED-INTERNAL ONLY (STR-SEC-017), with the same sanctioned
/// exception as <see cref="TableContextDto"/>: the sole input is the token
/// itself, an opaque possession pointer, so no request data can steer its
/// scope. The DTO carries ids and display names for trusted consumers and
/// NEVER the token or its hash. The public resolve endpoint projects ONLY
/// a redirect Location from it — no body DTO is ever projected anonymously.
///
/// Resolution requires: the code Active, the pairing intact (a store-scope
/// row carries no BranchId; a branch-scope row's branch belongs to the
/// row's store), the branch Active (branch scope), the store Active, and
/// the tenant Active (T-3) — every failure answers the same null (no
/// validity oracle). Deliberately NOT legs: no entitlement of any kind, no
/// IsPublic (the storefront gate decides visibility AFTER the redirect),
/// no hours/availability.
/// </summary>
public sealed record StoreQrContextDto(Guid TenantId, Guid StoreId, string StoreSlug, string StoreName,
    Guid? BranchId, string? BranchCode, string? BranchName, StoreQrScope Scope);

/// <summary>
/// Store/branch QR resolution for the anonymous resolve surface (A-02):
/// given the raw token from a scanned store/branch QR code, answer the
/// verified context or null. EVERY rejection — malformed token, unknown
/// hash, revoked/rotated code, pairing mismatch, non-Active branch,
/// non-Active store, suspended tenant — answers the same null. Checks run
/// cheap-first: a malformed token costs zero queries. Nothing is cached in
/// either direction. Registered as its own scoped interface
/// (ITableContextResolver precedent) so an anonymous handler can be handed
/// ONLY this surface.
/// </summary>
public interface IStoreQrResolver
{
    Task<StoreQrContextDto?> ResolveStoreQrAsync(string? token, CancellationToken ct = default);
}

/// <summary>
/// The verified table context a valid table QR token resolves to (ST-08,
/// STR-INT-006): the chain slug → store → branch → table, every link checked
/// against its parent (STR-SEC-003). TRUSTED-INTERNAL ONLY, on the same terms as
/// the other resolver contracts (STR-SEC-017) with one named, sanctioned
/// exception: this surface's sole input is the token itself — an opaque
/// possession credential, not an identifier — so no request data can steer its
/// scope; the token IS the association. The DTO carries ids and display names
/// for trusted consumers (Order, storefront composition) and NEVER the token,
/// its hash, entitlement legs, actor ids, audit data or contact numbers. An
/// outward-facing surface must project only the display fields it needs (the
/// anonymous validate endpoint projects names + slug, no ids).
///
/// Resolution is CONTEXT ONLY: it answers "where am I" — never "may I order
/// now". Hours/availability are deliberately NOT a resolution failure (a valid
/// code scanned at a closed hour still resolves; the consumer composes the
/// ST-07 eligibility verdict for the open/closed leg). What resolution DOES
/// require, per STR-FR-022: the code Active, the table active, the branch
/// Active with dine-in CONFIGURED, the store Active, the tenant Active (T-3),
/// and the ordering.dine_in entitlement present — every failure answers null,
/// indistinguishable from an unknown token (no validity oracle, OD-10 (a)).
/// </summary>
public sealed record TableContextDto(Guid TenantId, Guid StoreId, string StoreSlug, string StoreName,
    Guid BranchId, string BranchCode, string BranchName,
    Guid TableId, string TableName, Guid? SectionId, string? SectionName,
    // S-5: store.digital_menu entitlement composed by Store (fail-closed
    // default) so Orders can gate the anonymous QR plane without reading
    // entitlements itself. Staff placement never consults it.
    bool DigitalMenuEnabled = false,
    // Dine-in verification (2026-12-16): the branch's full area +
    // policy, composed by Store for the placement evaluator and the
    // validate summary projection (which exposes policy/areaMode/
    // maxAccuracyMeters only — geometry never leaves this trusted
    // shape). Null = no row saved = disabled + qr_only.
    BranchDineInVerificationDto? Verification = null,
    // Table ordering pause (2027-01-02), appended: a paused table still
    // RESOLVES (menu and bill stay visible — pause is not a resolution
    // failure and never counts as a failed QR attempt); Orders refuses
    // new guest order/session creation while it is set.
    bool OrderingPaused = false);

/// <summary>
/// Table-context resolution for other modules (ST-08): given the raw token from
/// a scanned table QR code, answer the verified table context or null. EVERY
/// rejection — malformed token, unknown hash, revoked/rotated code, inactive
/// table, non-Active branch, non-Active store, suspended tenant, dine-in not
/// configured, dine-in not entitled — answers the same null, so no caller (and
/// no attacker behind a caller) can distinguish why a code failed. Checks run
/// cheap-first (STR-NFR-002): a malformed token costs zero queries, an unknown
/// token exactly one indexed lookup, the entitlement read comes last. Nothing
/// is cached in either direction — a cached validation could resurrect a
/// revoked code inside its TTL.
/// </summary>
public interface ITableContextResolver
{
    Task<TableContextDto?> ResolveTableContextAsync(string? token, CancellationToken ct = default);
}

/// <summary>
/// The public availability shape (ST-09): the ST-06 verdict with the branch id
/// stripped — <see cref="BranchAvailabilityDto"/> is a trusted-internal shape
/// (it carries the branch Guid), so the public surface projects its own. Same
/// semantics as the verdict it is projected from: IsOpen at the evaluated
/// instant, today's branch-local intervals for display, NextOpeningUtc only
/// while closed, NextClosingUtc only while open.
/// </summary>
/// <summary>E-10: one upcoming special date on the public surface —
/// date, closed marker or replacement intervals. Deliberately NOT
/// BranchSpecialDateHoursDto: that shape carries the operator Reason,
/// which must never travel publicly, not even as a null key.</summary>
public sealed record StorePublicSpecialDateDto(DateOnly Date, bool IsClosed,
    IReadOnlyList<BranchHoursIntervalDto> Intervals);

public sealed record StorePublicAvailabilityDto(bool IsOpen,
    IReadOnlyList<BranchHoursIntervalDto> TodayIntervals, DateTime? NextOpeningUtc, DateTime? NextClosingUtc,
    // E-10 additive, mirroring BranchAvailabilityDto: special-date effect
    // on today (never the operator Reason) + live overnight spill, so the
    // public timetable/status can tell the same truth as the verdict.
    bool TodayHasSpecialHours = false, bool OpenFromPreviousDay = false,
    BranchHoursIntervalDto? CurrentInterval = null,
    StorePublicSpecialDateDto? UpcomingSpecial = null,
    // OB-14, appended: the branch is manually paused (owner lever) —
    // customers see "paused, back at …" instead of a bare closed.
    // PausedUntilUtc null while paused = no stated resume time.
    bool IsPaused = false, DateTime? PausedUntilUtc = null);

/// <summary>
/// One weekday of a branch's REGULAR weekly schedule on the public surface
/// (GloriaFood mission 2026-12-13): the weekday, whether the branch is
/// closed that day, and the day's open intervals in branch-local wall time
/// (same interval semantics as <see cref="BranchHoursIntervalDto"/>:
/// open-inclusive / close-exclusive, closesAt earlier than opensAt =
/// overnight past midnight). Day serializes as the DayOfWeek number
/// (Sunday=0 … Saturday=6), exactly as the owner hours DTO carries it.
/// IsClosed is explicit — a closed day is present with IsClosed=true and
/// no intervals, never omitted — so a weekly table renders from the list
/// alone with no absence-means-closed inference.
/// </summary>
public sealed record StorePublicDayHoursDto(DayOfWeek Day, bool IsClosed,
    IReadOnlyList<BranchHoursIntervalDto> Intervals);

/// <summary>
/// A branch's regular weekly opening hours on the public surface
/// (GloriaFood mission 2026-12-13): the branch's stored IANA timezone —
/// the zone every wall time in Days (and in Availability.TodayIntervals)
/// is read in, projected as stored, never converted — and exactly seven
/// day entries, Monday first. This is the REGULAR week only: special-date
/// override rows (holidays, Ramadan hours) are not projected as rows;
/// whether the branch is open right now, today's effective intervals,
/// today's special-date effect and the next opening/closing remain the
/// Availability verdict's alone, and a special date can make today differ
/// from this table (consumers replace/annotate the Today row from the
/// verdict — E-10). Display only — ordering eligibility is re-composed
/// server-side at placement.
/// </summary>
public sealed record StorePublicWeeklyHoursDto(string Timezone,
    IReadOnlyList<StorePublicDayHoursDto> Days);

/// <summary>
/// A branch's public channel picture (ST-09): ELIGIBILITY booleans only — for
/// each channel, the composed verdict entitled ∧ configured ∧ open (delivery
/// also ∧ cash-on-delivery on ∧ an active delivery area, E-03/E-04 — the legs
/// quote/placement always enforce, so the flag never advertises a delivery
/// every order is refused on), projected
/// as the single boolean a customer surface may act on (D-051(g)). The legs
/// never travel: there is no IsEntitled, no IsConfigured, no plan data here,
/// so a downgrade and a never-configured channel are indistinguishable
/// publicly — both simply read false.
/// </summary>
public sealed record StorePublicChannelsDto(bool DineIn, bool Takeaway, bool WhatsAppOrdering, bool Delivery);

/// <summary>
/// A branch's public payment-method picture (D-149): cash at counter and
/// cash on delivery only; no manual-transfer/online payment.
/// </summary>
public sealed record StorePublicPaymentMethodsDto(bool CashAtCounter, bool CashOnDelivery);

/// <summary>One active delivery area on the public surface: plain name,
/// shape ("polygon" drawn ring / "circle" distance around the branch
/// pin), and its geometry. No Guid — public allow-list discipline.</summary>
public sealed record StorePublicDeliveryZoneDto(string Name, string ShapeType,
    IReadOnlyList<GeoPointDto>? Polygon, decimal? RadiusKm);

/// <summary>
/// One branch on the public surface (ST-09, §D.10 allow-list): name, public
/// code (the branch's identity under the store slug, D-049 — a code, not an
/// id), main flag, the structured public address, the location marker, the
/// branch's OWN public contacts (Q-10e: Phone/WhatsAppNumber are the
/// branch's published copies only, null when the branch has none; there
/// is NO store fallback in this projection, the store's numbers travel
/// separately on the profile. A surface that wants to offer the shop
/// number for a branch without one must fall back to the profile's store
/// contacts itself and label it as the shop's), the availability
/// projection and the channel eligibility
/// projection. There is deliberately NO Guid anywhere in this record: no
/// branch id, no store id, no tenant id.
/// </summary>
public sealed record StorePublicBranchDto(string Name, string Code, bool IsMain,
    StoreBranchAddressDto Address, decimal? Latitude, decimal? Longitude,
    string? Phone, string? WhatsAppNumber,
    StorePublicAvailabilityDto Availability, StorePublicChannelsDto Channels,
    // D-125 (B-08): the branch's delivery economics, appended at the end —
    // the flat delivery fee a Delivery order will be charged and the
    // service-area radius (null = no live circle area; with no polygon
    // either, delivery fails closed — never address-only/unlimited),
    // projected from the Delivery module's settings row — the
    // same source Orders quotes from, so
    // the fee shown is the fee charged. DISPLAY ONLY: placement stays
    // server-priced and never trusts a client-computed figure.
    decimal DeliveryFeeAmount = 0m, decimal? DeliveryRadiusKm = null,
    // D-146B: the branch's accepted payment methods, appended at the end
    // (the delivery-economics precedent). Null only on constructions that
    // predate the projection; the resolver always populates it.
    StorePublicPaymentMethodsDto? PaymentMethods = null,
    // B9: delivery service-area shape, appended — same shape as the staff
    // delivery settings DTO (DeliveryAreaTypes + [lat,lng] ring) so checkout can
    // validate-first instead of discovering out-of-area only at placement.
    // The ring is the branch's published delivery area (no private data);
    // projected only in polygon mode, null in radius mode.
    string DeliveryAreaType = "radius", IReadOnlyList<GeoPointDto>? DeliveryPolygon = null,
    // Multiple delivery zones: the branch's ACTIVE areas for checkout
    // coverage (name + shape + geometry only — no ids on the public
    // surface). Null = no zones saved (legacy single-area fields above
    // decide, and no legacy geometry = delivery unavailable); empty =
    // zones saved but every one off (fail closed — the legacy fields
    // must NOT be resurrected). Polygon rings are [lat, lng] pairs
    // (GeoPointDto's converter pins that wire shape).
    IReadOnlyList<StorePublicDeliveryZoneDto>? DeliveryZones = null,
    // GloriaFood mission 2026-12-13: the regular weekly opening-hours
    // table, appended at the end (the delivery-economics precedent). Null
    // only on constructions that predate the projection; the resolver
    // always populates it (seven days, closed days explicit).
    StorePublicWeeklyHoursDto? WeeklyHours = null,
    // Q-02 (L1-15/D-171): WhatsApp HANDOFF eligibility for a placed
    // order — entitled (ordering.whatsapp) + branch configured,
    // deliberately WITHOUT the open leg Channels.WhatsAppOrdering
    // carries: a customer who ordered before closing still sends
    // the handoff after closing. One composed boolean, legs never
    // travel (the Channels discipline). Default false fail-closed.
    bool WhatsAppHandoffEnabled = false,
    // Store customization Phase 0 (2026-12-21): the branch's OWN public
    // email copy joins the allow-list (collected for years, never
    // projected). Null when the branch has none; no store fallback.
    string? Email = null,
    // Delivery-channel pause (2027-01-02), appended to the allow-list:
    // true = "Delivery paused — pickup available"; Channels.Delivery
    // already reads false while paused.
    bool DeliveryPaused = false);

/// <summary>
/// The store's public profile (ST-09, §D.10 allow-list, STR-SEC-010): built by
/// explicit projection from the enumerated allow-list and NOTHING else — the
/// store's display name, business type, descriptions, logo/cover URL
/// references, public phone/WhatsApp, website, the canonical slug (an alias
/// used to reach the profile resolves to the store, and this is the slug the
/// store answers to now), the digital-menu entitlement projected as one
/// visibility boolean, and the public branch list (Active branches only,
/// main first). The allow-list is literal: even fields that are public in
/// spirit — its default locale — are NOT in
/// §D.10's enumeration and are not projected; adding one means amending the
/// allow-list and its field-set test together. Store customization
/// Phase 0+1 (2026-12-21) amended it for the store email, social links,
/// the live announcement line and cover visibility (appended fields).
/// Q-16 (L10-10) amended the
/// allow-list for the store currency alone (display seam: prices must be
/// statable before a menu exists; still PKR-only). Never present: tenant/store/
/// branch Guids, lifecycle state, audit or actor data, entitlement legs or
/// plan data, token material, the owner's login/billing mobile (the numbers
/// here are the store's own PUBLIC copies, published deliberately via
/// IsPublic). The profile carries NO menu data: composition with Catalog
/// happens above Store (STR-FR-025).
/// </summary>
public sealed record StorePublicProfileDto(string Slug, string Name, StoreBusinessType? BusinessType,
    string? DescriptionShort, string? DescriptionFull, string? LogoUrl, string? CoverUrl,
    string? Phone, string? WhatsAppNumber, string? WebsiteUrl,
    bool DigitalMenuEnabled,
    IReadOnlyList<StorePublicBranchDto> Branches,
    // D-125 (B-08): the store-wide tax rate, appended at the end — the same
    // rate Orders snapshots onto every order at placement, projected so a
    // customer can see the tax that will apply BEFORE ordering. Display
    // only, like the branch fee/radius beside it.
    decimal TaxRatePercent = 0m,
    // Completion program (A5a): the store's PUBLISHED storefront theme
    // config, appended at the end — the only theme state the public
    // surface may ever carry. The DRAFT is never projected here (or
    // anywhere anonymous): an unpublished edit must not leak to
    // customers. Null when the store has never published a config (the
    // storefront renders its built-in default look).
    StorefrontThemeConfig? Theme = null,
    // Integration lane 2026-12-10 (live-found): the service-charge rate
    // joins the allow-list on the tax rate's precedent (D-125). Orders
    // charges it on EVERY order type, but the profile never projected
    // it, so the storefront checkout estimate omitted it and every
    // placement from a service-charging shop was refused
    // orders.price_changed. Display only; placement stays server-priced.
    decimal ServiceChargeRatePercent = 0m,
    // Q-16 (L10-10): the store's currency, appended — the display seam
    // so the storefront states prices in the store's currency (still
    // PKR-only) instead of assuming it. Default keeps older
    // constructions honest.
    string Currency = "PKR",
    bool HasPublishedPrivacyPolicy = false,
    bool HasPublishedOrderingTerms = false,
    // Store customization Phase 0+1 (2026-12-21) allow-list amendment:
    // the store's public email, its social identity links (only the
    // ones the owner filled), the announcement line ONLY while it is
    // switched on and not past its auto-off instant (the server
    // evaluates expiry — a disabled/expired announcement projects
    // null, and the switch/expiry themselves never travel), and cover
    // visibility beside the cover picture it governs.
    string? Email = null,
    string? FacebookUrl = null, string? InstagramUrl = null,
    string? TiktokUrl = null, string? YoutubeUrl = null,
    string? AnnouncementText = null, bool ShowCover = true);

public enum CustomerPolicyKind { PrivacyPolicy = 0, OrderingTerms = 1 }

/// <summary>Trusted internal read of the CURRENT published policy (the
/// StoreCustomerPolicy.CurrentVersionId pointer target — never merely the
/// latest version row, so unpublish/restore are honoured). Carries the
/// internal VersionId for the order consent snapshot; this DTO must never
/// be returned on a public/customer surface (use
/// <see cref="PublicCustomerPolicyDto"/> there).</summary>
public sealed record PublishedCustomerPolicyDto(Guid VersionId, CustomerPolicyKind Kind,
    int Version, string Content, string ContentSha256, DateTime PublishedAtUtc);

/// <summary>The public slug policy read: published content only, no
/// internal ids (consent reset keys on ContentSha256).</summary>
public sealed record PublicCustomerPolicyDto(CustomerPolicyKind Kind,
    int Version, string Content, string ContentSha256, DateTime PublishedAtUtc);

/// <summary>Management view of the currently published version (pointer
/// target), or null when nothing is published / it was unpublished.</summary>
public sealed record CustomerPolicyPublishedDto(int Version, string Content,
    string ContentSha256, DateTime PublishedAtUtc);

/// <summary>One immutable published version in the management history,
/// newest first. IsCurrent marks the pointer target (at most one).</summary>
public sealed record CustomerPolicyHistoryEntryDto(int Version, string ContentSha256,
    DateTime PublishedAtUtc, bool IsCurrent);

/// <summary>Management document for one kind. DraftConcurrencyStamp is
/// always a string: the draft row's stamp, or the all-zero Guid string
/// when no draft row exists yet — send it back as ExpectedConcurrencyStamp
/// on draft-save/publish to get a 409 store.policy_conflict instead of
/// silently overwriting another manager's save. HasDraftChanges is true
/// when the (trimmed) draft differs from the current published content,
/// including a non-empty draft with nothing published.</summary>
public sealed record CustomerPolicyDocumentDto(CustomerPolicyKind Kind, string? DraftContent,
    DateTime? DraftUpdatedAtUtc, CustomerPolicyPublishedDto? Published,
    string DraftConcurrencyStamp, bool HasDraftChanges,
    IReadOnlyList<CustomerPolicyHistoryEntryDto> History);

public sealed record CustomerPoliciesManagementDto(CustomerPolicyDocumentDto PrivacyPolicy,
    CustomerPolicyDocumentDto OrderingTerms);

public sealed record SaveCustomerPolicyDraftRequest(string Content,
    string? ExpectedConcurrencyStamp = null);

public sealed record PublishCustomerPolicyRequest(string? ExpectedConcurrencyStamp = null);

/// <summary>Publish outcome. Unchanged=true is the identical-content
/// no-op: the draft already equals the current published text, so no new
/// version was minted and DraftConcurrencyStamp is unchanged. Otherwise
/// Version is the new immutable version and the stamp has rotated.</summary>
public sealed record PublishCustomerPolicyResultDto(CustomerPolicyKind Kind, int Version,
    string Content, string ContentSha256, DateTime PublishedAtUtc, bool Unchanged,
    string DraftConcurrencyStamp);

public sealed record RestoreCustomerPolicyRequest(int Version);

/// <summary>Management read of one historical version's full content.</summary>
public sealed record CustomerPolicyVersionDto(CustomerPolicyKind Kind, int Version,
    string Content, string ContentSha256, DateTime PublishedAtUtc, bool IsCurrent);

/// <summary>PostgreSQL advisory-lock key serializing customer-policy
/// publication changes (publish/unpublish/restore in Store) against
/// order placement's consent re-read (Orders), per store and kind.
/// Both sides must take it inside their transaction.</summary>
public static class CustomerPolicyLockKeys
{
    public static string ForStore(Guid storeId, CustomerPolicyKind kind)
        => $"store:customer-policy:{storeId:N}:{kind}";
}

/// <summary>
/// The public profile surface (ST-09, STR-INT-006): the ONE Store contract an
/// anonymous handler may be handed. Unlike the trusted resolvers beside it
/// (STR-SEC-017), its inputs are exactly what an anonymous request carries —
/// a public slug and, for the branch page, a public branch code — and its
/// outputs are the allow-listed public DTOs above, so no caller of this
/// surface can reach an internal id, an entitlement leg or another store's
/// data through it. Registered as its own scoped interface, like
/// <see cref="ITableContextResolver"/>, so endpoint wiring can hand an
/// anonymous handler only this.
///
/// VISIBILITY (STR-FR-027, the pinned truth table): a store resolves publicly
/// ONLY when it is Active AND IsPublic AND its tenant is Active (T-3). Every
/// other state — unknown slug, malformed slug, Draft, Suspended, Closed,
/// Active-but-not-public, suspended tenant, tenant checker unwired or
/// throwing — answers the SAME null, so the surface is no existence oracle.
/// A slug ALIAS resolves to its store on the same terms (printed links
/// survive a rename, STR-FR-004); an alias of a non-public store answers the
/// same null as any other hidden state. An Active public store with zero
/// Active branches still resolves, with an empty branch list (STR-FR-008:
/// the business has not vanished; it currently has no open branch). The
/// instant is supplied by the caller, like every resolver contract here.
/// Nothing is cached (STR-NFR-004): a cached answer could keep serving a
/// suspended store or a stale open verdict.
/// </summary>
public interface IStorePublicProfile
{
    /// <summary>The full public profile for a slug (current or alias), or the
    /// one generic null when the store is not publicly visible.</summary>
    Task<StorePublicProfileDto?> GetPublicProfileAsync(string? slug, DateTime utcInstant, CancellationToken ct = default);

    /// <summary>The public branch list for a slug: null when the store is not
    /// publicly visible (the same generic outcome as the profile), otherwise
    /// the Active branches' public projections — possibly an empty list.</summary>
    Task<IReadOnlyList<StorePublicBranchDto>?> GetPublicBranchesAsync(string? slug, DateTime utcInstant, CancellationToken ct = default);

    /// <summary>One branch's public projection under a store slug, addressed by
    /// its public code: null for a non-visible store, an unknown code, a
    /// malformed code, or a branch that is not Active — indistinguishably.</summary>
    Task<StorePublicBranchDto?> GetPublicBranchAsync(string? slug, string? branchCode, DateTime utcInstant, CancellationToken ct = default);

    Task<PublicCustomerPolicyDto?> GetPublishedCustomerPolicyAsync(string? slug,
        CustomerPolicyKind kind, DateTime utcInstant, CancellationToken ct = default);
}

/// <summary>Trusted internal reader used by Orders to resolve the current
/// published Ordering Terms for a store; no client-selected version is accepted.
/// The kind-general read serves the table-QR plane (validate exposure +
/// POST /qr/table/policy): tenant/store ids MUST come from the token-resolved
/// table context, never from request data (STR-SEC-017), and callers must
/// project the result without VersionId or any other internal Guid.</summary>
public interface IStorePublishedOrderingTermsReader
{
    Task<PublishedCustomerPolicyDto?> GetPublishedOrderingTermsAsync(Guid tenantId, Guid storeId,
        CancellationToken ct = default);

    /// <summary>The current published policy of one kind for exactly this
    /// tenant's store, or null when none is published (an undefined kind
    /// also answers null). The CurrentVersionId pointer decides what is
    /// current (unpublished/restored states honoured); drafts never read.</summary>
    Task<PublishedCustomerPolicyDto?> GetPublishedCustomerPolicyByStoreAsync(Guid tenantId, Guid storeId,
        CustomerPolicyKind kind, CancellationToken ct = default);
}

/// <summary>
/// The internal identity of a publicly visible store, for composition code
/// (Catalog's public menu): ids and tenant — deliberately NOT part of the
/// anonymous DTO surface (the ST-09 DTOs carry no Guids by design). Reachable
/// only through <see cref="IStorePublicLookup"/>, which applies the STR-FR-027
/// visibility truth table before answering, so an id handed out here always
/// names a store that may be served publicly right now.
/// </summary>
public sealed record StorePublicIdentity(Guid StoreId, Guid TenantId, string Slug, string Name,
    // S-5: as TableContextDto.DigitalMenuEnabled — public placement gate.
    bool DigitalMenuEnabled = false);

/// <summary>The internal identity of one Active branch of a publicly visible
/// store, addressed by its public code under the store's slug.</summary>
public sealed record StorePublicBranchIdentity(Guid BranchId, string Code, string Name, bool IsMain, string Timezone,
    // FA-RW-08: configured channel legs, appended so the main-branch
    // placement route can count branches eligible for the requested
    // order type. Trusted server code only, like the rest of this
    // identity; defaults keep older constructions compiling (a branch
    // with no legs stated is eligible for nothing — fail closed).
    // Populated by GetPublicBranchIdentitiesAsync, the one read that
    // needs them; single-branch identities leave them false.
    bool DineInEnabled = false, bool TakeawayEnabled = false, bool DeliveryEnabled = false);

/// <summary>
/// The composition lookup beside <see cref="IStorePublicProfile"/> (Catalog
/// Phase 4, CAT-09): the public DTOs carry no ids by design, yet composition
/// code serving a slug-addressed surface needs the store's and branch's
/// identities to read its OWN module's data. This contract supplies exactly
/// that, under the same visibility discipline: the store resolves ONLY when
/// Active AND IsPublic AND its tenant is Active (STR-FR-027), and every other
/// state answers the same null — no existence oracle. Callers are trusted
/// server code (Integration endpoints, Catalog's resolver); the identities
/// returned must never be projected into an anonymous response.
/// </summary>
/// <summary>One branch on the receipt identity below: internal id + public
/// code + resolved public WhatsApp number. Trusted server code only.</summary>
public sealed record StoreReceiptBranchIdentity(Guid BranchId, string Code, string Name,
    string? WhatsAppNumber,
    // Q-02 (L1-15/D-171): the branch's WhatsApp-ordering CONFIGURED
    // leg, appended so the handoff endpoint can gate on
    // configured + ordering.whatsapp entitlement. Default false:
    // an identity that does not state it mints no handoff.
    bool WhatsAppOrderingEnabled = false);

/// <summary>
/// B9: the store identity behind a slug for RECEIPT access only. Unlike the
/// public profile/lookup, IsPublic (and store/tenant lifecycle) do NOT gate
/// this read: a customer who already placed an order keeps their receipt
/// (order number + matching phone is the proof, enforced by Orders) even
/// after the store goes unpublic. Storefront browsing stays gated by
/// IStorePublicProfile. Callers are trusted server code and must never
/// project this identity into an anonymous response except the receipt /
/// WhatsApp link the phone-proof holder already earned.
/// </summary>
public sealed record StoreReceiptIdentity(Guid StoreId, Guid TenantId, string Slug, string Name,
    string? WhatsAppNumber, IReadOnlyList<StoreReceiptBranchIdentity> Branches);

public interface IStorePublicLookup
{
    /// <summary>The identity of the publicly visible store behind a slug
    /// (current or alias), or null when the store is not publicly visible.</summary>
    Task<StorePublicIdentity?> GetPublicStoreAsync(string? slug, CancellationToken ct = default);

    /// <summary>The identity of one Active branch of the publicly visible store
    /// behind a slug, addressed by its public code; null indistinguishably for
    /// a hidden store, an unknown or malformed code, or a non-Active branch.</summary>
    Task<StorePublicBranchIdentity?> GetPublicBranchIdentityAsync(string? slug, string? branchCode, CancellationToken ct = default);

    /// <summary>The identity of the publicly visible store's MAIN branch
    /// (D-125, B-10): the branch the set-main operation designated, when it
    /// is Active. Null indistinguishably for a hidden store or a store with
    /// no Active main branch — the caller (Orders' default-branch route)
    /// answers its one generic refusal either way.</summary>
    Task<StorePublicBranchIdentity?> GetPublicMainBranchIdentityAsync(string? slug, CancellationToken ct = default);

    /// <summary>FA-RW-08: every Active branch identity of the publicly
    /// visible store (same visibility gate), so the main-branch placement
    /// route can refuse to guess a branch when more than one branch is
    /// eligible for the order type — mandatory city/branch selection
    /// (D-159) must not be bypassable through the short route. Null for
    /// a non-visible store; default null so compositions that do not
    /// implement it fail closed on that route.</summary>
    Task<IReadOnlyList<StorePublicBranchIdentity>?> GetPublicBranchIdentitiesAsync(string? slug, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StorePublicBranchIdentity>?>(null);

    /// <summary>B9 receipt-only identity (see StoreReceiptIdentity): slug or
    /// alias resolves regardless of IsPublic; null only for an unknown or
    /// malformed slug. Default null so existing compositions fail closed.</summary>
    Task<StoreReceiptIdentity?> GetStoreForReceiptAsync(string? slug, CancellationToken ct = default)
        => Task.FromResult<StoreReceiptIdentity?>(null);
}

/// <summary>
/// One storefront theme configuration (completion program, A5a; store
/// customization Phase 0+1, 2026-12-21): a closed, allow-listed design
/// choice set — NEVER arbitrary CSS, JS, hex colours, fonts or markup.
/// The template names one of the storefront's curated layouts; the
/// colours name contrast-verified palette entries; ShowHours/ShowAbout
/// toggle whole sections; SectionOrder orders the two sections whose
/// order the storefront genuinely renders (menu and about — the former
/// hours/branches/contact positions and the showBranches switch were
/// stored fiction with no consumer and are removed from the contract;
/// old stored JSON carrying them still parses, the extra members are
/// ignored and the inert positions filtered). Cover visibility is NOT
/// here any more: it lives with the cover picture on the branding
/// replace (immediate, ungated, like the image itself).
/// V is the config schema version (1). Readers tolerate unknown future
/// members and missing optional members per-field: a future field must
/// never silently reset a shop's theme to the default look. Every value
/// is validated against <see cref="StorefrontThemeRules"/> at the
/// service boundary on WRITE; anything outside the allow-list is a
/// canonical store.validation error.
/// </summary>
public sealed record StorefrontThemeConfig(string Template = "modern",
    string PrimaryColor = "green", string AccentColor = "saffron-dark",
    bool ShowHours = true, bool ShowAbout = true,
    IReadOnlyList<string>? SectionOrder = null, int V = 1)
{
    /// <summary>The order every reader falls back to when a stored or
    /// supplied config lists no sections.</summary>
    public static readonly IReadOnlyList<string> DefaultSectionOrder = new[] { "menu", "about" };
}

/// <summary>
/// The theme allow-list and its one validation funnel (A5a): the sets
/// below are the COMPLETE design vocabulary a tenant may choose from.
/// Validation is total and side-effect-free. Matching is
/// case-insensitive and the service stores the normalized (lowercase)
/// form. SectionOrder entries must be distinct members of
/// <see cref="Sections"/> (menu/about only — the truthful set); an
/// omitted/empty order defaults to menu/about (optional-member
/// tolerance, Phase 0) instead of failing or resetting the theme.
/// </summary>
public static class StorefrontThemeRules
{
    /// <summary>The only config schema version this build writes.</summary>
    public const int CurrentVersion = 1;

    public static readonly IReadOnlySet<string> Templates =
        new HashSet<string>(StringComparer.Ordinal) { "classic", "modern" };

    // Phase 1 (2026-12-21): navy/plum/rust/olive join the curated,
    // contrast-measured palette (FE tokens carry the AA ratios).
    public static readonly IReadOnlySet<string> Colors =
        new HashSet<string>(StringComparer.Ordinal)
        { "green", "teal", "maroon", "charcoal", "saffron-dark", "navy", "plum", "rust", "olive" };

    public static readonly IReadOnlySet<string> Sections =
        new HashSet<string>(StringComparer.Ordinal) { "menu", "about" };

    private const string ColorList = "green, teal, maroon, charcoal, saffron-dark, navy, plum, rust, olive";

    /// <summary>Returns the config with every value normalized to its
    /// canonical lowercase spelling and V stamped to the current
    /// version. Callers validate first.</summary>
    public static StorefrontThemeConfig Normalize(StorefrontThemeConfig config) => new(
        NormalizeValue(config.Template), NormalizeValue(config.PrimaryColor), NormalizeValue(config.AccentColor),
        config.ShowHours, config.ShowAbout,
        config.SectionOrder is { Count: > 0 }
            ? config.SectionOrder.Select(NormalizeValue).ToArray()
            : StorefrontThemeConfig.DefaultSectionOrder,
        CurrentVersion);

    private static string NormalizeValue(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;

    /// <summary>The first allow-list violation, or null when the config
    /// is fully inside the vocabulary.</summary>
    public static string? Validate(StorefrontThemeConfig? config)
    {
        if (config is null) return "A theme configuration is required.";
        if (config.V is not (0 or CurrentVersion))
            return "This shop look was saved by a newer version. Please refresh and try again.";
        var normalized = Normalize(config);
        if (!Templates.Contains(normalized.Template))
            return "The theme template must be one of: classic, modern.";
        if (!Colors.Contains(normalized.PrimaryColor))
            return $"The primary colour must be one of: {ColorList}.";
        if (!Colors.Contains(normalized.AccentColor))
            return $"The accent colour must be one of: {ColorList}.";
        // An omitted/empty order is an optional member: Normalize
        // fills the default menu/about order (Phase 0 tolerance).
        if (config.SectionOrder is { Count: > 0 } && config.SectionOrder.Count > Sections.Count)
            return "The section order may list each section at most once.";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in normalized.SectionOrder!)
        {
            if (!Sections.Contains(section))
                return "The section order may only contain: menu, about.";
            if (!seen.Add(section))
                return "The section order may list each section at most once.";
        }
        return null;
    }
}

/// <summary>
/// Social identity links (store customization Phase 1, 2026-12-21):
/// optional, ungated, domain-validated. Each link must be an https URL
/// on its own platform's host (the bare domain or a subdomain such as
/// www/m) naming a page/profile path — never another site, never a
/// lookalike host, never credentials or a custom port. Blank clears.
/// </summary>
public static class StoreSocialLinkRules
{
    public const int MaxLength = 500;

    public static string? Validate(string? facebookUrl, string? instagramUrl,
        string? tiktokUrl, string? youtubeUrl)
        => ValidateOne(facebookUrl, "Facebook", "facebook.com")
           ?? ValidateOne(instagramUrl, "Instagram", "instagram.com")
           ?? ValidateOne(tiktokUrl, "TikTok", "tiktok.com")
           // youtu.be is YouTube's own short host (the frontend already
           // allowed it; parity — a shared video/channel link pasted
           // from the app must not be refused here).
           ?? ValidateOne(youtubeUrl, "YouTube", "youtube.com", "youtu.be");

    private static string? ValidateOne(string? value, string label, params string[] domains)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim();
        var message = $"The {label} link must be a link to your {label} page, like https://www.{domains[0]}/yourshop.";
        if (clean.Length > MaxLength) return message;
        if (!Uri.TryCreate(clean, UriKind.Absolute, out var uri)) return message;
        if (uri.Scheme != Uri.UriSchemeHttps) return message;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) return message;
        var host = uri.Host.ToLowerInvariant();
        if (!domains.Any(domain => host == domain
                || host.EndsWith("." + domain, StringComparison.Ordinal))) return message;
        // A bare platform homepage names no shop; require a page path
        // (a query-only profile link such as facebook.com/profile.php
        // still carries that path).
        if (uri.AbsolutePath is "/" or "") return message;
        return null;
    }
}

/// <summary>The customer announcement line (Phase 1): one short plain
/// message, at most 80 characters. The switch and auto-off instant are
/// evaluated server-side for the public projection.</summary>
public static class StoreAnnouncementRules
{
    public const int MaxLength = 80;

    public static string? Validate(string? text, bool enabled)
    {
        var clean = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        if (clean is { Length: > MaxLength })
            return $"The message for customers must be at most {MaxLength} characters.";
        if (enabled && clean is null)
            return "Write the message for customers first, then switch it on.";
        return null;
    }

    /// <summary>The line customers may see at an instant: the trimmed
    /// text only while switched on and before the auto-off instant
    /// (at the instant itself it is already off); otherwise null.</summary>
    public static string? LiveText(string? text, bool enabled, DateTime? endsAtUtc, DateTime utcInstant)
    {
        if (!enabled || string.IsNullOrWhiteSpace(text)) return null;
        if (endsAtUtc is { } ends && utcInstant >= ends) return null;
        return text.Trim();
    }
}

/// <summary>
/// The tenant-plane read of the store's theme state (A5a): the working
/// DRAFT and the live PUBLISHED config side by side (either may be null —
/// no config row exists until the first draft save), the last change
/// instant, and — Phase 0 (2026-12-21) — the draft/publish timestamps,
/// the previously published config (one step of history, kept so the
/// owner can see what the look was before the last publish) and the
/// row's concurrency stamp for stale-save refusal. Tenant-plane only
/// (store.view); the public profile projects ONLY
/// <see cref="Published"/> — draft and history never leave this surface.
/// </summary>
public sealed record StorefrontConfigDto(StorefrontThemeConfig? Draft, StorefrontThemeConfig? Published,
    DateTime? UpdatedAtUtc,
    DateTime? DraftUpdatedAtUtc = null, DateTime? PublishedAtUtc = null,
    StorefrontThemeConfig? PreviousPublished = null, Guid? ConcurrencyStamp = null);

/// <summary>The draft-save body (A5a): PUT /store/storefront-config/draft
/// carries { config } — one full theme config, validated against the
/// allow-list as a whole (full-replace semantics). Phase 0 concurrency:
/// the editor sends back the updatedAtUtc and/or concurrencyStamp it
/// loaded (ExpectedUpdatedAtUtc / ExpectedConcurrencyStamp); when the
/// stored row has moved on since, the save is refused as a plain 409
/// conflict instead of silently overwriting the other editor's work.
/// Omitting both keeps the pre-Phase-0 last-write-wins behaviour for
/// older clients.</summary>
public sealed record SaveStorefrontConfigDraftRequest(StorefrontThemeConfig Config,
    DateTime? ExpectedUpdatedAtUtc = null, Guid? ExpectedConcurrencyStamp = null);

/// <summary>
/// Branding media reference seam for the host media surface (Phase 0,
/// 2026-12-21): deleting an uploaded file that is the shop's live logo
/// or cover must not dangle the reference. The media endpoint asks
/// whether a media URL is referenced, and — for a caller holding
/// store.manage — clears the reference in the same act as the delete.
/// Trusted server callers only; tenant id comes from the resolved
/// tenant context, never request data.
/// </summary>
public interface IStoreBrandingMediaReferences
{
    /// <summary>True when the tenant's store logo or cover currently
    /// references this exact media URL.</summary>
    Task<bool> IsBrandingMediaReferencedAsync(Guid tenantId, string mediaUrl, CancellationToken ct = default);

    /// <summary>Clears logo/cover references to this exact media URL
    /// (audited); true when something was cleared. Idempotent.</summary>
    Task<bool> ClearBrandingMediaReferenceAsync(Guid tenantId, string mediaUrl, CancellationToken ct = default);

    /// <summary>Media lifecycle: every branding reference (logo/cover)
    /// with its plain where-used label, for the photo library and the
    /// delete guard. Default empty for test doubles.</summary>
    Task<IReadOnlyList<MediaReference>> ListBrandingMediaReferencesAsync(
        Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<MediaReference>>(Array.Empty<MediaReference>());

    /// <summary>Media lifecycle Phase A: the store facts the host
    /// media display-name generator locks its prefix from (store
    /// slug, store name). Trusted server callers only; tenant id
    /// from the resolved tenant context. Null when the tenant has
    /// no store yet (host falls back to tenant name, then "shop").
    /// Default null for test doubles.</summary>
    Task<MediaNamingFacts?> GetMediaNamingFactsAsync(
        Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<MediaNamingFacts?>(null);

    /// <summary>Media lifecycle Phase D: tenant id + store name for
    /// every store, for the platform media-health per-tenant table
    /// (names only — no file names, no paths). Platform-trusted
    /// caller only. Default empty for test doubles.</summary>
    Task<IReadOnlyList<MediaTenantStore>> ListMediaTenantStoresAsync(
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<MediaTenantStore>>(Array.Empty<MediaTenantStore>());
}

/// <summary>Store slug/name facts for media display naming.</summary>
public sealed record MediaNamingFacts(string? Slug, string? StoreName);

/// <summary>One tenant's store name for platform media health.</summary>
public sealed record MediaTenantStore(Guid TenantId, string StoreName);

/// <summary>One stored-media reference: the exact media URL and a
/// plain where-used label ("Shop logo", "Food: Zinger Burger").</summary>
public sealed record MediaReference(string MediaUrl, string UsedWhere);

/// <summary>
/// Media lifecycle reference-write verifier: proves a media URL being
/// SAVED as a product/branding picture is a real stored upload in the
/// tenant's own scope whose purpose is one of the allowed public
/// purposes — shape alone cannot prove existence, and a payment-proof
/// file must never become a public picture. Implemented by the Web
/// host over its media storage (file storage is host infrastructure).
/// When no implementation is registered (hand-built instances, tests)
/// the shape check stands alone; production composition always
/// registers one. Cannot answer = false (fail closed).
/// </summary>
public interface IMediaReferenceVerifier
{
    Task<bool> IsStoredMediaAsync(Guid tenantId, string mediaUrl,
        IReadOnlyCollection<string> allowedPurposes, CancellationToken ct = default);

    /// <summary>Assign/delete race lock (media review fix): a write
    /// that REFERENCES a stored file (product/branding picture,
    /// publish snapshot) holds this per-tenant lock from its
    /// existence/purpose check through its save, and the host delete
    /// path holds the same lock from its reference scan through the
    /// file removal — so a delete can never slip between check and
    /// save (dangling reference) nor an assignment between scan and
    /// removal. In-process only, matching the single-VPS deployment
    /// and the upload quota lock. Default: no-op (test doubles with
    /// no file storage to race).</summary>
    Task<IAsyncDisposable> AcquireMediaAssignmentLockAsync(Guid tenantId,
        CancellationToken ct = default)
        => Task.FromResult<IAsyncDisposable>(NoOpMediaLock.Instance);

    private sealed class NoOpMediaLock : IAsyncDisposable
    {
        public static readonly NoOpMediaLock Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>The lifecycle of one custom domain (A5b): Pending (registered,
/// waiting for the DNS TXT proof) → Verified (the proof was seen) →
/// Active (promoted to primary — the store's canonical public host).
/// Only Active domains resolve anonymously, and only an Active domain
/// may be a store's primary. String-stored like every Store enum.</summary>
public enum StoreDomainStatus { Pending, Verified, Active }

/// <summary>
/// One custom domain of the tenant's store (A5b), tenant-plane shape.
/// NEVER carries the verification token or its hash: the raw token is
/// disclosed exactly once, in <see cref="CreateStoreDomainResult"/> at
/// registration (the QR doctrine) — a lost token is recovered by
/// deleting and re-registering the domain, never by re-reading.
/// </summary>
public sealed record StoreDomainDto(Guid Id, string Host, StoreDomainStatus Status, bool IsPrimary,
    DateTime CreatedAtUtc, DateTime? VerifiedAtUtc,
    // Pending registrations expire (C-A03); null once verified/active.
    DateTime? PendingExpiresAtUtc = null,
    // Review R3 (C-2/H-4): serving truth from the resolver's own legs —
    // Active + primary + store Active/public + tenant Active +
    // store.custom_domain entitlement. IsServing is the ONLY "Live"
    // signal; NotServingReason is a stable code when it is false:
    // pending_verification | not_primary | store_not_active |
    // store_not_public | tenant_not_active | not_entitled |
    // plan_unreadable (Phase 0: the plan could not be checked — never
    // reported as not_entitled) |
    // ownership_lapsed (Q-08: proof absent past the grace window).
    bool IsServing = false, string? NotServingReason = null,
    // Q-08 (L4-07) ownership revalidation truth, additive:
    // last proven check, and when the proof was first found absent
    // (null = no failure standing). Inside the grace window the
    // domain still serves but OwnershipCheckFailedSinceUtc warns.
    DateTime? LastOwnershipCheckAtUtc = null,
    DateTime? OwnershipCheckFailedSinceUtc = null,
    // Clean-address rule (2027-01-02), appended: when this address WAS
    // the main address and the owner chose another main address, the
    // moment it stopped being main. Non-null + not primary = an OLD
    // address: it no longer opens the shop itself, it 301-redirects to
    // the current main address (or the free /{slug} address when no
    // main address stands). Null on a proved-but-never-main address,
    // which simply does not open. The host field alone carries the
    // address — no business name is repeated in any address field.
    DateTime? FormerPrimaryAtUtc = null);

/// <summary>Q-08 (L4-07): custom-domain ownership is re-proven over
/// time, not once forever. A domain whose DNS proof lapses (domain
/// expired/transferred, TXT removed) keeps serving only inside the
/// grace window while the owner is warned; after it, resolution
/// stops (fail closed) until the proof is seen again. Checks are
/// triggered (owner Verify/List/SetPrimary when due) — there is no
/// background DNS worker; a stale-but-never-failed check never
/// stops serving by itself, only a proven-absent proof past grace
/// does. One definition shared by StoreService and the resolver.</summary>
public static class StoreDomainRevalidation
{
    /// <summary>How long serving continues after the proof is first
    /// found absent, while the owner fixes DNS.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromDays(7);
    /// <summary>Age after which a proven check is due again.</summary>
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromDays(30);

    public static bool IsLapsed(DateTime? failedSinceUtc, DateTime nowUtc)
        => failedSinceUtc is { } since && since + Grace <= nowUtc;

    public static bool IsDue(DateTime? lastCheckUtc, DateTime? verifiedAtUtc, DateTime nowUtc)
    {
        var last = lastCheckUtc ?? verifiedAtUtc;
        return last is null || last.Value + RecheckInterval <= nowUtc;
    }
}

/// <summary>Registers a custom domain for the tenant's store. The host is
/// normalized server-side (lowercase, no scheme/port/path, no trailing
/// dot) and must be globally unique across the platform.</summary>
public sealed record CreateStoreDomainRequest(string Host);

/// <summary>The DNS proof a tenant must publish for a domain (A5b): a TXT
/// record named _dastarkhwan.{host} whose value is the token, verbatim.
/// The token is 256 bits of CSPRNG output, base64url (43 chars); only its
/// SHA-256 hash is ever stored.</summary>
public sealed record StoreDomainVerificationDto(string RecordType, string RecordName, string RecordValue);

/// <summary>The registration result (A5b): the domain's metadata plus the
/// verification instructions carrying the RAW TOKEN — disclosed here and
/// nowhere else, exactly once.</summary>
public sealed record CreateStoreDomainResult(StoreDomainDto Domain, StoreDomainVerificationDto Verification);

/// <summary>One custom domain on the platform oversight surface (A5b):
/// the domain plus the owning store/tenant identity a platform operator
/// needs. Platform-plane only — never projected to tenants or anonymous
/// callers.</summary>
public sealed record PlatformStoreDomainDto(Guid Id, Guid TenantId, Guid StoreId, string StoreSlug,
    string Host, StoreDomainStatus Status, bool IsPrimary, DateTime CreatedAtUtc, DateTime? VerifiedAtUtc,
    string? TenantName = null);

/// <summary>
/// Custom-domain resolution for the anonymous surface (A5b): given a
/// presented host, answer the slug of the store whose ACTIVE domain it
/// is, or null. EVERY other state — unknown host, malformed host,
/// Pending or Verified-but-not-primary domain, a domain whose store is
/// gone — answers the same null, so the surface is no existence oracle.
/// Matching is EXACT after normalization (lowercase, one trailing dot
/// stripped, a :port suffix stripped — a Host header may carry one):
/// no wildcards, no suffix matching, so a host like
/// "shop.example.com.evil.test" can never resolve to shop.example.com's
/// store (host-header injection safety). Registered as its own scoped
/// interface, like <see cref="IStoreQrResolver"/>, so an anonymous
/// handler can be handed ONLY this surface.
/// </summary>
public interface IStoreDomainResolver
{
    Task<string?> ResolveSlugByHostAsync(string? host, CancellationToken ct = default);

    /// <summary>Old-address redirect lookup (2027-01-02): when the
    /// presented host is a FORMER main address (proved, was primary,
    /// the owner since chose another main address), answer where its
    /// customers go now — the store's slug plus its current main host
    /// (null PrimaryHost = no main address stands, send them to the
    /// free /{slug} address). Every other state answers the same null
    /// as <see cref="ResolveSlugByHostAsync"/>: unknown/malformed/
    /// lookalike host, Pending, proved-but-never-main (does not open,
    /// does not redirect), proof lapsed past grace, store not
    /// Active/public, tenant not Active, plan without
    /// store.custom_domain. Exact-host matching only, same funnel.
    /// Default body keeps test fakes compiling.</summary>
    Task<StoreHostRedirect?> ResolveHostRedirectAsync(string? host, CancellationToken ct = default)
        => Task.FromResult<StoreHostRedirect?>(null);
}

/// <summary>Where an old (former-main) address sends customers: the
/// store's current slug and its current main host, or a null host when
/// the free /{slug} address is the destination. Address fields carry
/// the host/slug alone — never the business name repeated.</summary>
public sealed record StoreHostRedirect(string Slug, string? PrimaryHost);

/// <summary>
/// Platform oversight read for custom domains (A5b): every registered
/// domain across tenants, newest first. Trusted server code only (the
/// platform endpoint gates on the platform permission); a module
/// contract, never a DbContext reach.
/// </summary>
public interface IPlatformStoreDomainReader
{
    /// <summary>One bounded page (B8): page is clamped to &gt;= 1 and
    /// pageSize to 1..100 (the house NormalizePage convention), newest
    /// first, with the full TotalCount so clients can page/search
    /// honestly instead of receiving an unbounded list.</summary>
    Task<StorePage<PlatformStoreDomainDto>> ListAllDomainsAsync(
        int page = 1, int pageSize = 50, CancellationToken ct = default);

    /// <summary>Optional tenant filter (G-1): narrows cross-tenant oversight
    /// to one business without fetching every tenant's domains. Default body
    /// keeps test fakes compiling.</summary>
    Task<StorePage<PlatformStoreDomainDto>> ListAllDomainsAsync(
        Guid? tenantId, int page = 1, int pageSize = 50, CancellationToken ct = default)
        => ListAllDomainsAsync(page, pageSize, ct);
}

/// <summary>
/// The DNS TXT lookup port for domain verification (A5b), in Contracts
/// on the IStoreTenantStatusChecker precedent (an external authority
/// Store consumes but never implements against directly in the service):
/// the production implementation is DnsClient-based (free, no API keys)
/// in the Store module; tests inject a scripted resolver, so the
/// verification path is fully exercised without live DNS. An
/// implementation answers the TXT strings published for a name (empty
/// when none) and throws on transport failure — the service maps a throw
/// to a retryable failure, never to "not verified".
/// </summary>
public interface IDomainTxtResolver
{
    Task<IReadOnlyList<string>> GetTxtRecordsAsync(string recordName, CancellationToken ct = default);
}

/// <summary>
/// Hostname normalization and shape rules for custom domains (A5b): the
/// one funnel registration and resolution both pass through, so a host
/// is stored in exactly the spelling resolution looks up. Normalization:
/// trim, lowercase, strip ONE trailing dot (the FQDN root dot), strip a
/// :port suffix (a presented Host header may carry one; a registration
/// body may not — a port in a registration is rejected by the shape
/// rules because ':' never survives normalization there... see
/// <see cref="TryNormalize"/>: the port strip applies ONLY when the
/// remainder is a valid host and the port is numeric).
/// Shape: 2+ dot-separated labels of [a-z0-9-], 1–63 chars each, never
/// starting or ending with a hyphen; total ≤ 253; the final label not
/// all-numeric (that is an IP literal, not a domain); no underscores,
/// no scheme, no path, no userinfo.
/// </summary>
public static class StoreDomainHostRules
{
    public static bool TryNormalize(string? raw, out string host)
    {
        host = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var candidate = raw.Trim().ToLowerInvariant();
        // Strip a numeric :port suffix (presented Host headers carry one).
        var colon = candidate.LastIndexOf(':');
        if (colon >= 0)
        {
            var port = candidate[(colon + 1)..];
            if (port.Length == 0 || port.Any(c => c is < '0' or > '9')) return false;
            candidate = candidate[..colon];
            if (candidate.Contains(':')) return false; // IPv6 literal — not a domain.
        }
        if (candidate.EndsWith('.')) candidate = candidate[..^1];
        if (candidate.Length is 0 or > 253) return false;
        if (candidate.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@' or '_' or '*')) return false;
        var labels = candidate.Split('.');
        if (labels.Length < 2) return false;
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63) return false;
            if (label[0] == '-' || label[^1] == '-') return false;
            if (label.Any(c => c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))) return false;
        }
        if (labels[^1].All(c => c is >= '0' and <= '9')) return false; // IP literal, not a domain.
        host = candidate;
        return true;
    }
}

public sealed record StorePage<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

/// <summary>OB-09: one field-level validation failure, additive beside the
/// failure's first-message detail. Field is the JSON (camelCase) name of the
/// caller's own input field ("" for a whole-form failure); Message is the
/// validator's plain words. The endpoint maps these into the canonical
/// problem's "errors" extension; existing clients reading only
/// errorCode/detail are unaffected.</summary>
public sealed record StoreFieldError(string Field, string Message);

public sealed record StoreFailure(string Code, string Message, int HttpStatus,
    IReadOnlyList<StoreFieldError>? FieldErrors = null);

public sealed class StoreResult<T>
{
    private StoreResult(T? value, StoreFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public StoreFailure? Failure { get; }
    public static StoreResult<T> Success(T value) => new(value, null);
    public static StoreResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new StoreFailure(code, message, httpStatus));
    /// <summary>OB-09: a validation failure carrying every field error;
    /// message stays the first error (first-error compatibility).</summary>
    public static StoreResult<T> Fail(string code, string message, int httpStatus,
        IReadOnlyList<StoreFieldError> fieldErrors)
        => new(default, new StoreFailure(code, message, httpStatus, fieldErrors));
}

/// <summary>
/// Tenant-facing store operations (ST-01). Tenant identity is derived from trusted
/// context, never from the request: every method acts on the caller's own store — the
/// exactly-one store the tenant owns (D-048).
/// </summary>
public interface IStoreService
{
    Task<StoreResult<StoreDto>> CreateStoreAsync(CreateStoreRequest request, CancellationToken ct = default);
    /// <summary>J-02: resumable store + main branch as one step (see
    /// EnsureStoreWithMainBranchRequest). Default body keeps fakes
    /// compiling; StoreService implements it.</summary>
    Task<StoreResult<StoreWithMainBranchDto>> EnsureStoreWithMainBranchAsync(
        EnsureStoreWithMainBranchRequest request, CancellationToken ct = default)
        => Task.FromResult(StoreResult<StoreWithMainBranchDto>.Fail(
            "store.not_found", "This tenant has no store yet.", 404));
    Task<StoreResult<StoreDto>> GetCurrentStoreAsync(CancellationToken ct = default);
    Task<StoreResult<StoreDto>> GetStoreAsync(Guid storeId, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> UpdateProfileAsync(UpdateStoreProfileRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> UpdateBrandingAsync(UpdateStoreBrandingRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> ChangeSlugAsync(ChangeStoreSlugRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> ActivateAsync(ChangeStoreStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> SuspendAsync(ChangeStoreStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> ReactivateAsync(ChangeStoreStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> CloseAsync(ChangeStoreStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StorePage<StoreAuditDto>>> ListAuditAsync(int page, int pageSize, CancellationToken ct = default);

    // Branch operations (ST-03). Every branch is resolved strictly inside the
    // caller's own store: a branch id from another store — or another tenant — is
    // indistinguishable from a missing one (store.not_found, STR-SEC-002). Creation
    // additionally requires the store.max_branches entitlement (D-048 fencing).

    Task<StoreResult<StoreBranchDto>> CreateBranchAsync(CreateBranchRequest request, CancellationToken ct = default);
    /// <summary>Lists the store's branches; the optional search (B-25(b),
    /// D-128) matches the products/orders pattern — a contains over the
    /// branch name and code.</summary>
    Task<StoreResult<StoreBranchListDto>> ListBranchesAsync(int page, int pageSize, string? search = null, CancellationToken ct = default);
    /// <summary>The slim branch-identity list (B6): authorized by any of
    /// store.view / catalog.view — catalog managers get their branch chips
    /// without store-settings access. Main first, then creation order, the
    /// full list's ordering. Bounded by the branch entitlement's own scale;
    /// no paging (a picker needs the whole set).</summary>
    Task<StoreResult<IReadOnlyList<StoreBranchSummaryDto>>> ListBranchSummariesAsync(CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> GetBranchAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> UpdateBranchAsync(Guid branchId, UpdateBranchRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> UpdateBranchAddressAsync(Guid branchId, UpdateBranchAddressRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> UpdateBranchLocationAsync(Guid branchId, UpdateBranchLocationRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> SetMainBranchAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> ActivateBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> SuspendBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> ReactivateBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> CloseBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default);

    // Manual branch pause (OB-14): an availability lever on an Active
    // branch, NOT a lifecycle transition — status, main flag and
    // configuration are untouched, eligibility stops immediately, and
    // a stated resume instant auto-resumes with no job. Fresh
    // store.manage, branch-guarded like every branch write; one audit
    // row per pause/resume. Default bodies keep older fakes compiling.
    Task<StoreResult<StoreBranchDto>> PauseBranchAsync(Guid branchId, PauseBranchRequest request, CancellationToken ct = default)
        => Task.FromResult(StoreResult<StoreBranchDto>.Fail(
            "store.not_found", "Branch was not found.", 404));
    Task<StoreResult<StoreBranchDto>> ResumeBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default)
        => Task.FromResult(StoreResult<StoreBranchDto>.Fail(
            "store.not_found", "Branch was not found.", 404));

    // Delivery-channel pause (2027-01-02): stops NEW delivery orders
    // at one branch only. Fresh store.manage (tenant) or
    // branches.manage (assigned branch); idempotent; one audit row
    // per real change. Default bodies keep older fakes compiling.
    Task<StoreResult<StoreBranchDto>> PauseDeliveryAsync(Guid branchId, CancellationToken ct = default)
        => Task.FromResult(StoreResult<StoreBranchDto>.Fail(
            "store.not_found", "Branch was not found.", 404));
    Task<StoreResult<StoreBranchDto>> ResumeDeliveryAsync(Guid branchId, CancellationToken ct = default)
        => Task.FromResult(StoreResult<StoreBranchDto>.Fail(
            "store.not_found", "Branch was not found.", 404));

    // Branch hours (ST-06, STR-FR-018): the weekly schedule and the special-date
    // override sets. Writes are full replaces inside the caller's own store, on the
    // same guard discipline as every branch write; the read returns the complete
    // BranchHoursDto (weekly + special dates + timezone) for management use.

    Task<StoreResult<BranchHoursDto>> GetBranchHoursAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<BranchHoursDto>> UpdateBranchHoursAsync(Guid branchId, UpdateBranchHoursRequest request, CancellationToken ct = default);
    Task<StoreResult<BranchHoursDto>> UpdateBranchSpecialHoursAsync(Guid branchId, UpdateBranchSpecialHoursRequest request, CancellationToken ct = default);
    Task<StoreResult<BranchHoursDto>> UpdateBranchSpecialHoursRangeAsync(Guid branchId, UpdateBranchSpecialHoursRangeRequest request, CancellationToken ct = default)
        => Task.FromResult(StoreResult<BranchHoursDto>.Fail("store.not_implemented", "Not implemented.", 501));

    /// <summary>Removes ONE special date's override, reverting it to the
    /// weekly schedule — the DELETE verb for the clear leg of
    /// UpdateBranchSpecialHoursAsync (IsClosed=false, no intervals), with
    /// the same fresh store.manage guard, write window and neighbour-spill
    /// checks. Idempotent: a date with no override succeeds unchanged.
    /// Answers the complete BranchHoursDto like both PUTs.</summary>
    Task<StoreResult<BranchHoursDto>> DeleteBranchSpecialHoursAsync(Guid branchId, DateOnly date, CancellationToken ct = default);

    // Store tax (D-118, F1): the dedicated operation for the store-wide tax
    // rate. Fresh store.manage guard; a no-change request succeeds without a
    // save or an audit row (the standing dedicated-operation discipline).

    Task<StoreResult<StoreDto>> UpdateStoreTaxAsync(UpdateStoreTaxRequest request, CancellationToken ct = default);

    // Store primary location: the main store's ONE pin on the store
    // row, separate from branch pins and the boundary. Fresh
    // store.manage; answers the full StoreDto (latitude/longitude).
    Task<StoreResult<StoreDto>> UpdateStoreLocationAsync(UpdateStoreLocationRequest request, CancellationToken ct = default)
        => Task.FromResult(StoreResult<StoreDto>.Fail(
            "store.not_found", "This tenant has no store yet.", 404));

    // Store/building boundary: ONE per store, circle or polygon,
    // Store-owned, separate from delivery zones. Read store.view,
    // writes fresh store.manage. Null DTO = no boundary saved yet.
    Task<StoreResult<StoreBoundaryDto?>> GetStoreBoundaryAsync(CancellationToken ct = default)
        => Task.FromResult(StoreResult<StoreBoundaryDto?>.Success(null));
    Task<StoreResult<StoreBoundaryDto>> SaveStoreBoundaryAsync(SaveStoreBoundaryRequest request, CancellationToken ct = default)
        => Task.FromResult(StoreResult<StoreBoundaryDto>.Fail(
            "store.not_found", "This tenant has no store yet.", 404));
    Task<StoreResult<bool>> DeleteStoreBoundaryAsync(CancellationToken ct = default)
        => Task.FromResult(StoreResult<bool>.Success(true));

    // Branch dine-in verification (2026-12-16): reads tables.view |
    // store.view, writes tables.manage | store.manage, both
    // branch-guarded; enabling a non-qr_only policy requires the
    // ordering.dine_in entitlement. Absent row = disabled + qr_only.
    Task<StoreResult<BranchDineInVerificationDto>> GetBranchDineInVerificationAsync(
        Guid branchId, CancellationToken ct = default)
        => Task.FromResult(StoreResult<BranchDineInVerificationDto>.Success(
            new BranchDineInVerificationDto(branchId,
                DineInVerificationAreaModes.Disabled, DineInVerificationPolicies.QrOnly,
                null, null, null, null, 100)));
    Task<StoreResult<BranchDineInVerificationDto>> SaveBranchDineInVerificationAsync(
        Guid branchId, SaveBranchDineInVerificationRequest request, CancellationToken ct = default)
        => Task.FromResult(StoreResult<BranchDineInVerificationDto>.Fail(
            "store.not_found", "Branch was not found.", 404));

    // Service charge (D-133, A-05): the dedicated operation for the
    // store-wide service-charge rate. Fresh store.manage guard; a
    // no-change request succeeds without a save or an audit row (the
    // standing dedicated-operation discipline).

    Task<StoreResult<StoreDto>> UpdateStoreServiceChargeAsync(UpdateStoreServiceChargeRequest request, CancellationToken ct = default);

    // Discount-approval threshold (D-124, B-03): the dedicated operation
    // for the store-wide threshold. Fresh store.manage guard; a no-change
    // request succeeds without a save or an audit row.

    Task<StoreResult<StoreDto>> UpdateStoreDiscountThresholdAsync(UpdateStoreDiscountThresholdRequest request, CancellationToken ct = default);

    // Branch payment methods (D-125, B-07): the dedicated operation for the
    // branch's accepted payment methods (cash at counter / cash on delivery
    //  ). Fresh store.manage guard; a Closed branch is
    // frozen; a no-change request succeeds without a save or an audit row.

    Task<StoreResult<StoreBranchDto>> UpdateBranchPaymentMethodsAsync(Guid branchId, UpdateBranchPaymentMethodsRequest request, CancellationToken ct = default);
    // Branch session settings (D-126, B-14): the dedicated operation for the
    // branch's dine-in table-session lifetime. Fresh store.manage guard; a
    // Closed branch is frozen; a no-change request succeeds without a save
    // or an audit row.

    Task<StoreResult<StoreBranchDto>> UpdateBranchSessionSettingsAsync(Guid branchId, UpdateBranchSessionSettingsRequest request, CancellationToken ct = default);

    // Branch channels (ST-07, STR-FR-017): the dedicated capability operation.
    // Every enable (false → true) requires the channel's entitlement through the
    // ST-02 gate, checked after the fresh-permission guard and before the
    // Closed-branch freeze; disables are always allowed; any denied enable fails
    // the whole operation with the configuration unchanged.

    Task<StoreResult<StoreBranchDto>> UpdateBranchChannelsAsync(Guid branchId, UpdateBranchChannelsRequest request, CancellationToken ct = default);

    // Sections, tables and table QR codes (ST-08, STR-FR-020/021/022). Every id
    // is resolved strictly inside the caller's own store and branch: a foreign
    // section or table is indistinguishable from a missing one (store.not_found).
    // Sections are dumb labels; tables are furniture (no occupancy, no delete).
    // Stable QR (2027-01-02): IssueTableQrAsync is print-same/issue and never
    // rotates; ReplaceTableQrAsync and RevokeTableQrAsync are OWNER ONLY
    // (fresh store.manage); SetTableOrderingPausedAsync is the staff pause
    // lever (tables.manage | store.manage).

    Task<StoreResult<IReadOnlyList<BranchSectionDto>>> ListSectionsAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<BranchSectionDto>> CreateSectionAsync(Guid branchId, CreateBranchSectionRequest request, CancellationToken ct = default);
    Task<StoreResult<BranchSectionDto>> UpdateSectionAsync(Guid branchId, Guid sectionId, UpdateBranchSectionRequest request, CancellationToken ct = default);
    Task<StoreResult<BranchSectionDto>> DeactivateSectionAsync(Guid branchId, Guid sectionId, CancellationToken ct = default);
    Task<StoreResult<BranchSectionDto>> ActivateSectionAsync(Guid branchId, Guid sectionId, CancellationToken ct = default);
    Task<StoreResult<IReadOnlyList<BranchTableDto>>> ListTablesAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<BranchTableDto>> CreateTableAsync(Guid branchId, CreateBranchTableRequest request, CancellationToken ct = default);
    Task<StoreResult<BranchTableDto>> UpdateTableAsync(Guid branchId, Guid tableId, UpdateBranchTableRequest request, CancellationToken ct = default);
    Task<StoreResult<BranchTableDto>> DeactivateTableAsync(Guid branchId, Guid tableId, CancellationToken ct = default);
    Task<StoreResult<BranchTableDto>> ActivateTableAsync(Guid branchId, Guid tableId, CancellationToken ct = default);
    Task<StoreResult<BranchTableQrDto?>> GetTableQrAsync(Guid branchId, Guid tableId, CancellationToken ct = default);
    /// <summary>Print-same/issue (2027-01-02): no live code ⇒ issue the
    /// next stable version; live stable code ⇒ return the SAME token,
    /// no rotation; live legacy code ⇒ 409
    /// store.qr_legacy_reprint_unavailable; derivation key missing/short
    /// ⇒ 503 store.qr_key_not_configured; key changed under a live
    /// stable code ⇒ 409 store.qr_key_changed.</summary>
    Task<StoreResult<IssueBranchTableQrResult>> IssueTableQrAsync(Guid branchId, Guid tableId, CancellationToken ct = default);
    /// <summary>Owner-only Replace ("Change QR"): revokes the live code
    /// (reason "replaced", legacy included) and issues the next stable
    /// version. Default body keeps test fakes compiling; StoreService
    /// implements it.</summary>
    Task<StoreResult<IssueBranchTableQrResult>> ReplaceTableQrAsync(Guid branchId, Guid tableId, CancellationToken ct = default)
        => Task.FromResult(StoreResult<IssueBranchTableQrResult>.Fail("store.not_found", "Table was not found.", 404));
    /// <summary>Owner-only revoke (fresh store.manage; a tables.manage
    /// manager is refused).</summary>
    Task<StoreResult<BranchTableQrDto>> RevokeTableQrAsync(Guid branchId, Guid tableId, RevokeBranchTableQrRequest request, CancellationToken ct = default);
    /// <summary>Pause/resume guest ordering at one table (idempotent;
    /// tables.manage | store.manage). Default body keeps test fakes
    /// compiling; StoreService implements it.</summary>
    Task<StoreResult<BranchTableDto>> SetTableOrderingPausedAsync(Guid branchId, Guid tableId, bool paused, CancellationToken ct = default)
        => Task.FromResult(StoreResult<BranchTableDto>.Fail("store.not_found", "Table was not found.", 404));
    /// <summary>MVP-04 (L5-20): clears the failed-QR counter + last-try
    /// time for one table after staff have checked it (setup surface
    /// only — never a suspicious-queue item). Default body keeps test
    /// fakes compiling; StoreService implements it.</summary>
    Task<StoreResult<BranchTableDto>> ResetFailedQrAttemptsAsync(Guid branchId, Guid tableId, CancellationToken ct = default)
        => Task.FromResult(StoreResult<BranchTableDto>.Fail("store.not_found", "Table was not found.", 404));

    // Store/branch QR codes (A-02, PRD §2.2, D-134): the permanent printed
    // identity of the store and of each branch, on the ST-08 discipline —
    // hash-only storage, issue-or-rotate as ONE operation per scope, the raw
    // token returned by that operation only, revocation as a never-gated
    // kill switch, and NO entitlement gate anywhere (a QR code is printed
    // identity, not a capability; the capabilities a scan leads to are
    // gated where they act). Codes may be issued to Draft/Suspended stores
    // and branches (pre-printing); resolution is the visibility gate.

    Task<StoreResult<StoreQrDto?>> GetStoreQrAsync(CancellationToken ct = default);
    Task<StoreResult<IssueStoreQrResult>> IssueStoreQrAsync(CancellationToken ct = default);
    Task<StoreResult<StoreQrDto>> RevokeStoreQrAsync(RevokeStoreQrRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreQrDto?>> GetBranchQrAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<IssueStoreQrResult>> IssueBranchQrAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<StoreQrDto>> RevokeBranchQrAsync(Guid branchId, RevokeStoreQrRequest request, CancellationToken ct = default);

    // Storefront theme config (completion program, A5a): draft/publish
    // over ONE config row per store. Reads need store.view; both writes
    // need fresh store.manage AND the storefront.customization
    // entitlement (fail closed — StoreEntitlementGate, the ST-07
    // discipline). Publish copies the draft over the published config;
    // the public profile projects the published config only.

    Task<StoreResult<StorefrontConfigDto>> GetStorefrontConfigAsync(CancellationToken ct = default);
    Task<StoreResult<StorefrontConfigDto>> SaveStorefrontConfigDraftAsync(SaveStorefrontConfigDraftRequest request, CancellationToken ct = default);
    Task<StoreResult<StorefrontConfigDto>> PublishStorefrontConfigAsync(CancellationToken ct = default);
    Task<StoreResult<CustomerPoliciesManagementDto>> GetCustomerPoliciesAsync(CancellationToken ct = default);
    Task<StoreResult<CustomerPolicyDocumentDto>> SaveCustomerPolicyDraftAsync(CustomerPolicyKind kind,
        SaveCustomerPolicyDraftRequest request, CancellationToken ct = default);
    Task<StoreResult<PublishCustomerPolicyResultDto>> PublishCustomerPolicyAsync(CustomerPolicyKind kind,
        PublishCustomerPolicyRequest? request = null, CancellationToken ct = default);
    /// <summary>Withdraw the current publication (pointer cleared, history
    /// retained). Already unpublished answers 409 store.policy_not_published.</summary>
    Task<StoreResult<CustomerPolicyDocumentDto>> UnpublishCustomerPolicyAsync(CustomerPolicyKind kind,
        CancellationToken ct = default);
    /// <summary>Point current publication at an existing version (no new
    /// version minted). Unknown version 404; already current is a 200 no-op.</summary>
    Task<StoreResult<CustomerPolicyDocumentDto>> RestoreCustomerPolicyAsync(CustomerPolicyKind kind,
        RestoreCustomerPolicyRequest request, CancellationToken ct = default);
    /// <summary>Management read of one historical version (tenant-only,
    /// store.view). Unknown version 404.</summary>
    Task<StoreResult<CustomerPolicyVersionDto>> GetCustomerPolicyVersionAsync(CustomerPolicyKind kind,
        int version, CancellationToken ct = default);

    // Custom domains (completion program, A5b): the store's own public
    // hostnames. Every id resolves strictly inside the caller's own
    // store (a foreign domain is indistinguishable from a missing one).
    // Reads need store.view; writes need fresh store.manage. Verify does
    // a real DNS TXT lookup through IDomainTxtResolver; SetPrimary is
    // the Verified → Active transition and demotes the previous primary
    // in the same save.

    Task<StoreResult<IReadOnlyList<StoreDomainDto>>> ListDomainsAsync(CancellationToken ct = default);
    Task<StoreResult<CreateStoreDomainResult>> CreateDomainAsync(CreateStoreDomainRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDomainDto>> VerifyDomainAsync(Guid domainId, CancellationToken ct = default);
    Task<StoreResult<StoreDomainDto>> SetPrimaryDomainAsync(Guid domainId, CancellationToken ct = default);
    Task<StoreResult<StoreDomainDto>> DeleteDomainAsync(Guid domainId, CancellationToken ct = default);
}

/// <summary>The cross-module read view of a tenant's store: identity and lifecycle only,
/// no profile or contact fields — consuming modules (Catalog, Order, the future public
/// surface) resolve a tenant's store through this, never through Store's DbContext.</summary>
public sealed record StoreSummary(Guid StoreId, Guid TenantId, string Slug, StoreStatus Status, bool IsPublic,
    // Q-03 (L12-11): display name appended so Orders can snapshot the
    // store identity as sold at placement. Null from older fakes.
    string? Name = null);

/// <summary>
/// Server-side store resolution for other modules. Takes the tenant id explicitly and
/// answers across tenants by design (the entitlement-reader precedent in Subscription):
/// callers are trusted server code, and a missing store answers null, never an error.
/// </summary>
public interface IStoreResolver
{
    Task<StoreSummary?> GetStoreByTenantAsync(Guid tenantId, CancellationToken ct = default);
    Task<StoreStatus?> GetStoreStatusAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>The cross-module read view of a branch: identity, public code, main flag
/// and lifecycle only — no contacts, address or configuration. Consumers (Catalog,
/// Order, the future public surface) resolve branches through this, never through
/// Store's DbContext (STR-INT-006).</summary>
public sealed record StoreBranchSummary(Guid BranchId, Guid StoreId, Guid TenantId, string Code, string Name,
    StoreBranchStatus Status, bool IsMain,
    // Branch timezone (seasonal menu windows read shop-local dates in
    // it); appended optional, market default for older constructions.
    string Timezone = "Asia/Karachi",
    // Delivery-channel pause (2027-01-02), appended.
    bool DeliveryPaused = false);

/// <summary>
/// The store/branch display identity a STAFF receipt prints (printer
/// module MVP, 2026-12-19): logo, the store's and branch's own public
/// phone copies, the branch address as one formatted line, and the
/// branch timezone the receipt's date/time renders in. The staff-plane
/// counterpart of <see cref="StoreReceiptIdentity"/> (which serves the
/// public receipt by slug): resolved by explicit tenant + branch from
/// a server-side association (the placed order — never request data),
/// trusted server callers only. Deliberately NO Guids, no WhatsApp/
/// email, no configuration: exactly what the printed bill shows, so
/// the projection can never leak an internal identifier onto paper.
/// Every field is nullable — an unset logo/phone/address prints as
/// absent, never invented; BranchTimezone is the branch's configured
/// zone (Asia/Karachi unless changed).
/// </summary>
public sealed record BranchReceiptIdentity(string? StoreLogoUrl, string? StorePhone,
    string? BranchPhone, string? BranchAddress, string? BranchTimezone);

/// <summary>
/// Server-side branch resolution for other modules, on the same terms as
/// <see cref="IStoreResolver"/>: explicit tenant, trusted server callers only, a
/// missing branch answers null. Resolver inputs must come from server-side
/// association, never from request data (STR-SEC-017).
/// </summary>
public interface IBranchResolver
{
    Task<StoreBranchSummary?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);

    /// <summary>D-153: branch by id alone for trusted server composition
    /// (the branch membership provider must learn the branch's tenant).
    /// Never expose request input through this; callers re-validate the
    /// returned TenantId against the resolved tenant. Default: null.</summary>
    Task<StoreBranchSummary?> GetBranchByIdAsync(Guid branchId, CancellationToken ct = default)
        => Task.FromResult<StoreBranchSummary?>(null);
    Task<StoreBranchSummary?> GetMainBranchAsync(Guid tenantId, CancellationToken ct = default);
    Task<IReadOnlyList<StoreBranchSummary>> ListBranchesAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Printer module MVP: the staff-receipt display identity
    /// of one branch (see <see cref="BranchReceiptIdentity"/>), on the
    /// same terms as <see cref="GetBranchAsync"/> — explicit tenant,
    /// trusted server callers, a missing/foreign branch answers null.
    /// Default null so existing compositions fail closed (the receipt
    /// then prints without logo/phones/address, never with invented
    /// values).</summary>
    Task<BranchReceiptIdentity?> GetBranchReceiptIdentityAsync(
        Guid tenantId, Guid branchId, CancellationToken ct = default)
        => Task.FromResult<BranchReceiptIdentity?>(null);
}

/// <summary>
/// Server-side branch-table name resolution for other modules
/// (public-ordering program): a dine-in order carries only the table's
/// id (Orders' snapshot-by-value discipline), and the customer's
/// WhatsApp handoff message names the table — resolved here from
/// Store's own row, never from client input. Same terms as
/// <see cref="IBranchResolver"/>: explicit tenant, trusted server
/// callers only (the ids must come from a server-side association —
/// the placed order — never from request data, STR-SEC-017), and a
/// table that does not belong to the named tenant AND branch answers
/// null, indistinguishable from a missing one. The table's active
/// flag is deliberately NOT a leg: a historical order's table may
/// have been deactivated since, and its name is still the truthful
/// display fact (the branch-name-on-receipt precedent).
/// </summary>
public interface IBranchTableResolver
{
    Task<string?> GetTableNameAsync(Guid tenantId, Guid branchId, Guid tableId, CancellationToken ct = default);

    /// <summary>Q-06 (L5-09): the OPENING leg — same tenant/branch
    /// predicate, but a DEACTIVATED table answers null exactly like a
    /// missing one, so staff cannot open a session on a dead table.
    /// Default falls back to the name read for fakes/partial
    /// compositions; the real resolver overrides with the IsActive
    /// leg. Historical name reads keep using GetTableNameAsync.</summary>
    Task<string?> GetActiveTableNameAsync(Guid tenantId, Guid branchId, Guid tableId, CancellationToken ct = default)
        => GetTableNameAsync(tenantId, branchId, tableId, ct);

    /// <summary>Q-06 (L5-09): the table's section name as it stands,
    /// for the staff session-add order snapshot (the QR path already
    /// snapshots it from the resolved context). Null when the table
    /// has no section, is foreign/missing, or the composition cannot
    /// answer — enrichment, never a gate.</summary>
    Task<string?> GetTableSectionNameAsync(Guid tenantId, Guid branchId, Guid tableId, CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    /// <summary>Batch twin for list projections (table-name snapshot
    /// fallback): table id -> current name for every id that belongs
    /// to the tenant, in ONE query — never an N+1 of the single read.
    /// Ids of another tenant (or missing) are simply absent.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetTableNamesAsync(
        Guid tenantId, IReadOnlyCollection<Guid> tableIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<Guid, string>>(
            new Dictionary<Guid, string>());
}

/// <summary>
/// The ordering settings of one branch, composed for order placement
/// (D-118, F1): the branch's flat delivery fee and service-area radius, the
/// PARENT STORE's tax rate (resolved inside the reader, so consumers see one
/// flat shape and never reach for the store row themselves), and the
/// branch's location marker (the F4 service-area validation origin). Values
/// are the CURRENT settings at read time; the consumer (Orders) snapshots
/// what it uses onto the order at placement.
/// </summary>
public sealed record BranchOrderingSettingsDto(Guid BranchId,
    decimal TaxRatePercent, decimal? Latitude, decimal? Longitude,
    bool CashAtCounterEnabled = true, bool CashOnDeliveryEnabled = true,
    int TableSessionLifetimeHours = 12,
    decimal? DiscountApprovalThresholdPercent = null,
    decimal ServiceChargeRatePercent = 0m);

/// <summary>
/// Server-side ordering-settings resolution for other modules (D-118), on
/// the same terms as <see cref="IBranchResolver"/>: explicit tenant, trusted
/// server callers only, a missing branch answers null. This is the ONLY way
/// Orders reads the delivery fee / tax rate — it never touches Store's
/// DbContext (module boundary, contracts only).
/// </summary>
public interface IBranchOrderingSettingsReader
{
    Task<BranchOrderingSettingsDto?> GetBranchOrderingSettingsAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);
}

/// <summary>Trusted branch facts for the Delivery module's branch port
/// (Integration adapter): existence inside the tenant, marker pin, and
/// the Closed-freeze verdicts. Explicit tenant; missing = null.</summary>
public sealed record StoreBranchFactsDto(Guid BranchId, string Name,
    decimal? Latitude, decimal? Longitude, bool IsStoreClosed, bool IsBranchClosed,
    // OB-06/OB-07 keep-complete facts, appended: Delivery's guards need
    // the branch lifecycle and the OTHER channels/payment leg to refuse
    // removing the last way to order / last delivery area on an open
    // branch. Defaults keep older constructions compiling; the facts
    // reader always populates them.
    bool IsBranchActive = false, bool HasOtherChannel = false,
    bool CashOnDeliveryEnabled = true,
    // Delivery-channel pause (2027-01-02), appended.
    bool DeliveryPaused = false);

public interface IStoreBranchFactsReader
{
    Task<StoreBranchFactsDto?> GetBranchFactsAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);
    /// <summary>Batch twin: facts for the branches that exist in the
    /// tenant (missing/foreign absent), one query for the set.</summary>
    Task<IReadOnlyList<StoreBranchFactsDto>> GetBranchFactsAsync(Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct = default);
}

/// <summary>Branch identity for Access composition (D-153): which tenant a
/// branch belongs to and its lifecycle status. Deliberately NOT
/// <see cref="IBranchResolver"/>: that resolver composes delivery settings
/// through IDeliveryService, whose permission/branch-guard ports resolve
/// back into Access — Access-adjacent callers (branch membership provider,
/// branch scope validator, member-removal cleanup, startup reconciliation)
/// depending on it closes a DI cycle that hangs host startup. This reader
/// is backed by the DbContext-only facts reader, so it cannot cycle.
/// Trusted server callers only; missing = null.</summary>
public sealed record StoreBranchScopeDto(Guid BranchId, Guid TenantId, StoreBranchStatus Status);

public interface IStoreBranchScopeReader
{
    /// <summary>Branch by id alone (the membership provider must learn the
    /// branch's tenant); callers re-validate TenantId against the resolved
    /// tenant. Never feed request input through this.</summary>
    Task<StoreBranchScopeDto?> GetBranchScopeAsync(Guid branchId, CancellationToken ct = default);
    /// <summary>Every branch id of the tenant (assignment cleanup /
    /// role-template backfill).</summary>
    Task<IReadOnlyList<Guid>> ListBranchIdsAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>D-154 resolved per-branch employee limit for a tenant.
/// IsConfigured=false (absent/mis-typed/reader down) always carries
/// Limit=0 fail-closed; a configured zero is IsConfigured=true, Limit=0.
/// Unlimited is explicit, never a sentinel.</summary>
public sealed record StoreEmployeeLimitDto(bool IsConfigured, bool IsUnlimited, int Limit);

/// <summary>D-154 narrow reader over StoreEntitlementGate so Integration
/// (contracts-only to Store) can resolve the employee limit with the
/// gate's cache/generation freshness. Trusted server callers only.</summary>
public interface IStoreEmployeeLimitReader
{
    Task<StoreEmployeeLimitDto> GetEmployeeLimitAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>Current usage for safer plan downgrades (B-10), trusted server
/// callers with explicit tenant. ActiveBranches counts every
/// non-Closed branch (the creation gate's counting rule);
/// channel flags mean at least one non-Closed branch has it configured;
/// UsesCustomDomain means an Active primary domain exists.</summary>
public sealed record StoreUsageDto(int ActiveBranches, bool UsesDineIn, bool UsesTakeaway,
    bool UsesWhatsApp, bool UsesDelivery, bool UsesCustomDomain,
    // MVP-19 downgrade-guard usage (appended) + Q-02 published-theme
    // truth: HasPublishedTheme (PublishedJson present) is the stricter
    // storefront.customization signal; UsesStorefrontCustomization (any
    // saved config row) kept — the guard ORs both, fail-closed.
    int MaxZonesOnBranch = 0, bool UsesDigitalMenu = false,
    bool UsesStorefrontCustomization = false, bool HasPublishedTheme = false);
public interface IStoreUsageReader
{
    Task<StoreUsageDto?> GetUsageAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>The permission names Store operations are authorized against. They are the
/// same names the HTTP endpoints require; the service layer re-checks them (the D-030
/// pattern) so a caller that bypasses the endpoint layer gets nothing for free.</summary>
public static class StorePermissionNames
{
    /// <summary>Tenant scope: view the tenant's store, its profile and its audit history.</summary>
    public const string View = "store.view";
    /// <summary>Tenant scope: create the store and change its profile, branding, slug and lifecycle.</summary>
    public const string Manage = "store.manage";
    /// <summary>MVP-18: branch-scoped write reach (branch basics/hours/
    /// channels/delivery settings for OWN branch only). Never store-level:
    /// slug/lifecycle/domains/theme stay store.manage tenant-only.</summary>
    public const string BranchManage = "branches.manage";
    /// <summary>Tenant scope: see branch sections/tables and table QR metadata (D-146A).
    /// Table reads accept this OR <see cref="View"/>; table writes accept
    /// <see cref="TablesManage"/> OR <see cref="Manage"/> — the broader store
    /// permissions keep working for existing custom roles, and the narrower
    /// tables permissions now actually authorize the table surface (a Manager
    /// with tables.manage can set up tables without store.manage).</summary>
    public const string TablesView = "tables.view";
    /// <summary>Tenant scope: create/edit branch sections and tables, issue/revoke table QR codes (D-146A).</summary>
    public const string TablesManage = "tables.manage";
    /// <summary>Catalog's view permission, named here only for the B6
    /// branch-summary read: a catalog manager may list branch identities
    /// (chips/pickers) without store.view. The checker resolves the name;
    /// Store takes no dependency on Catalog.</summary>
    public const string CatalogView = "catalog.view";
}

/// <summary>
/// The Subscription feature keys Store consumes. The catalogue is data-driven: the
/// platform defines these features and sets them on plan versions through the existing
/// Subscription administration (no code seeds them), and Store reads the effective values
/// through ISubscriptionEntitlementReader. An absent key is meaningful — see the
/// fail-closed rule on <see cref="MaxBranches"/>.
/// </summary>
public static class StoreFeatureKeys
{
    /// <summary>
    /// Numeric limit: the maximum number of non-Closed branches the tenant's store may
    /// have. Consumed from ST-02/ST-04 onward, ONLY through GetEntitlementAsync with
    /// Configured/Unlimited/Value read explicitly — never through GetNumericLimitAsync,
    /// whose null means both "unconfigured" and "unlimited". Absent/unconfigured ⇒
    /// limit 0, fail closed: a plan that never granted branches grants none (DK-STORE-01
    /// S-2, recorded as binding in D-048).
    /// </summary>
    public const string MaxBranches = "store.max_branches";

    /// <summary>
    /// Boolean feature (ST-07): the tenant's plan grants dine-in ordering, enabled
    /// per branch through the channel operation. Consumed ONLY through
    /// StoreEntitlementGate.HasFeatureAsync — Configured + Boolean + true grants;
    /// every other shape (absent included) denies, fail closed (§D.7).
    /// </summary>
    public const string DineIn = "ordering.dine_in";

    /// <summary>Boolean feature (ST-07): the tenant's plan grants takeaway/pickup
    /// ordering. Same consumption rule as <see cref="DineIn"/>.</summary>
    public const string Takeaway = "ordering.takeaway";

    /// <summary>Boolean feature (ST-07): the tenant's plan grants WhatsApp
    /// ordering. Same consumption rule as <see cref="DineIn"/>.</summary>
    public const string WhatsAppOrdering = "ordering.whatsapp";

    /// <summary>Boolean feature (ST-07): the tenant's plan grants delivery
    /// ordering. Same consumption rule as <see cref="DineIn"/>.</summary>
    public const string Delivery = "ordering.delivery";

    /// <summary>
    /// Boolean feature (adopted in ST-09, per §D.7 and D-051(c)): the tenant's
    /// plan grants the digital menu on the store's public surface. Consumed ONLY
    /// through <c>StoreEntitlementGate.HasFeatureAsync</c>, fail closed like
    /// every key. Its enforcement point in this round is exactly one projection
    /// flag on the public profile (<see cref="StorePublicProfileDto.DigitalMenuEnabled"/>):
    /// the future storefront module shows or hides its menu entry on that flag.
    /// Menu CONTENT is Catalog's — no menu data exists in Store, and none is
    /// projected here. Absent ⇒ false: the basic profile still works, the menu
    /// is hidden (§D.7). Catalogue data note, same as every key: until the
    /// platform defines the key on plans via the CreateFeature API, the flag
    /// reads false by design.
    /// </summary>
    public const string DigitalMenu = "store.digital_menu";

    /// <summary>
    /// Boolean feature (completion program, A5a): the tenant's plan grants
    /// storefront theme customization — saving a draft theme config and
    /// publishing it. Consumed ONLY through
    /// <c>StoreEntitlementGate.HasFeatureAsync</c>, fail closed like every
    /// key: absent ⇒ the write operations answer
    /// store.storefront_not_entitled 403 and no config can be created or
    /// changed (a previously published config stays live — entitlement
    /// loss never rewrites configuration, the ST-07 doctrine). Catalogue
    /// data note, same as every key: the launch data pack must add this
    /// key to plans (via the CreateFeature API / plan data) before any
    /// tenant can customize; until then the feature reads false by design.
    /// </summary>
    public const string StorefrontCustomization = "storefront.customization";

    /// <summary>Boolean feature (D-150): plan grants custom-domain serving.
    /// Fail closed like every key; existing plans need this feature added
    /// before domains can be created/verified/promoted or resolve.</summary>
    public const string CustomDomain = "store.custom_domain";

    /// <summary>Numeric limit (D-154): maximum distinct employees assigned
    /// to each branch. Consumed by branch assignment (Access core via the
    /// Integration limit port, resolved through StoreEntitlementGate) —
    /// same consumption rule as <see cref="MaxBranches"/>: absent/
    /// unconfigured ⇒ limit 0, fail closed; unlimited is explicit.</summary>
    public const string MaxEmployeesPerBranch = "store.max_employees_per_branch";

    /// <summary>Numeric limit: delivery areas (zones) per branch. Read by
    /// the Delivery module through its entitlement port; mirrored here so
    /// the registry pin covers every known key. Absent = no NEW areas;
    /// saved areas keep working.</summary>
    public const string MaxDeliveryZonesPerBranch = "delivery.max_zones_per_branch";

    /// <summary>Boolean feature (owner 2026-12-20): the tenant's plan
    /// grants the detailed sales reports. Read at the Integration
    /// reports endpoints through the entitlement reader, fail closed;
    /// the basic summary and orders CSV export are never gated by it.
    /// Mirrored here so the registry pin covers every known key.</summary>
    public const string ReportsAdvanced = "reports.advanced";

    /// <summary>Boolean feature (owner 2026-12-20): the tenant's plan
    /// grants creating/publishing NEW deals. Read by Catalog through
    /// the same fail-closed rule as <see cref="DigitalMenu"/>;
    /// existing deals are grandfathered (view/edit/deactivate/delete
    /// and republish of an already-live deal stay open).</summary>
    public const string CatalogDeals = "catalog.deals";
}

/// <summary>
/// Answers whether a tenant is Active, for the suspended-tenant fail-closed rule
/// (T-3, STR-SEC-009): a non-Active tenant's store operations fail with
/// store.tenant_suspended. Tenant is the authority for tenant status, so the
/// implementation is provided by Tenant through Integration — the Store module
/// never references Tenant's implementation or DbContext, only Tenant.Contracts.
/// The contract is fail-closed by construction: the service treats "not wired"
/// (for an authenticated actor), "tenant unknown" and a throwing checker exactly
/// like "not Active".
/// </summary>
public interface IStoreTenantStatusChecker
{
    Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>
/// Checks whether the current user holds a Store permission. Access is the authority
/// for permissions, so the implementation is provided by Access through Integration —
/// the Store module never references Access. Mirrors ISubscriptionPermissionChecker,
/// including the fail-closed contract: no user, no checker answer or no permission all
/// mean false.
/// </summary>
public interface IStorePermissionChecker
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

/// <summary>Audit F-04: permanent tenant deletion purge. Trusted system
/// callers only (Integration TenantDeleted handler); idempotent. Audit
/// logs are retained (forensic basis, no customer PII); everything else
/// tenant-owned in this module is deleted, releasing slug/host names.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
