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
/// (STR-DB-007): ST-03 reports them; the entitlement-checked enable/disable
/// operations are ST-07. Code is the branch's public identity under the store slug
/// (D-049) and is immutable — no request record carries it after creation.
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
