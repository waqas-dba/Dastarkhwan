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
    /// <summary>MVP-18 branch-scoped delivery write reach.</summary>
    public const string BranchManage = "branches.manage";
    public const string BoardView = "orders.view";
    public const string Update = "orders.update";
}

public static class DeliveryFeatureKeys
{
    public const string Delivery = "ordering.delivery";
    /// <summary>Numeric limit: delivery areas (zones) allowed per branch.
    /// Absent/unconfigured = 0 for NEW zone creation (fail closed), but
    /// zones that already exist keep working for eligibility — a plan
    /// change never switches off a shop's saved areas.</summary>
    public const string MaxZonesPerBranch = "delivery.max_zones_per_branch";
}

/// <summary>Zone shapes. A polygon zone is a drawn ring; a circle zone is
/// a distance around the branch pin (the former single radius area,
/// migrated into a circle zone so radius and drawn areas coexist as
/// zones of one branch).</summary>
public static class DeliveryZoneShapeTypes
{
    public const string Polygon = "polygon";
    public const string Circle = "circle";
}

/// <summary>One named delivery area of a branch. Polygon zones carry the
/// [lat,lng] ring; circle zones carry RadiusKm measured from the branch
/// pin. IsLegacyOrigin marks the zone migrated from the former single
/// radius/polygon setting (the settings geometry echo reads it).</summary>
public sealed record DeliveryZoneDto(Guid Id, Guid BranchId, string Name,
    string ShapeType, IReadOnlyList<GeoPointDto>? Polygon, decimal? RadiusKm,
    bool IsActive, bool IsLegacyOrigin, Guid ConcurrencyStamp,
    DateTime CreatedAtUtc, DateTime? UpdatedAtUtc);

public sealed record CreateDeliveryZoneRequest(string Name, string ShapeType,
    IReadOnlyList<GeoPointDto>? Polygon = null, decimal? RadiusKm = null,
    bool IsActive = true);

public sealed record UpdateDeliveryZoneRequest(string Name, string ShapeType,
    IReadOnlyList<GeoPointDto>? Polygon = null, decimal? RadiusKm = null,
    bool IsActive = true, Guid? ExpectedConcurrencyStamp = null);

/// <summary>Plan allowance for zones on one branch, honest about
/// downgrade: Used may exceed Limit (OverLimit) — existing zones stay,
/// only creating more is refused. Configured=false means the plan does
/// not include the key at all (limit 0 for creation).</summary>
public sealed record DeliveryZoneAllowanceDto(bool Configured, bool Unlimited,
    int Limit, int Used, bool OverLimit);

/// <summary>Zone list for a branch plus its plan allowance and the
/// platform caps the editor must mirror (polygon points + circle
/// radius metres, Delivery:MaxZonePolygonPoints /
/// Delivery:MaxZoneRadiusMeters).</summary>
public sealed record DeliveryZonesDto(Guid BranchId,
    IReadOnlyList<DeliveryZoneDto> Zones, DeliveryZoneAllowanceDto Allowance,
    int MaxPolygonPoints, int MaxZoneRadiusMeters = 100_000);

/// <summary>Resolved delivery.max_zones_per_branch (port answer).</summary>
public sealed record DeliveryZoneLimitDto(bool Configured, bool Unlimited, int Limit)
{
    public static DeliveryZoneLimitDto NotConfigured => new(false, false, 0);
}

