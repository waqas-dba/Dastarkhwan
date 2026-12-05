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
/// DESCRIPTIVE ONLY (STR-BR-003): it serves discovery, reporting and overridable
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
    DateTime CreatedAtUtc, DateTime? UpdatedAtUtc, StoreBusinessType? BusinessType);

/// <summary>Creates the tenant's one store (D-048). Slug is optional: when omitted it is
/// derived from the name; when supplied it is normalized the same way. The store starts
/// as Draft with the platform defaults (PKR / en-PK) until the profile is updated.</summary>
public sealed record CreateStoreRequest(string Name, string? Slug = null);

/// <summary>Full profile replace (PUT semantics): the shared business identity every
/// branch inherits — never duplicated per branch. Contact numbers are the store's PUBLIC
/// numbers; they are not unique and may repeat across stores and branches (owner's
/// contact-number model, D-048).</summary>
public sealed record UpdateStoreProfileRequest(string Name, string? DescriptionShort, string? DescriptionFull,
    string? Phone, string? WhatsAppNumber, string? Email, string? WebsiteUrl,
    string? DefaultCurrency, string? DefaultLocale, bool IsPublic, StoreBusinessType? BusinessType = null);

/// <summary>Branding replace: logo/cover are URL references only — the platform has no
/// file-storage capability (standing gap, shared with payment proofs), so uploads do
/// not exist; URLs must be absolute http/https.</summary>
public sealed record UpdateStoreBrandingRequest(string? LogoUrl, string? CoverUrl);

/// <summary>Changes the store's public slug. The previous slug is kept as a permanent
/// alias (STO_StoreSlugAliases) so printed links and QR codes survive the change; an
/// aliased slug stays unavailable to every other store forever.</summary>
public sealed record ChangeStoreSlugRequest(string Slug);

/// <summary>Optional operator note recorded on the audit entry of a lifecycle transition.</summary>
public sealed record ChangeStoreStatusRequest(string? Reason = null);

public sealed record StoreAuditDto(Guid Id, Guid TenantId, string Operation, string EntityType,
    string EntityId, Guid? ActorId, string? Reason, DateTime OccurredAtUtc);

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
/// branch's OWN public contact copies (the override values, null when unset);
/// ResolvedPhone/ResolvedWhatsAppNumber are the effective public numbers after the
/// store-level fallback is applied at read time — the branch row itself never
/// duplicates the store's values. The capability flags are configuration state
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
    bool DineInEnabled, bool TakeawayEnabled, bool WhatsAppOrderingEnabled, bool DeliveryEnabled,
    StoreBranchStatus Status, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc);

/// <summary>
/// Creates a branch under the tenant's one store. Code is optional: when omitted it
/// is derived from the name (normalized like a slug); when supplied it is normalized
/// the same way and must be free within the store. Address, marker and timezone are
/// all optional at creation — a branch can be created as a bare Draft and located
/// later; the timezone defaults to Asia/Karachi. Contact numbers are the branch's
/// own copies; omitting them leaves the branch inheriting the store's numbers.
/// </summary>
public sealed record CreateBranchRequest(string Name, string? Code = null, string? Phone = null,
    string? WhatsAppNumber = null, string? Email = null, StoreBranchAddressDto? Address = null,
    decimal? Latitude = null, decimal? Longitude = null, string? Timezone = null);

/// <summary>
/// Full replace (PUT semantics) of a branch's editable scalar fields: name, its own
/// contact copies and its timezone. A null contact CLEARS the branch's override —
/// the branch then inherits the store's number again (the values are copies, never
/// links, so clearing is the only way back to inheritance). Code, address, marker,
/// status and capability flags are NOT in this record: they change only through
/// their dedicated operations (STR-SEC-008).
/// </summary>
public sealed record UpdateBranchRequest(string Name, string? Phone, string? WhatsAppNumber, string? Email, string? Timezone);

/// <summary>Full replace of the branch's address block; the required set of
/// STR-FR-010 applies (country, province, district, city, street).</summary>
public sealed record UpdateBranchAddressRequest(StoreBranchAddressDto Address);

/// <summary>Sets or clears the branch's location marker: both coordinates set, or
/// both null to clear. A lone coordinate and the (0,0) placeholder are rejected
/// (STR-FR-011).</summary>
public sealed record UpdateBranchLocationRequest(decimal? Latitude, decimal? Longitude);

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
    bool WhatsAppOrderingEnabled, bool DeliveryEnabled);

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
    IReadOnlyList<BranchSpecialDateHoursDto> SpecialDates);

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

/// <summary>
/// The availability VERDICT (STR-FR-019): a computed answer, never raw rule rows,
/// so no consumer can re-implement timezone/overnight/special-date logic and
/// diverge. TodayIntervals are branch-local wall-time pairs for display.
/// NextOpeningUtc is set only while closed (while open it would be ambiguous);
/// NextClosingUtc is set only while open. Both are UTC instants. A branch whose
/// lifecycle is not Active, or whose store is not Active, verdicts closed with no
/// intervals and no next opening — closed, never an error.
/// </summary>
public sealed record BranchAvailabilityDto(Guid BranchId, bool IsOpen,
    IReadOnlyList<BranchHoursIntervalDto> TodayIntervals, DateTime? NextOpeningUtc, DateTime? NextClosingUtc);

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
    bool IsEntitled, bool IsConfigured, bool IsOpen, bool IsEligible);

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

