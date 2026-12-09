namespace CoreKit.Orders.Contracts;

/// <summary>
/// How an order ARRIVED (design §8): provenance, not fulfilment. Deliberately NOT
/// Store/Catalog's BranchChannel — those are fulfilment-channel applicability sets.
/// Website orders are placed by customers on the public surface; Staff orders are
/// entered by a staff member (counter / phone); WhatsApp orders are entered by a
/// staff member from a WhatsApp conversation (manual entry only — no WhatsApp
/// Business API automation in this module).
/// </summary>
public enum OrderChannel { Website = 0, Staff = 1, WhatsApp = 2 }

/// <summary>How the order is fulfilled. There is deliberately no DineIn value:
/// D-004's dine-in amendment is still pending, so dine-in ordering is excluded
/// even though Store carries dine-in capability foundations.</summary>
public enum OrderType { Takeaway = 0, WalkIn = 1, Delivery = 2 }

/// <summary>
/// The order lifecycle (design §8): PendingConfirmation → Confirmed → Preparing →
/// Ready → Completed, with Rejected and Cancelled as exits. The legal moves live
/// in exactly one place — the OrderStatusTransitions table in CoreKit.Orders —
/// and every move writes an ORD_OrderStatusHistory row in the same transaction.
/// </summary>
public enum OrderStatus
{
    PendingConfirmation = 0,
    Confirmed = 1,
    Preparing = 2,
    Ready = 3,
    Completed = 4,
    Rejected = 5,
    Cancelled = 6
}

/// <summary>
/// Payment state, kept SEPARATE from the order lifecycle (design §8): an order's
/// status never implies it is paid. Cash stays Unpaid until an authorized staff
/// member records collection (payments.confirm). PartiallyPaid / split payments
/// are excluded (PR §8 defers them). PaymentStatus changes ONLY through the
/// payment-recording path — never through order-status transitions or client input.
/// </summary>
public enum PaymentStatus { Unpaid = 0, Pending = 1, Paid = 2, Failed = 3, Refunded = 4 }

/// <summary>
/// Fulfillment state, kept SEPARATE from the order lifecycle (design §8).
/// Takeaway/WalkIn orders use AwaitingPickup → HandedOver; Delivery orders use
/// AwaitingDispatch → Dispatched → Delivered (or DeliveryFailed). Fulfillment
/// advances only from Ready, and Completed requires the terminal-for-type value
/// (HandedOver / Delivered).
/// </summary>
public enum FulfillmentStatus
{
    AwaitingPickup = 0,
    HandedOver = 1,
    AwaitingDispatch = 2,
    Dispatched = 3,
    Delivered = 4,
    DeliveryFailed = 5
}

/// <summary>
/// How a customer payment was collected (design §11/§22: D-013's selection is
/// formally unconfirmed; the MVP records Cash and manual bank transfer only —
/// no online gateway). This vocabulary is Orders' own: Subscription's payment
/// methods are subscription-billing only (D-037(e)) and are never reused here.
/// </summary>
public enum OrderPaymentMethod { Cash = 0, BankTransferManual = 1 }

/// <summary>Who performed a status transition, recorded on every history row.</summary>
public enum OrderActorKind { Staff = 0, Customer = 1, System = 2 }

/// <summary>
/// The shape of an order-level discount (D-118, F1): None (no discount),
/// Percent (DiscountValue is a percentage of the subtotal) or FixedAmount
/// (DiscountValue is a money amount taken off the subtotal). One discount
/// per order, staff-plane only, gated by the orders.discount permission —
/// public customers can never self-discount. String-stored like every
/// Orders enum.
/// </summary>
public enum OrderDiscountType { None = 0, Percent = 1, FixedAmount = 2 }

// ---------------------------------------------------------------------------
// Lines and creation
// ---------------------------------------------------------------------------

/// <summary>One line an order wants to buy: the published menu item (placement)
/// it refers to, the chosen variant (optional) and modifiers, with a quantity
/// and an optional kitchen note. Carries NO price — the server prices every line
/// through Catalog's ICatalogOrderValidator, the only pricing authority.</summary>
public sealed record OrderLineRequest(Guid MenuItemId, Guid? VariantId,
    IReadOnlyList<Guid> ModifierIds, int Quantity, string? Notes = null);