/// <summary>One branch's delivery settings as staff read/write them.
/// BranchLatitude/BranchLongitude echo the branch marker (Store-owned)
/// so the settings surface can draw the area without a second read.</summary>
public sealed record BranchDeliverySettingsDto(Guid BranchId, bool Enabled,
    decimal DeliveryFeeAmount, decimal? DeliveryRadiusKm,
    string DeliveryAreaType, IReadOnlyList<GeoPointDto>? DeliveryPolygon,
    decimal? BranchLatitude, decimal? BranchLongitude,
    // D-03: optimistic-concurrency stamp (empty when no settings row yet).
    Guid ConcurrencyStamp = default,
    // Multiple delivery zones: every zone of the branch (active and
    // inactive). The geometry fields above are a derived echo of the
    // legacy-origin/first active zone for older consumers; Zones is the
    // truth. Null only on constructions predating zones.
    IReadOnlyList<DeliveryZoneDto>? Zones = null);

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
/// "cash_on_delivery_off", "no_delivery_area", "pin_required",
/// "out_of_area", "branch_not_found". Delivery fails closed
/// (E-04/OB-06): no active area (no zones and no legacy geometry,
/// or zones saved but all off) is never address-only/unlimited,
/// and cash-on-delivery off (E-03, the only delivery payment)
/// makes delivery ineligible.
/// PinRequired is true only when an ACTIVE area exists for a pin to
/// match — it never asks for a pin no area could accept.
/// DistanceKm is the rounded (2dp) branch→customer distance when both
/// pins exist, regardless of verdict; the radius comparison itself uses
/// the unrounded value (placement parity).
/// </summary>
public sealed record DeliveryQuoteDto(bool IsAvailable, string ReasonCode, string Message,
    decimal DeliveryFeeAmount, decimal? DistanceKm, bool PinRequired,
    // The active zone the customer pin matched (placement snapshots id +
    // name onto the order; no FK — zone edit/delete never rewrites
    // history). Null when no zone matched (legacy single area).
    Guid? MatchedZoneId = null, string? MatchedZoneName = null);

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
    bool IsSynthetic = false,
    // Q-14 (L6-06): matched delivery-area name as sold (snapshot).
    string? DeliveryZoneName = null);

/// <summary>Assigns (or, with null, unassigns) the rider. Membership only.
/// ExpectedConcurrencyStamp (D-03) is the job stamp the caller read.</summary>
public sealed record AssignDeliveryRiderRequest(Guid? RiderUserId,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>Advances the delivery lifecycle; reason recorded on history.</summary>
public sealed record DeliveryTransitionRequest(DeliveryStatus TargetStatus,
    string? Reason = null, Guid? ExpectedConcurrencyStamp = null);

/// <summary>OB-09: one field-level validation failure, additive beside the
/// failure's first-message detail. Field is the JSON (camelCase) name of the
/// caller's own input field ("" for a whole-form failure); Message is the
/// validator's plain words. The endpoint maps these into the canonical
/// problem's "errors" extension; existing clients reading only
/// errorCode/detail are unaffected.</summary>
public sealed record DeliveryFieldError(string Field, string Message);

public sealed record DeliveryFailure(string Code, string Message, int HttpStatus,
    IReadOnlyList<DeliveryFieldError>? FieldErrors = null);

public sealed class DeliveryResult<T>
{
    private DeliveryResult(T? value, DeliveryFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public DeliveryFailure? Failure { get; }
    public static DeliveryResult<T> Success(T value) => new(value, null);
    public static DeliveryResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new DeliveryFailure(code, message, httpStatus));
    /// <summary>OB-09: a validation failure carrying every field error;
    /// message stays the first error (first-error compatibility).</summary>
    public static DeliveryResult<T> Fail(string code, string message, int httpStatus,
        IReadOnlyList<DeliveryFieldError> fieldErrors)
        => new(default, new DeliveryFailure(code, message, httpStatus, fieldErrors));
}

// ---------------------------------------------------------------------------
// Ports (implemented in Integration over Store/Orders/Subscription/Tenant
// contracts; Delivery never references those modules' contracts)
// ---------------------------------------------------------------------------

/// <summary>Branch facts Delivery needs from Store: existence inside the
/// tenant, the marker pin, the closed-freeze verdict (store or branch
/// Closed), the display name, and whether cash on delivery is accepted
/// (E-03: COD is the only delivery payment, so off = delivery
/// ineligible in the quote, not just refused at placement). Null =
/// branch not in this tenant (foreign ≡ missing).</summary>
public sealed record DeliveryBranchFactsDto(Guid BranchId, string Name,
    decimal? Latitude, decimal? Longitude, bool IsStoreClosed, bool IsBranchClosed,
    // OB-06/OB-07 keep-complete facts, appended: IsBranchActive gates
    // the open-branch guards (Draft configuration stays unrestricted);
    // HasOtherChannel = dine-in/takeaway/WhatsApp configured (delivery
    // may not be switched off when it is the only way to order);
    // CashOnDeliveryEnabled = the COD leg delivery orders need.
    bool IsBranchActive = false, bool HasOtherChannel = false,
    bool CashOnDeliveryEnabled = true,
    // Delivery-channel pause (2027-01-02), appended: quote answers
    // delivery_paused while set, matching placement.
    bool DeliveryPaused = false);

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

    /// <summary>MVP-10 rider scoping: eligible = tenant member who can
    /// work delivery at THIS branch (tenant-wide orders.view, or a
    /// branch assignment at this branch carrying orders.view). Default
    /// keeps older fakes at membership-only; production overrides.</summary>
    Task<bool> IsEligibleRiderAsync(Guid tenantId, Guid branchId, Guid userId, CancellationToken ct = default)
        => IsTenantMemberAsync(tenantId, userId, ct);
}

