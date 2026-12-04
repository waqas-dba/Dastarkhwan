namespace CoreKit.Store.Contracts;

/// <summary>
/// Store lifecycle (DK-STORE-01): a store is created as Draft, trades as Active, can be
/// Suspended (blocked, history preserved) and reactivated, and ends Closed — the only
/// terminal state. Transitions are validated server-side; Closed never reopens.
/// </summary>
public enum StoreStatus { Draft, Active, Suspended, Closed }

public sealed record StoreDto(Guid Id, Guid TenantId, string Name, string Slug,
    string? DescriptionShort, string? DescriptionFull, string? LogoUrl, string? CoverUrl,
    string? Phone, string? WhatsAppNumber, string? Email, string? WebsiteUrl,
    string DefaultCurrency, string DefaultLocale, bool IsPublic, StoreStatus Status,
    DateTime CreatedAtUtc, DateTime? UpdatedAtUtc);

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
    string? DefaultCurrency, string? DefaultLocale, bool IsPublic);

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