/// <summary>
/// Creates an order on the staff plane (design §10): Channel is Staff (counter /
/// phone entry) or WhatsApp (manual entry from a WhatsApp conversation). Tenant,
/// store and totals are server-derived — the request carries the branch only.
/// IdempotencyKey follows the Subscription precedent (§14): the same key with
/// the same details returns the existing order; the same key with different
/// details answers orders.idempotency_conflict (409).
/// </summary>
public sealed record CreateStaffOrderRequest(Guid BranchId, OrderChannel Channel, OrderType OrderType,
    IReadOnlyList<OrderLineRequest> Lines, string CustomerName, string CustomerPhone,
    string IdempotencyKey, string? DeliveryAddress = null, string? DeliveryInstructions = null,
    string? Notes = null,
    // D-118 (F1): the optional order-level discount — staff plane ONLY (the
    // public request carries no discount fields at all, so a customer can
    // never self-discount). When DiscountType is not None, DiscountValue
    // and a non-blank DiscountReason are required, and the caller must hold
    // the orders.discount permission (fresh-checked in the service).
    OrderDiscountType DiscountType = OrderDiscountType.None, decimal? DiscountValue = null,
    string? DiscountReason = null,
    // D-120 (F4): the customer's delivery location, appended optional —
    // both-or-neither, range-checked like Store's branch-marker rules.
    // Consulted at placement only when the branch configures a delivery
    // radius; snapshotted onto the order with the computed distance.
    decimal? DeliveryLatitude = null, decimal? DeliveryLongitude = null);

/// <summary>
/// Places an order on the public plane (design §10): the anonymous Website
/// channel. The store and branch are addressed by slug + branch code at the
/// service boundary, never by Guid. ExpectedTotal is the total the customer saw:
/// when it differs from the server-recalculated total, placement answers
/// orders.price_changed and creates NOTHING (spec §7.1).
/// </summary>
public sealed record PublicOrderRequest(IReadOnlyList<OrderLineRequest> Lines,
    string CustomerName, string CustomerPhone, OrderType OrderType, string IdempotencyKey,
    decimal? ExpectedTotal = null, string? DeliveryAddress = null,
    string? DeliveryInstructions = null, string? Notes = null,
    // D-120 (F4): the customer's delivery location — same appended optional
    // pair as the staff request. A public out-of-area refusal answers
    // orders.delivery_out_of_area and does NOT collapse to
    // orders.not_found: it is not an existence signal (the customer
    // addressed the branch themselves), so it passes through like
    // orders.price_changed.
    decimal? DeliveryLatitude = null, decimal? DeliveryLongitude = null);

/// <summary>What a public placement returns: the speakable order number and its
/// status — nothing else (no internal ids, no tenant/store detail).</summary>
public sealed record PublicOrderPlacementDto(string OrderNumber, OrderStatus Status);

/// <summary>The minimal public status projection: reachable only with the order
/// number AND the customer's phone, so the surface is no enumeration oracle.</summary>
public sealed record PublicOrderStatusDto(string OrderNumber, OrderStatus Status,
    PaymentStatus PaymentStatus, FulfillmentStatus FulfillmentStatus,
    decimal Total, string Currency, DateTime CreatedAtUtc);

// ---------------------------------------------------------------------------
// Reads
// ---------------------------------------------------------------------------

/// <summary>One modifier snapshot on an order line: the name and price delta AS
/// SOLD (design §9 snapshot rule) — later catalog renames/reprices never rewrite it.</summary>
public sealed record OrderItemModifierDto(Guid ModifierId, string ModifierName, decimal PriceDelta);

/// <summary>One order line with its full snapshot: product/variant/modifier names
/// and prices as returned by the Catalog validator at placement time.</summary>
public sealed record OrderItemDto(Guid Id, Guid MenuItemId, Guid? VariantId,
    string ProductName, string? ProductNameUrdu, string? VariantName,
    int Quantity, decimal UnitPrice, decimal LineTotal, string? Notes,
    IReadOnlyList<OrderItemModifierDto> Modifiers);

/// <summary>One append-only status-history entry: every transition writes one,
/// in the same transaction as the transition itself.</summary>
public sealed record OrderStatusHistoryDto(Guid Id, OrderStatus? FromStatus, OrderStatus ToStatus,
    Guid? ActorUserId, OrderActorKind ActorKind, string? Reason, DateTime CreatedAtUtc);

