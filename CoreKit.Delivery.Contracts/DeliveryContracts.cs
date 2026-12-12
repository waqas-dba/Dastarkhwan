namespace CoreKit.Delivery.Contracts;

/// <summary>
/// Delivery fulfilment state. Numeric values deliberately match the former
/// Orders FulfillmentStatus delivery values (AwaitingDispatch=2 ..
/// DeliveryFailed=5) so composed order DTOs keep their wire numbers.
/// String-stored in the delivery schema like every module enum.
/// </summary>
public enum DeliveryStatus
{
    AwaitingDispatch = 2,
    Dispatched = 3,
    Delivered = 4,
    DeliveryFailed = 5
}

/// <summary>The two delivery service-area shapes: wire values of the
/// branch delivery settings' area type. Moved from Store.Contracts with
/// the Delivery module extraction; stored and compared lowercase.</summary>
public static class DeliveryAreaTypes
{
    public const string Radius = "radius";
    public const string Polygon = "polygon";
}

/// <summary>Existing permission strings reused for parity — no new
/// permissions, no role-template churn.</summary>
public static class DeliveryPermissionNames
{
    public const string SettingsManage = "store.manage";
    public const string BoardView = "orders.view";
    public const string Update = "orders.update";
}

public static class DeliveryFeatureKeys
{
    public const string Delivery = "ordering.delivery";
}

/// <summary>One branch's delivery settings as staff read/write them.
/// BranchLatitude/BranchLongitude echo the branch marker (Store-owned)
/// so the settings surface can draw the area without a second read.</summary>
public sealed record BranchDeliverySettingsDto(Guid BranchId, bool Enabled,
    decimal DeliveryFeeAmount, decimal? DeliveryRadiusKm,
    string DeliveryAreaType, IReadOnlyList<GeoPointDto>? DeliveryPolygon,
    decimal? BranchLatitude, decimal? BranchLongitude,
    // D-03: optimistic-concurrency stamp (empty when no settings row yet).
    Guid ConcurrencyStamp = default);