public sealed record StorePage<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

public sealed record StoreFailure(string Code, string Message, int HttpStatus);

public sealed class StoreResult<T>
{
    private StoreResult(T? value, StoreFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public StoreFailure? Failure { get; }
    public static StoreResult<T> Success(T value) => new(value, null);
    public static StoreResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new StoreFailure(code, message, httpStatus));
}

/// <summary>
/// Tenant-facing store operations (ST-01). Tenant identity is derived from trusted
/// context, never from the request: every method acts on the caller's own store — the
/// exactly-one store the tenant owns (D-048).
/// </summary>
public interface IStoreService
{
    Task<StoreResult<StoreDto>> CreateStoreAsync(CreateStoreRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> GetCurrentStoreAsync(CancellationToken ct = default);
    Task<StoreResult<StoreDto>> GetStoreAsync(Guid storeId, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> UpdateProfileAsync(UpdateStoreProfileRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> UpdateBrandingAsync(UpdateStoreBrandingRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> ChangeSlugAsync(ChangeStoreSlugRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> ActivateAsync(ChangeStoreStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> SuspendAsync(ChangeStoreStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> ReactivateAsync(ChangeStoreStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreDto>> CloseAsync(ChangeStoreStatusRequest request, CancellationToken ct = default);
    Task<StorePage<StoreAuditDto>> ListAuditAsync(int page, int pageSize, CancellationToken ct = default);

    // Branch operations (ST-03). Every branch is resolved strictly inside the
    // caller's own store: a branch id from another store — or another tenant — is
    // indistinguishable from a missing one (store.not_found, STR-SEC-002). Creation
    // additionally requires the store.max_branches entitlement (D-048 fencing).

    Task<StoreResult<StoreBranchDto>> CreateBranchAsync(CreateBranchRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchListDto>> ListBranchesAsync(int page, int pageSize, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> GetBranchAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> UpdateBranchAsync(Guid branchId, UpdateBranchRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> UpdateBranchAddressAsync(Guid branchId, UpdateBranchAddressRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> UpdateBranchLocationAsync(Guid branchId, UpdateBranchLocationRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> SetMainBranchAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> ActivateBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> SuspendBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> ReactivateBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default);
    Task<StoreResult<StoreBranchDto>> CloseBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default);

    // Branch hours (ST-06, STR-FR-018): the weekly schedule and the special-date
    // override sets. Writes are full replaces inside the caller's own store, on the
    // same guard discipline as every branch write; the read returns the complete
    // BranchHoursDto (weekly + special dates + timezone) for management use.

    Task<StoreResult<BranchHoursDto>> GetBranchHoursAsync(Guid branchId, CancellationToken ct = default);
    Task<StoreResult<BranchHoursDto>> UpdateBranchHoursAsync(Guid branchId, UpdateBranchHoursRequest request, CancellationToken ct = default);
    Task<StoreResult<BranchHoursDto>> UpdateBranchSpecialHoursAsync(Guid branchId, UpdateBranchSpecialHoursRequest request, CancellationToken ct = default);

    // Branch channels (ST-07, STR-FR-017): the dedicated capability operation.
    // Every enable (false → true) requires the channel's entitlement through the
    // ST-02 gate, checked after the fresh-permission guard and before the
    // Closed-branch freeze; disables are always allowed; any denied enable fails
    // the whole operation with the configuration unchanged.

    Task<StoreResult<StoreBranchDto>> UpdateBranchChannelsAsync(Guid branchId, UpdateBranchChannelsRequest request, CancellationToken ct = default);
}

/// <summary>The cross-module read view of a tenant's store: identity and lifecycle only,
/// no profile or contact fields — consuming modules (Catalog, Order, the future public
/// surface) resolve a tenant's store through this, never through Store's DbContext.</summary>
public sealed record StoreSummary(Guid StoreId, Guid TenantId, string Slug, StoreStatus Status, bool IsPublic);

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
    StoreBranchStatus Status, bool IsMain);

/// <summary>
/// Server-side branch resolution for other modules, on the same terms as
/// <see cref="IStoreResolver"/>: explicit tenant, trusted server callers only, a
/// missing branch answers null. Resolver inputs must come from server-side
/// association, never from request data (STR-SEC-017).
/// </summary>
public interface IBranchResolver
{
    Task<StoreBranchSummary?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);
    Task<StoreBranchSummary?> GetMainBranchAsync(Guid tenantId, CancellationToken ct = default);
    Task<IReadOnlyList<StoreBranchSummary>> ListBranchesAsync(Guid tenantId, CancellationToken ct = default);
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