/// <summary>One append-only recorded payment. Payments are never edited or
/// deleted; a correction is a new business event, not a rewrite.</summary>
public sealed record OrderPaymentDto(Guid Id, Guid OrderId, OrderPaymentMethod Method, decimal Amount,
    PaymentStatus Status, Guid? RecordedByUserId, string? Reference, DateTime CreatedAtUtc);

/// <summary>The full order read: header, snapshot lines, status history and payments.</summary>
public sealed record OrderDetailDto(Guid Id, Guid TenantId, Guid StoreId, Guid BranchId,
    string OrderNumber, OrderChannel Channel, OrderType OrderType,
    OrderStatus Status, PaymentStatus PaymentStatus, FulfillmentStatus FulfillmentStatus,
    string CustomerName, string CustomerPhone, string? DeliveryAddress, string? DeliveryInstructions,
    string? Notes, decimal Subtotal, decimal DeliveryCharge,
    // D-118 (F1): the money snapshots, inserted after DeliveryCharge (the
    // one constructor call is ProjectDetail in OrderService). DiscountValue
    // is the percent or fixed amount AS ENTERED; DiscountAmount is the
    // computed money taken off; TaxRatePercent/TaxAmount are the store rate
    // at placement and the tax computed on the discounted base.
    OrderDiscountType DiscountType, decimal DiscountValue, decimal DiscountAmount, string? DiscountReason,
    decimal TaxRatePercent, decimal TaxAmount,
    decimal Total, string Currency,
    decimal AmountPaid, decimal AmountRefunded, Guid? CreatedByUserId, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    Guid ConcurrencyStamp, IReadOnlyList<OrderItemDto> Items,
    IReadOnlyList<OrderStatusHistoryDto> History, IReadOnlyList<OrderPaymentDto> Payments,
    // D-120 (F4): the delivery completion facts, appended at the end. The
    // rider assignment (user, when, and which staff member assigned them —
    // null rider = unassigned) and the placement geo snapshots (the
    // customer's coordinates as supplied and the branch→customer distance
    // computed at placement, the audit evidence for the area decision).
    Guid? AssignedRiderUserId = null, DateTime? AssignedRiderAtUtc = null,
    Guid? AssignedRiderByUserId = null,
    decimal? DeliveryLatitude = null, decimal? DeliveryLongitude = null,
    decimal? DeliveryDistanceKm = null);

/// <summary>The list projection: header fields only — items are never loaded for a list.</summary>
public sealed record OrderSummaryDto(Guid Id, string OrderNumber, Guid BranchId,
    OrderChannel Channel, OrderType OrderType, OrderStatus Status,
    PaymentStatus PaymentStatus, FulfillmentStatus FulfillmentStatus,
    string CustomerName, decimal Total, string Currency, decimal AmountPaid,
    DateTime CreatedAtUtc,
    // D-120 (F4): the assigned rider, appended — a list reader can show
    // which deliveries are still unassigned without opening every order.
    Guid? AssignedRiderUserId = null);

/// <summary>List filters (design §10): status, channel, type, date range and a
/// search over order number / customer phone. Paging is bounded by the service.</summary>
public sealed record OrderListQuery(OrderStatus? Status = null, OrderChannel? Channel = null,
    OrderType? OrderType = null, Guid? BranchId = null, DateTime? FromUtc = null, DateTime? ToUtc = null,
    string? Search = null, int Page = 1, int PageSize = 20);

/// <summary>
/// One kitchen-queue entry (design §10.4): item snapshots and the customer NAME
/// for handover only. Deliberately carries NO payment data and NO customer
/// phone or address — the kitchen projection is a need-to-know surface.
/// </summary>
public sealed record KitchenOrderDto(Guid Id, string OrderNumber, OrderType OrderType,
    OrderStatus Status, string CustomerName, string? Notes, DateTime CreatedAtUtc,
    IReadOnlyList<OrderItemDto> Items);