/// <summary>Full replace of a branch's delivery settings, including the
/// enabled toggle (formerly the Store channels operation's delivery leg).
/// A null DeliveryPolygon means "keep the stored ring"; a null/blank
/// DeliveryAreaType means radius. Enabling requires the
/// ordering.delivery entitlement; disabling is always allowed.</summary>
public sealed record UpdateDeliverySettingsRequest(bool Enabled,
    decimal DeliveryFeeAmount, decimal? DeliveryRadiusKm,
    string? DeliveryAreaType = null, IReadOnlyList<GeoPointDto>? DeliveryPolygon = null,
    // D-03: stamp the caller read; mismatch answers
    // delivery.concurrency_conflict instead of silently overwriting.
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>Staff serviceability check input: the customer's pin, when known.</summary>
public sealed record DeliveryCheckRequest(decimal? Latitude, decimal? Longitude);

/// <summary>
/// The serviceability + fee verdict. ReasonCode is a stable machine code:
/// "available", "delivery_disabled", "delivery_not_entitled",
/// "pin_required", "out_of_area", "branch_not_found".
/// PinRequired is true only when a radius/polygon area is configured.
/// DistanceKm is the rounded (2dp) branch→customer distance when both
/// pins exist, regardless of verdict; the radius comparison itself uses
/// the unrounded value (placement parity).
/// </summary>
public sealed record DeliveryQuoteDto(bool IsAvailable, string ReasonCode, string Message,
    decimal DeliveryFeeAmount, decimal? DistanceKm, bool PinRequired);

/// <summary>One delivery job: the delivery-owned fulfilment state of one order.</summary>
public sealed record DeliveryJobDto(Guid OrderId, Guid BranchId, DeliveryStatus Status,
    Guid? AssignedRiderUserId, DateTime? AssignedRiderAtUtc, Guid? AssignedRiderByUserId,
    DateTime? DispatchedAtUtc, DateTime? DeliveredAtUtc,
    DateTime CreatedAtUtc, DateTime? UpdatedAtUtc, Guid ConcurrencyStamp,
    // D-08: true when the order was cancelled/rejected — the job is void
    // (terminal presentation), rider assignment is cleared, and no
    // transition can advance it. Status keeps the last fulfilment value
    // for history; IsVoid is the terminal signal FE must render.
    bool IsVoid = false,
    // D-07: true when no job row exists yet (placement-time creation
    // failed and the heal sweep has not run) — countable/observable
    // instead of indistinguishable from a real AwaitingDispatch job.
    bool IsSynthetic = false);

/// <summary>One append-only delivery history entry (actor/time/reason).</summary>
public sealed record DeliveryHistoryDto(Guid Id, Guid OrderId,
    DeliveryStatus? FromStatus, DeliveryStatus ToStatus,
    string? Reason, Guid? ActorUserId, DateTime CreatedAtUtc);

/// <summary>One rider-assignment history entry (D-02): who was assigned
/// or unassigned, by whom, when. PreviousRiderUserId is the rider being
/// replaced (null on first assignment / after unassign).</summary>
public sealed record DeliveryAssignmentHistoryDto(Guid Id, Guid OrderId,
    Guid? RiderUserId, Guid? PreviousRiderUserId, Guid? AssignedByUserId,
    DateTime CreatedAtUtc);

/// <summary>Job + history + the order facts the detail surface composes.</summary>
public sealed record DeliveryOrderDetailDto(DeliveryJobDto Job,
    IReadOnlyList<DeliveryHistoryDto> History, DeliveryOrderFactsDto Order,
    IReadOnlyList<DeliveryAssignmentHistoryDto>? AssignmentHistory = null);

/// <summary>One board row: job state composed with order facts.</summary>
public sealed record DeliveryBoardItemDto(Guid OrderId, string OrderNumber, Guid BranchId,
    DeliveryStatus DeliveryStatus, string OrderStatus,
    string CustomerName, string CustomerPhone,
    string? DeliveryAddress, string? DeliveryInstructions,
    decimal? DeliveryLatitude, decimal? DeliveryLongitude,
    decimal Total, string Currency, decimal DeliveryCharge,
    Guid? AssignedRiderUserId, DateTime? AssignedRiderAtUtc,
    DateTime? DispatchedAtUtc, DateTime? DeliveredAtUtc, DateTime CreatedAtUtc,
    // D-03: the job stamp the board read — assign/transition send it back
    // as ExpectedConcurrencyStamp. Empty for a synthetic (missing) job.
    Guid ConcurrencyStamp = default,
    bool IsSynthetic = false);

/// <summary>Assigns (or, with null, unassigns) the rider. Membership only.
/// ExpectedConcurrencyStamp (D-03) is the job stamp the caller read.</summary>
public sealed record AssignDeliveryRiderRequest(Guid? RiderUserId,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>Advances the delivery lifecycle; reason recorded on history.</summary>
public sealed record DeliveryTransitionRequest(DeliveryStatus TargetStatus,
    string? Reason = null, Guid? ExpectedConcurrencyStamp = null);

public sealed record DeliveryFailure(string Code, string Message, int HttpStatus);

public sealed class DeliveryResult<T>
{
    private DeliveryResult(T? value, DeliveryFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public DeliveryFailure? Failure { get; }
    public static DeliveryResult<T> Success(T value) => new(value, null);
    public static DeliveryResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new DeliveryFailure(code, message, httpStatus));
}

// ---------------------------------------------------------------------------
// Ports (implemented in Integration over Store/Orders/Subscription/Tenant
// contracts; Delivery never references those modules' contracts)
// ---------------------------------------------------------------------------

/// <summary>Branch facts Delivery needs from Store: existence inside the
/// tenant, the marker pin, the closed-freeze verdict (store or branch
/// Closed), and the display name. Null = branch not in this tenant
/// (foreign ≡ missing).</summary>
public sealed record DeliveryBranchFactsDto(Guid BranchId, string Name,
    decimal? Latitude, decimal? Longitude, bool IsStoreClosed, bool IsBranchClosed);

public interface IDeliveryBranchPort
{
    Task<DeliveryBranchFactsDto?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);
    /// <summary>Batch twin: facts for the branches that exist in the
    /// tenant (missing/foreign absent), one query for the set.</summary>
    Task<IReadOnlyList<DeliveryBranchFactsDto>> GetBranchesAsync(Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct = default);
}

/// <summary>Same-tenant staff membership, oracle-free: non-member,
/// cross-tenant and unanswerable all answer false.</summary>
public interface IDeliveryMembershipPort
{
    Task<bool> IsTenantMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default);
}