/// <summary>The ordering.delivery boolean entitlement, fail-closed.</summary>
public interface IDeliveryEntitlementPort
{
    Task<bool> HasDeliveryEntitlementAsync(Guid tenantId, CancellationToken ct = default);
    /// <summary>delivery.max_zones_per_branch via GetEntitlementAsync
    /// Configured/Unlimited/Value (never the numeric-limit convenience
    /// whose null conflates unconfigured with unlimited). Default keeps
    /// older fakes compiling: not configured = no new zones.</summary>
    Task<DeliveryZoneLimitDto> GetZoneLimitAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(DeliveryZoneLimitDto.NotConfigured);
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
    decimal Total, string Currency, decimal DeliveryCharge, DateTime CreatedAtUtc,
    string? DeliveryZoneName = null);

/// <summary>Board order facts with truncation signal (audit D-04).</summary>
public sealed record DeliveryBoardFactsDto(IReadOnlyList<DeliveryOrderFactsDto> Items,
    int TotalActive, bool Truncated);

/// <summary>The staff board: rows plus the active total/truncation
/// signal. The HTTP body stays the bare row array (FE contract); the
/// signal rides response headers.</summary>
public sealed record DeliveryBoardDto(IReadOnlyList<DeliveryBoardItemDto> Items,
    int TotalActive, bool Truncated);

/// <summary>MVP-15: staff-inbox raise seam (rider assigned). Optional;
/// absent = no inbox row, assignment itself never depends on it.</summary>
public interface IDeliveryNotificationPort
{
    Task RiderAssignedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
}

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

    /// <summary>Zone list + plan allowance (store.manage OR orders.view).</summary>
    Task<DeliveryResult<DeliveryZonesDto>> ListZonesAsync(Guid branchId, CancellationToken ct = default)
        => Task.FromResult(DeliveryResult<DeliveryZonesDto>.Fail(
            "delivery.not_found", "Branch was not found.", 404));
    /// <summary>Create a zone (fresh store.manage; plan allowance enforced
    /// atomically under a per-branch advisory lock).</summary>
    Task<DeliveryResult<DeliveryZoneDto>> CreateZoneAsync(Guid branchId, CreateDeliveryZoneRequest request, CancellationToken ct = default)
        => Task.FromResult(DeliveryResult<DeliveryZoneDto>.Fail(
            "delivery.not_found", "Branch was not found.", 404));
    Task<DeliveryResult<DeliveryZoneDto>> UpdateZoneAsync(Guid branchId, Guid zoneId, UpdateDeliveryZoneRequest request, CancellationToken ct = default)
        => Task.FromResult(DeliveryResult<DeliveryZoneDto>.Fail(
            "delivery.not_found", "Delivery area was not found.", 404));
    Task<DeliveryResult<DeliveryZoneDto>> SetZoneActiveAsync(Guid branchId, Guid zoneId, bool isActive, CancellationToken ct = default)
        => Task.FromResult(DeliveryResult<DeliveryZoneDto>.Fail(
            "delivery.not_found", "Delivery area was not found.", 404));
    /// <summary>Safe delete: orders keep their zone snapshot (no FK).</summary>
    Task<DeliveryResult<bool>> DeleteZoneAsync(Guid branchId, Guid zoneId, CancellationToken ct = default)
        => Task.FromResult(DeliveryResult<bool>.Fail(
            "delivery.not_found", "Delivery area was not found.", 404));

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