/// <summary>
/// The reporting summary (design §10): counts by status/channel/type, sales
/// totals counted from COMPLETED orders only, and collected vs outstanding kept
/// as separate figures — collected is money actually recorded, never a synonym
/// for order totals.
/// </summary>
public sealed record OrderSummaryReportDto(DateTime FromUtc, DateTime ToUtc, Guid? BranchId,
    int TotalOrders, IReadOnlyDictionary<OrderStatus, int> CountByStatus,
    IReadOnlyDictionary<OrderChannel, int> CountByChannel,
    IReadOnlyDictionary<OrderType, int> CountByType,
    decimal SalesTotal, decimal CollectedAmount, decimal OutstandingAmount, string Currency,
    // D-115 (N-04): money collected on orders that were later cancelled or
    // rejected and has NOT yet been refunded. Held cash must never vanish
    // from reporting just because the order left the live set: it stays
    // visible here until a refund is recorded, and RefundedAmount tracks
    // what has already been handed back across the whole range.
    decimal HeldOnCancelledAmount = 0m, decimal RefundedAmount = 0m,
    // D-118 (F1): the money breakouts over COMPLETED orders only — the same
    // set SalesTotal counts, so the report reconciles exactly:
    // SalesTotal == SubtotalTotal − DiscountAmountTotal + TaxAmountTotal
    // + DeliveryChargeTotal.
    decimal SubtotalTotal = 0m, decimal DiscountAmountTotal = 0m,
    decimal TaxAmountTotal = 0m, decimal DeliveryChargeTotal = 0m);

/// <summary>The public status-lookup request body (D-115, N-20): the
/// customer's phone travels in a POST body, never in a URL query string
/// (URLs are logged by proxies and browsers; a phone number is PII).</summary>
public sealed record PublicOrderStatusRequest(string Phone);

// ---------------------------------------------------------------------------
// Receipt (D-119, F2 — PRD §8)
// ---------------------------------------------------------------------------

/// <summary>
/// The itemized bill for one order (D-119, F2): a pure READ MODEL over the
/// order's frozen placement snapshots — there is no invoice table, because
/// PRD §8's separate orders/invoices/payments are already satisfied
/// structurally (payments are ORD_OrderPayments rows; the receipt is the
/// itemized rendering of one order + its payments). Every money figure is
/// the snapshot taken at placement, never recomputed from live settings:
/// Total == (Subtotal − DiscountAmount) + TaxAmount + DeliveryCharge, and
/// OutstandingAmount == Total − (AmountPaid − AmountRefunded) — a negative
/// outstanding would be change due, which the payment path's
/// exact-balance rule makes unreachable in practice. BranchName and
/// StoreSlug are display identity resolved through Store's contracts;
/// the staff plane carries no store NAME (the staff UI already knows its
/// store) — the public receipt below composes it at the endpoint.
/// </summary>
public sealed record OrderReceiptDto(Guid OrderId, string OrderNumber, Guid BranchId, string BranchName,
    string StoreSlug, OrderChannel Channel, OrderType OrderType, OrderStatus Status,
    PaymentStatus PaymentStatus, FulfillmentStatus FulfillmentStatus,
    string CustomerName, string CustomerPhone, string? DeliveryAddress, string? Notes,
    IReadOnlyList<OrderItemDto> Items,
    decimal Subtotal, OrderDiscountType DiscountType, decimal DiscountValue, decimal DiscountAmount, string? DiscountReason,
    decimal TaxRatePercent, decimal TaxAmount, decimal DeliveryCharge, decimal Total, string Currency,
    decimal AmountPaid, decimal AmountRefunded, decimal OutstandingAmount,
    DateTime CreatedAtUtc, IReadOnlyList<OrderPaymentDto> Payments);

/// <summary>One modifier on a public receipt line (D-119 review fix-up):
/// name and price delta AS SOLD only — deliberately NO ModifierId, so the
/// anonymous surface never carries an internal Guid.</summary>
public sealed record PublicOrderReceiptModifierDto(string ModifierName, decimal PriceDelta);

/// <summary>One line on the public receipt (D-119 review fix-up): the item
/// snapshot (names and prices as sold) with NO internal ids — no line Id,
/// no MenuItemId, no VariantId. The staff receipt keeps using
/// <see cref="OrderItemDto"/> unchanged; this projection exists so the
/// anonymous endpoint can never serialize an internal Guid by accident.</summary>
public sealed record PublicOrderReceiptItemDto(string ProductName, string? ProductNameUrdu,
    string? VariantName, int Quantity, decimal UnitPrice, decimal LineTotal, string? Notes,
    IReadOnlyList<PublicOrderReceiptModifierDto> Modifiers);