/// <summary>The ordering.delivery boolean entitlement, fail-closed.</summary>
public interface IDeliveryEntitlementPort
{
    Task<bool> HasDeliveryEntitlementAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>Order facts for board/detail/transition guards. OrderType and
/// OrderStatus travel as their stored names ("Delivery", "Ready", …) so
/// Delivery takes no Orders.Contracts reference. IsTerminal covers
/// Completed/Rejected/Cancelled.</summary>
public sealed record DeliveryOrderFactsDto(Guid OrderId, Guid TenantId, Guid BranchId,
    string OrderNumber, string OrderType, string OrderStatus, bool IsTerminal,
    string CustomerName, string CustomerPhone,
    string? DeliveryAddress, string? DeliveryInstructions,
    decimal? DeliveryLatitude, decimal? DeliveryLongitude,
    decimal Total, string Currency, decimal DeliveryCharge, DateTime CreatedAtUtc);

/// <summary>Board order facts with truncation signal (audit D-04).</summary>
public sealed record DeliveryBoardFactsDto(IReadOnlyList<DeliveryOrderFactsDto> Items,
    int TotalActive, bool Truncated);

/// <summary>The staff board: rows plus the active total/truncation
/// signal. The HTTP body stays the bare row array (FE contract); the
/// signal rides response headers.</summary>
public sealed record DeliveryBoardDto(IReadOnlyList<DeliveryBoardItemDto> Items,
    int TotalActive, bool Truncated);

public interface IDeliveryOrderPort
{
    Task<DeliveryOrderFactsDto?> GetOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
    /// <summary>Delivery-type orders of the tenant for the board, newest
    /// first, optionally one branch. Cancelled/Rejected never appear;
    /// active capped oldest-first with truncation signal, Completed
    /// bounded to the newest 200.</summary>
    Task<DeliveryBoardFactsDto> ListDeliveryOrdersAsync(Guid tenantId, Guid? branchId, CancellationToken ct = default);
}

/// <summary>Permission re-check port (Access authority via Integration).</summary>
public interface IDeliveryPermissionChecker
{
    Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default);
    Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default);
}

/// <summary>Review R3 (M-1): COD-collected fact for the Delivered gate,
/// implemented in Integration over Payments. True includes zero-total /
/// already-paid orders (outstanding &lt;= 0).</summary>
public interface IDeliveryCodPort
{
    Task<bool> IsCodCollectedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
}

/// <summary>Tenant-active (T-3) port, fail-closed.</summary>
public interface IDeliveryTenantStatusChecker
{
    Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default);
}

// ---------------------------------------------------------------------------
// Service
// ---------------------------------------------------------------------------

public interface IDeliveryService
{
    /// <summary>Staff settings read (store.manage OR orders.view).</summary>
    Task<DeliveryResult<BranchDeliverySettingsDto>> GetSettingsAsync(Guid branchId, CancellationToken ct = default);

    /// <summary>Staff settings replace (fresh store.manage; entitlement
    /// checked when enabling; closed freeze).</summary>
    Task<DeliveryResult<BranchDeliverySettingsDto>> UpdateSettingsAsync(Guid branchId, UpdateDeliverySettingsRequest request, CancellationToken ct = default);