/// <summary>
/// The public (customer) receipt projection: the same snapshot figures as
/// the staff receipt, on the public plane's need-to-know discipline — no
/// internal Guids, no customer phone, no discount internals beyond the
/// amount taken off. StoreName is NOT an Orders fact (no cross-module
/// contract exposes the store display name): the service leaves it empty
/// and the Integration endpoint composes the final DTO with the name from
/// Store's IStorePublicProfile — composition above the module, the ST-09
/// pattern. Its lines are the dedicated id-free
/// <see cref="PublicOrderReceiptItemDto"/> projection (D-119 review
/// fix-up), never the staff <see cref="OrderItemDto"/>.
/// </summary>
public sealed record PublicOrderReceiptDto(string OrderNumber, string BranchName, string StoreName,
    OrderType OrderType, OrderStatus Status, PaymentStatus PaymentStatus,
    IReadOnlyList<PublicOrderReceiptItemDto> Items,
    decimal Subtotal, decimal DiscountAmount, decimal TaxRatePercent, decimal TaxAmount,
    decimal DeliveryCharge, decimal Total, string Currency, decimal AmountPaid, decimal OutstandingAmount,
    DateTime CreatedAtUtc);

/// <summary>The public receipt-lookup request body: the customer's phone,
/// in a POST body exactly like the status lookup (D-115, N-20) — never in
/// a URL. The phone must match the order's phone; every mismatch answers
/// the one identical orders.not_found.</summary>
public sealed record PublicOrderReceiptRequest(string Phone);

// ---------------------------------------------------------------------------
// Staff notifications (D-119, F3 — PRD §14)
// ---------------------------------------------------------------------------

/// <summary>What a staff order notification reports (D-119, F3). NewOrder
/// fires on every placement, on every channel; OrderCancelled fires when
/// an order is cancelled through the staff transition path. Rejected is
/// deliberately NOT notified: rejection is itself a staff act on a pending
/// order the staff member is already looking at, while a cancel can hit a
/// confirmed/preparing order other staff are working.</summary>
public enum OrderNotificationKind { NewOrder = 0, OrderCancelled = 1 }

/// <summary>One row of the staff order-notification inbox (D-119, F3): the
/// Orders mirror of Subscription's TenantAlertDto (D-044). The facts are
/// snapshots frozen at creation — a later order edit never rewrites the
/// notification — and there is deliberately no message text: the client
/// renders from Kind + facts, keeping Urdu/English rendering client-side
/// (PRD §17). IsRead follows ReadAtUtc.</summary>
public sealed record OrderNotificationDto(Guid Id, OrderNotificationKind Kind, Guid OrderId, string OrderNumber,
    Guid BranchId, OrderChannel Channel, OrderType OrderType, decimal Total, string Currency,
    DateTime CreatedAtUtc, bool IsRead, DateTime? ReadAtUtc);

// ---------------------------------------------------------------------------
// Delivery completion (D-120, F4 — PRD §2.6)
// ---------------------------------------------------------------------------

/// <summary>
/// Assigns (or, with a null <see cref="RiderUserId"/>, unassigns) the rider
/// for a Delivery order. The rider must be a member of the order's tenant —
/// validated through <see cref="IOrdersStaffMembershipChecker"/>; membership
/// only, NOT a role check (there is no Rider role template, and any tenant
/// member — owner, manager, waiter — may ride). Assignment is re-assignable
/// while the order is non-terminal and is deliberately NOT a dispatch gate:
/// fulfillment may advance without a rider (the owner often delivers
/// personally); PRD §2.6 requires the assignment capability, not a gate.
/// </summary>
public sealed record AssignOrderRiderRequest(Guid? RiderUserId);

// ---------------------------------------------------------------------------
// Transitions and payments
// ---------------------------------------------------------------------------

/// <summary>
/// One lifecycle transition (design §8/§10). Reason is required where the
/// transition table demands it (reject; cancel from Confirmed/Preparing).
/// ExpectedConcurrencyStamp, when supplied, is the stamp the caller read: a
/// mismatch answers orders.concurrency_conflict, as does losing the save race.
/// </summary>
public sealed record OrderTransitionRequest(OrderStatus TargetStatus, string? Reason = null,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>Advances fulfillment (design §8): legal only while the order is
/// Ready, along the fulfillment chain for its type.</summary>
public sealed record AdvanceFulfillmentRequest(FulfillmentStatus TargetStatus,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>
/// Records a customer payment against an order (design §10; the task brief's
/// name for §10's RecordCashPaymentAsync operation — it records Cash AND manual
/// bank transfer). Append-only and idempotency-keyed exactly like order
/// creation (§14): same key + same details returns the existing payment; same
/// key + different details answers orders.idempotency_conflict. Amount must be
/// a valid D-100 money value, positive, and exactly the outstanding balance —
/// partial payments are excluded (PR §8), overpayment is rejected.
/// </summary>
public sealed record RecordOrderPaymentRequest(decimal Amount, OrderPaymentMethod Method,
    string IdempotencyKey, string? Reference = null);

/// <summary>
/// Records a refund of money previously collected on an order (D-115, N-04):
/// the standard counterpart of payment recording. Append-only and
/// idempotency-keyed exactly like collection (§14): the refund is stored as
/// an ORD_OrderPayments row with Status = Refunded (the module's audit
/// record, carrying the acting user and timestamp), the order's
/// AmountRefunded accumulates, and PaymentStatus becomes Refunded only when
/// the FULL collected amount has been handed back. A cancel/reject
/// transition is refused while collected money remains unrefunded
/// (orders.refund_required), so cash can never be stranded on a dead order.
/// </summary>
public sealed record RefundOrderPaymentRequest(decimal Amount, OrderPaymentMethod Method,
    string IdempotencyKey, string? Reference = null);

// ---------------------------------------------------------------------------
// Result wrappers (the Catalog/Store XResult<T>/XFailure/XPage<T> shape)
// ---------------------------------------------------------------------------

public sealed record OrdersPage<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

public sealed record OrdersFailure(string Code, string Message, int HttpStatus);

public sealed class OrdersResult<T>
{
    private OrdersResult(T? value, OrdersFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public OrdersFailure? Failure { get; }
    public static OrdersResult<T> Success(T value) => new(value, null);
    public static OrdersResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new OrdersFailure(code, message, httpStatus));
}

// ---------------------------------------------------------------------------
// Services
// ---------------------------------------------------------------------------

/// <summary>
/// Tenant-plane order operations (design §10). Tenant identity is derived from
/// trusted context, never from the request. Every operation re-checks its
/// permission in-layer (the D-030 pattern Catalog/Store follow). Error codes are
/// orders.* (orders.not_found, orders.invalid_transition,
/// orders.concurrency_conflict, orders.idempotency_conflict,
/// orders.price_changed, orders.channel_not_eligible, orders.invalid_amount,
/// orders.payment_already_collected, orders.forbidden, orders.tenant_suspended,
/// orders.delivery_out_of_area, orders.rider_not_member, orders.validation)
/// plus pass-through of the catalog.* validator codes.
/// </summary>
public interface IOrderService
{
    /// <summary>Creates a staff-plane order (orders.create): channel Staff or
    /// WhatsApp, priced only by the Catalog validator, eligibility composed
    /// through Store, idempotent per §14.</summary>
    Task<OrdersResult<OrderDetailDto>> CreateStaffOrderAsync(CreateStaffOrderRequest request, CancellationToken ct = default);

    /// <summary>Lists the tenant's orders (orders.view) with bounded paging and
    /// a stable CreatedAtUtc + Id ordering.</summary>
    Task<OrdersPage<OrderSummaryDto>> ListOrdersAsync(OrderListQuery query, CancellationToken ct = default);

    /// <summary>The full order read (orders.view): items, snapshots, totals,
    /// history and payments. A foreign tenant's order is orders.not_found.</summary>
    Task<OrdersResult<OrderDetailDto>> GetOrderAsync(Guid orderId, CancellationToken ct = default);

    /// <summary>One lifecycle transition (design §8): confirm/reject/cancel/
    /// complete require orders.update; start-preparing/mark-ready require
    /// kitchen.update (or orders.update). Every transition writes history in
    /// the same transaction.</summary>
    Task<OrdersResult<OrderDetailDto>> TransitionAsync(Guid orderId, OrderTransitionRequest request, CancellationToken ct = default);

    /// <summary>Advances fulfillment from Ready (orders.update).</summary>
    Task<OrdersResult<OrderDetailDto>> AdvanceFulfillmentAsync(Guid orderId, AdvanceFulfillmentRequest request, CancellationToken ct = default);

    /// <summary>Records a customer payment (payments.confirm): append-only,
    /// idempotency-keyed; the ONLY path that moves PaymentStatus.</summary>
    Task<OrdersResult<OrderDetailDto>> RecordPaymentAsync(Guid orderId, RecordOrderPaymentRequest request, CancellationToken ct = default);

    /// <summary>Records a refund of collected money (payments.confirm,
    /// D-115/N-04): append-only, idempotency-keyed; a second refund of the
    /// same money is refused, and a full refund moves PaymentStatus to
    /// Refunded — the only path that assigns it.</summary>
    Task<OrdersResult<OrderDetailDto>> RefundPaymentAsync(Guid orderId, RefundOrderPaymentRequest request, CancellationToken ct = default);

    /// <summary>The kitchen queue for one branch (kitchen.view): Confirmed and
    /// Preparing orders only, item snapshots, no payment data, no phone/address.</summary>
    Task<OrdersResult<IReadOnlyList<KitchenOrderDto>>> GetKitchenQueueAsync(Guid branchId, CancellationToken ct = default);

    /// <summary>Counts and money summary over a date range (orders.view):
    /// sales from Completed only; collected kept separate from totals.</summary>
    Task<OrdersResult<OrderSummaryReportDto>> GetOrderSummaryAsync(DateTime fromUtc, DateTime toUtc, Guid? branchId = null, CancellationToken ct = default);

    /// <summary>The itemized receipt for one order (orders.view, D-119/F2):
    /// a projection over the order's frozen snapshots plus its payments.
    /// A foreign tenant's order is orders.not_found.</summary>
    Task<OrdersResult<OrderReceiptDto>> GetReceiptAsync(Guid orderId, CancellationToken ct = default);

    /// <summary>Lists the tenant's staff order notifications (orders.view,
    /// D-119/F3), newest first, with bounded paging and an optional branch
    /// filter. Guard failure answers an empty page (the ListOrdersAsync
    /// pattern).</summary>
    Task<OrdersPage<OrderNotificationDto>> ListOrderNotificationsAsync(int page, int pageSize, Guid? branchId = null, CancellationToken ct = default);

    /// <summary>The unread staff-notification count (orders.view, D-119/F3):
    /// the badge figure for the in-portal inbox.</summary>
    Task<OrdersResult<int>> GetUnreadNotificationCountAsync(CancellationToken ct = default);

    /// <summary>Marks one staff notification read (orders.view, D-119/F3):
    /// idempotent — re-marking changes nothing. A foreign tenant's
    /// notification is orders.not_found.</summary>
    Task<OrdersResult<OrderNotificationDto>> MarkOrderNotificationReadAsync(Guid notificationId, CancellationToken ct = default);

    /// <summary>Assigns or unassigns the rider on a Delivery order
    /// (orders.update, fresh; D-120/F4). A rider who is not a member of the
    /// order's tenant answers orders.rider_not_member; a non-Delivery order
    /// answers orders.validation; a terminal order (or one already
    /// Delivered) answers orders.invalid_transition.</summary>
    Task<OrdersResult<OrderDetailDto>> AssignRiderAsync(Guid orderId, AssignOrderRiderRequest request, CancellationToken ct = default);
}

/// <summary>
/// The anonymous public plane (design §10): slug + branch-code addressed,
/// resolved through Store's public lookup with identical failures for hidden
/// or unknown stores/branches (no existence oracle, the ST-09 discipline).
/// </summary>
public interface IOrderPublicService
{
    /// <summary>Places a Website-channel order: eligibility via Store, pricing
    /// via the Catalog validator only; an ExpectedTotal mismatch answers
    /// orders.price_changed and creates nothing. Idempotent per §14.</summary>
    Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicOrderAsync(string? slug, string? branchCode,
        PublicOrderRequest request, CancellationToken ct = default);

    /// <summary>The minimal status projection; the customer's phone must match
    /// the order's phone, and every mismatch answers the same orders.not_found.</summary>
    Task<OrdersResult<PublicOrderStatusDto>> GetPublicOrderStatusAsync(string? slug, string? orderNumber,
        string? phone, CancellationToken ct = default);

    /// <summary>The public itemized receipt (D-119, F2): the same
    /// phone-matched, oracle-free lookup as the status projection. The
    /// returned DTO's StoreName is left empty — the Integration endpoint
    /// composes it from Store's public profile (see PublicOrderReceiptDto).</summary>
    Task<OrdersResult<PublicOrderReceiptDto>> GetPublicReceiptAsync(string? slug, string? orderNumber,
        string? phone, CancellationToken ct = default);
}

// ---------------------------------------------------------------------------
// Permission names and context ports (the Catalog port pattern)
// ---------------------------------------------------------------------------

/// <summary>The permission names Orders operations are authorized against — the
/// names pre-registered in Web composition (orders.*, kitchen.*, payments.confirm,
/// billing.view). The service layer re-checks them (D-030) so a caller that
/// bypasses the endpoint layer gets nothing for free.</summary>
public static class OrdersPermissionNames
{
    /// <summary>Tenant scope: view orders, lists, details and summaries.</summary>
    public const string View = "orders.view";
    /// <summary>Tenant scope: create staff / WhatsApp orders.</summary>
    public const string Create = "orders.create";
    /// <summary>Tenant scope: apply an order-level discount at placement
    /// (D-118, F1). Deliberately NOT the pre-existing discounts.approve —
    /// that name belongs to an approval-above-a-limit workflow that does
    /// not exist; it stays untouched for a future owner ruling.</summary>
    public const string Discount = "orders.discount";
    /// <summary>Tenant scope: confirm, reject, cancel, complete and fulfillment moves.</summary>
    public const string Update = "orders.update";
    /// <summary>Tenant scope: view the kitchen queue.</summary>
    public const string KitchenView = "kitchen.view";
    /// <summary>Tenant scope: start preparing / mark ready.</summary>
    public const string KitchenUpdate = "kitchen.update";
    /// <summary>Tenant scope: record customer payments.</summary>
    public const string PaymentsConfirm = "payments.confirm";
    /// <summary>Tenant scope: view payment details / billing summaries.</summary>
    public const string BillingView = "billing.view";
}

/// <summary>
/// Checks whether the current user holds an Orders permission. Access is the
/// authority for permissions, so the implementation is provided by Access
/// through Integration — the Orders module never references Access. Mirrors
/// ICatalogPermissionChecker, including the fail-closed contract: no user, no
/// checker answer or no permission all mean false.
/// </summary>
public interface IOrdersPermissionChecker
{
    Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default);

    /// <summary>Fresh permission check that bypasses the effective-access cache.
    /// Used for write operations so a permission just revoked is not still
    /// honored through a remembered copy.</summary>
    Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default);

    /// <summary>Checks whether the current user has a platform-level permission.
    /// Always answered against the fixed platform scope. Fail closed.</summary>
    Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default);
}

/// <summary>
/// Answers whether a tenant is Active, for the suspended-tenant fail-closed rule
/// (T-3): a non-Active tenant's order operations fail with
/// orders.tenant_suspended. Tenant is the authority for tenant status, so the
/// implementation is provided by Tenant through Integration. Fail-closed by
/// construction, mirroring ICatalogTenantStatusChecker.
/// </summary>
public interface IOrdersTenantStatusChecker
{
    Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>
/// Answers whether a user is a member of a tenant's staff, for rider
/// assignment (D-120, F4). Membership truth is Tenant's
/// <c>ITenantMembershipReader.FindFreshAsync</c>, consumed through the
/// Integration bridge exactly like every other cross-module membership read
/// (TenantScopeMembershipProvider is the precedent) — Orders never touches
/// Tenant's data directly. Fail-closed by contract: unknown tenant, unknown
/// user, cross-tenant user and an unanswerable check all mean false.
/// Membership only — deliberately NOT a role check (see
/// <see cref="AssignOrderRiderRequest"/>).
/// </summary>
public interface IOrdersStaffMembershipChecker
{
    Task<bool> IsTenantMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default);
}