    /// <summary>System-scope settings read for public profile/completeness/
    /// placement composition. No permission; explicit tenant; defaults
    /// (disabled, fee 0, radius) when no row exists; null only when the
    /// branch does not exist in the tenant.</summary>
    Task<BranchDeliverySettingsDto?> GetSettingsForBranchSystemAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);

    /// <summary>Batch system read keyed by branch id (missing branches absent).</summary>
    Task<IReadOnlyDictionary<Guid, BranchDeliverySettingsDto>> GetSettingsForBranchesSystemAsync(Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct = default);

    /// <summary>Serviceability + fee quote with exact former placement
    /// semantics. Trusted server callers; explicit tenant.</summary>
    Task<DeliveryQuoteDto> QuoteAsync(Guid tenantId, Guid branchId, decimal? latitude, decimal? longitude, CancellationToken ct = default);

    /// <summary>Staff wrapper over QuoteAsync (orders.view).</summary>
    Task<DeliveryResult<DeliveryQuoteDto>> CheckAsync(Guid branchId, DeliveryCheckRequest request, CancellationToken ct = default);

    /// <summary>Idempotently create the AwaitingDispatch job at placement.</summary>
    Task EnsureJobAsync(Guid tenantId, Guid orderId, Guid branchId, CancellationToken ct = default);

    Task<DeliveryResult<DeliveryJobDto>> AssignRiderAsync(Guid orderId, AssignDeliveryRiderRequest request, CancellationToken ct = default);

    Task<DeliveryResult<DeliveryJobDto>> TransitionAsync(Guid orderId, DeliveryTransitionRequest request, CancellationToken ct = default);

    /// <summary>Staff job+history+order-facts read (orders.view).</summary>
    Task<DeliveryResult<DeliveryOrderDetailDto>> GetJobAsync(Guid orderId, CancellationToken ct = default);

    /// <summary>Batch job summaries for Orders DTO enrichment, keyed by
    /// order id. Trusted server callers; explicit tenant.</summary>
    Task<IReadOnlyDictionary<Guid, DeliveryJobDto>> GetJobsAsync(Guid tenantId, IReadOnlyList<Guid> orderIds, CancellationToken ct = default);

    /// <summary>Delivery history for one order (Orders detail merge).
    /// Trusted server callers; explicit tenant.</summary>
    Task<IReadOnlyList<DeliveryHistoryDto>> GetHistoryAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);

    /// <summary>Staff board read (orders.view).</summary>
    Task<DeliveryResult<DeliveryBoardDto>> GetBoardAsync(Guid? branchId, DeliveryStatus? status, CancellationToken ct = default);

    /// <summary>Sync hook when an order is cancelled/rejected (D-08):
    /// voids the job — clears the rider, stamps IsVoid, writes history —
    /// so a cancelled order never presents as live dispatch work.
    /// Idempotent; a Delivered job is left untouched.</summary>
    Task OnOrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);

    /// <summary>D-07 heal sweep: create missing jobs for the given active
    /// delivery orders (placement-time creation is post-commit and can
    /// fail). Returns how many jobs were created. Trusted system callers.</summary>
    Task<int> HealMissingJobsAsync(Guid tenantId,
        IReadOnlyList<(Guid OrderId, Guid BranchId)> orders, CancellationToken ct = default)
        => Task.FromResult(0);

    /// <summary>Orders completion guard: true when the job is Delivered.
    /// A missing job answers false (fail closed).</summary>
    Task<bool> IsDeliveredAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
}

/// <summary>Audit F-04: permanent tenant deletion purge. Trusted system
/// callers only (Integration TenantDeleted handler); idempotent. Audit
/// logs are retained (forensic basis, no customer PII); everything else
/// tenant-owned in this module is deleted, releasing slug/host names.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
