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

/// <summary>How the order is fulfilled. DineIn was APPENDED as value 3 by
/// D-121 (F5), which AMENDS D-004: D-004 excluded dine-in ordering from the
/// original Orders build, and Waqas's 2026-12-09 MVP-gaps ruling lifted that
/// exclusion — dine-in ordering is now built, on table sessions owned by
/// Orders (see <see cref="TableSessionStatus"/>). Existing values are never
/// renumbered; the enum is string-stored, so the append needs no data
/// migration.</summary>
public enum OrderType { Takeaway = 0, WalkIn = 1, Delivery = 2, DineIn = 3 }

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
/// Pickup fulfilment state, kept SEPARATE from the order lifecycle.
/// Takeaway/WalkIn/DineIn orders use AwaitingPickup → HandedOver.
/// Delivery fulfilment (AwaitingDispatch=2, Dispatched=3, Delivered=4,
/// DeliveryFailed=5) is owned by CoreKit.Delivery (DeliveryStatus, same
/// numeric values); order DTOs compose a delivery order's
/// FulfillmentStatus from its delivery job, so the wire numbers are
/// unchanged even though this enum names only the pickup values.
/// Fulfillment advances only from Ready, and Completed requires the
/// terminal-for-type value (HandedOver / Delivered).
/// </summary>
public enum FulfillmentStatus
{
    AwaitingPickup = 0,
    HandedOver = 1
}

/// <summary>
/// How a customer payment was collected. D-149: cash only — COD on
/// delivery orders (CoreKit.Payments lifecycle), cash at the counter
/// otherwise; NO online payment and no manual bank transfer for new
/// recordings. BankTransferManual is retained ONLY so historical rows
/// remain readable; new recordings with it are refused. Subscription's
/// payment methods are subscription-billing only and never reused here.
/// </summary>
public enum OrderPaymentMethod { Cash = 0, BankTransferManual = 1 }

/// <summary>
/// How the customer SAYS they will pay (D-125, B-07): a placement-time
/// INTENT, stated optionally on the public and staff placement requests,
/// validated against the branch's payment-method settings (Store) and
/// snapshotted onto the order. Intent is NOT payment: the order still
/// starts Unpaid, and Paid still arrives only through the staff
/// payment-recording path — the intent never auto-confirms anything. It
/// exists so the branch can refuse a method it does not accept BEFORE the
/// food is made, and so the receipt can tell the customer what to pay and
/// how ("to pay: cash on delivery"). Distinct from
/// <see cref="OrderPaymentMethod"/>, which records how money was actually
/// collected.
/// </summary>
/// ManualTransfer is retained only so historical snapshots remain
/// readable; D-149 refuses it at placement.
public enum OrderPaymentIntent { CashAtCounter = 0, CashOnDelivery = 1, ManualTransfer = 2 }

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

/// <summary>Q-03 (L12-05): the PRODUCT discount frozen onto an order
/// line at placement, mirroring Catalog's discount kinds (same names/
/// values; Orders.Contracts references no other Contracts project, so
/// the set is declared here like CatalogChannel mirrors BranchChannel).
/// Null on a line = no product discount was in effect (or a
/// pre-snapshot order) — never recomputed from the live catalog.</summary>
public enum ProductDiscountType { Percentage = 1, FixedAmount = 2 }

// ---------------------------------------------------------------------------
// Lines and creation
// ---------------------------------------------------------------------------

/// <summary>One line an order wants to buy: the published menu item (placement)
/// it refers to, the chosen variant (optional) and modifiers, with a quantity
/// and an optional kitchen note. Carries NO price — the server prices every line
/// through Catalog's ICatalogOrderValidator, the only pricing authority.
/// D-123 (B-01): the PUBLIC planes may instead address the line by the order
/// codes the public menu issued (OrderCode, with VariantOrderCode /
/// ModifierOrderCodes for the chosen options) when the Guid fields are absent
/// (MenuItemId empty): Orders resolves the codes through Catalog's
/// ICatalogPublicOrderResolver before the existing validation funnel, and the
/// Guid fields stay the only address on the staff planes. When MenuItemId is
/// set, Guid addressing wins and any codes riding on the line are ignored.</summary>
public sealed record OrderLineRequest(Guid MenuItemId, Guid? VariantId,
    IReadOnlyList<Guid> ModifierIds, int Quantity, string? Notes = null,
    string? OrderCode = null, string? VariantOrderCode = null,
    IReadOnlyList<string>? ModifierOrderCodes = null);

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
    decimal? DeliveryLatitude = null, decimal? DeliveryLongitude = null,
    // D-125 (B-07): the customer's stated payment intent, appended optional.
    // Validated against the branch's payment-method settings at placement
    // (a disabled method answers orders.payment_method_not_eligible) and
    // snapshotted onto the order; absent = no intent stated, today's
    // behaviour exactly.
    OrderPaymentIntent? PaymentIntent = null);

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
    decimal? DeliveryLatitude = null, decimal? DeliveryLongitude = null,
    // D-125 (B-07): the customer's stated payment intent — same appended
    // optional field as the staff request. A disabled-method refusal
    // answers orders.payment_method_not_eligible and likewise does NOT
    // collapse to orders.not_found: the branch's accepted methods are
    // customer-facing configuration, not an existence signal.
    OrderPaymentIntent? PaymentIntent = null,
    bool AcceptOrderingTerms = false,
    string? AcceptedTermsContentSha256 = null);

/// <summary>What a public placement returns: the speakable order number, its
/// status, and — S-01 (L4-01) — the per-order public access token, the
/// unguessable credential for the status/receipt/cancel/WhatsApp-link
/// surfaces. The token is 256-bit CSPRNG output (43 base64url chars); only
/// its SHA-256 hash is stored server-side, so this response is the ONE time
/// the plaintext is disclosed (an exact idempotent replay of the placement
/// rotates it and returns the fresh value). The client carries it in the
/// confirmation link's fragment — never in a URL path/query a server or
/// proxy would log. No internal ids, no tenant/store detail.</summary>
public sealed record PublicOrderPlacementDto(string OrderNumber, OrderStatus Status,
    string? AccessToken = null);

/// <summary>The minimal public status projection: reachable only with the order
/// number, the customer's phone AND the per-order access token (S-01), so
/// the surface is no enumeration oracle.</summary>
public sealed record PublicOrderStatusDto(string OrderNumber, OrderStatus Status,
    PaymentStatus PaymentStatus, FulfillmentStatus FulfillmentStatus,
    decimal Total, string Currency, DateTime CreatedAtUtc,
    // E-07 (confirmation/receipt completeness), appended additive: the
    // order's type (Delivery/Pickup/Table naming is the client's one
    // plain label) and — only for a Cancelled/Rejected order — the
    // reason recorded on that transition, so the customer is told why
    // in the shop's own words. Null in every other state.
    OrderType? OrderType = null,
    string? StatusReason = null);

// ---------------------------------------------------------------------------
// Reads
// ---------------------------------------------------------------------------

/// <summary>One modifier snapshot on an order line: the name and price delta AS
/// SOLD (design §9 snapshot rule) — later catalog renames/reprices never rewrite it.</summary>
public sealed record OrderItemModifierDto(Guid ModifierId, string ModifierName, decimal PriceDelta);

/// <summary>One deal component snapshot on an order line (2026-12-15):
/// the component name and quantity per deal AS SOLD — the kitchen makes
/// Quantity x the line quantity of it.</summary>
public sealed record OrderItemDealComponentDto(string ComponentName, int Quantity);

/// <summary>One order line with its full snapshot: product/variant/modifier names
/// and prices as returned by the Catalog validator at placement time.</summary>
public sealed record OrderItemDto(Guid Id, Guid MenuItemId, Guid? VariantId,
    string ProductName, string? VariantName,
    int Quantity, decimal UnitPrice, decimal LineTotal, string? Notes,
    IReadOnlyList<OrderItemModifierDto> Modifiers,
    // B-24 (D-128): the product's prep notes snapshotted at placement —
    // staff/kitchen surfaces only (this DTO backs the staff detail, staff
    // receipt and kitchen queue; the PUBLIC receipt uses the separate
    // id-free PublicOrderReceiptItemDto, which deliberately omits it).
    string? PrepNotes = null,
    // Deal (2026-12-15), appended optional: IsDeal + the frozen
    // composition, so the kitchen queue and staff detail show what is
    // inside the bundle. Null/empty on a standard line.
    bool IsDeal = false,
    IReadOnlyList<OrderItemDealComponentDto>? DealComponents = null,
    // Q-03 (L12-05), appended: price history AS SOLD — undiscounted
    // unit, product discount as frozen, deal saving per unit. Nulls
    // on pre-snapshot orders (show nothing, never recompute).
    decimal? OriginalUnitPrice = null,
    ProductDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    decimal? SavingsAmount = null);

/// <summary>Which stream an <see cref="OrderStatusHistoryDto"/> entry belongs
/// to (D-124, B-05): Status entries record lifecycle transitions (the
/// original D-118-and-earlier rows, the default); Fulfillment entries record
/// fulfillment advances written by AdvanceFulfillmentAsync. Both live in
/// the ONE ORD_OrderStatusHistory table and interleave by time on the
/// detail read — staff read one timeline. String-stored like every Orders
/// enum.</summary>
public enum OrderHistoryKind { Status = 0, Fulfillment = 1, Amendment = 2 }

/// <summary>One append-only status-history entry: every transition writes one,
/// in the same transaction as the transition itself.</summary>
public sealed record OrderStatusHistoryDto(Guid Id, OrderStatus? FromStatus, OrderStatus ToStatus,
    Guid? ActorUserId, OrderActorKind ActorKind, string? Reason, DateTime CreatedAtUtc,
    // D-124 (B-05): the kind discriminator and the fulfillment move,
    // appended at the end.
    OrderHistoryKind Kind = OrderHistoryKind.Status,
    FulfillmentStatus? FromFulfillmentStatus = null,
    FulfillmentStatus? ToFulfillmentStatus = null);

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
    // D-133 (A-05): the service-charge snapshots, inserted beside the tax
    // pair — the store's service-charge rate at placement and the charge
    // computed on the discounted base (parallel to tax, never taxed).
    decimal ServiceChargeRatePercent, decimal ServiceChargeAmount,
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
    decimal? DeliveryDistanceKm = null,
    // D-121 (F5): the dine-in link, appended — the table session this order
    // belongs to and the table it was placed for (plain values; Store owns
    // the furniture, Orders owns the session). Null on every non-dine-in
    // order.
    Guid? TableSessionId = null, Guid? TableId = null,
    // D-125 (B-07): the placement-time payment intent snapshot, appended —
    // null when the placement stated none.
    OrderPaymentIntent? PaymentIntent = null,
    // D-125 (B-11): the staff one-tap WhatsApp contact for this order's
    // customer — a wa.me click-to-chat URL prefilled with the order number
    // and current status, composed from the customer's phone ON the order
    // (the D-044 manual-share pattern: staff press send personally, nothing
    // is sent automatically). Null when the order carries no usable phone.
    string? CustomerWhatsAppUrl = null,
    // D-126 (B-15): the soft duplicate flag, appended — staff detail shows
    // a possible duplicate without opening anything else.
    bool IsPossibleDuplicate = false,
    // D-124 (B-03): the discount-approval snapshot, appended — the store's
    // DiscountApprovalThresholdPercent in effect at placement (null = no
    // approval tier) and whether the discounts.approve tier was exercised
    // for this order (its discount exceeded the threshold and the caller
    // held the approval permission). Frozen at placement like every money
    // snapshot.
    decimal? DiscountApprovalThresholdPercent = null, bool DiscountApprovalExercised = false,
    // D-124 (B-05): the fulfillment timestamps, appended — projected from
    // the order's fulfillment history entries (the latest Dispatched /
    // Delivered moves), null while the move has not happened.
    DateTime? DispatchedAtUtc = null, DateTime? DeliveredAtUtc = null,
    // Delivery zone snapshot at placement, appended: matched zone id
    // (historical value, no FK to the live zone) + name as sold. Zone
    // edit/delete never rewrites these.
    Guid? DeliveryZoneId = null, string? DeliveryZoneName = null,
    // Table snapshot (2026-12-16), appended: the table/section names
    // AS SOLD (snapshot-first; legacy rows fall back to the live
    // name) plus the dine-in verification outcome/policy snapshotted
    // at QR placement. Null on non-dine-in orders.
    string? TableName = null, string? SectionName = null,
    string? DineInVerificationOutcome = null, string? DineInVerificationPolicy = null,
    // MVP-04 suspicious-order queue, appended: plain reason codes frozen at
    // placement (SuspiciousOrderReasons), the matched earlier order for a
    // duplicate, whether the order still waits in Needs check, and every
    // recorded check (actor/time/outcome/note) — reviewed flags remain
    // visible here after the queue clears. Flagging never blocks placement.
    IReadOnlyList<string>? SuspiciousReasons = null,
    Guid? SuspiciousMatchedOrderId = null, string? SuspiciousMatchedOrderNumber = null,
    bool NeedsSuspiciousCheck = false,
    IReadOnlyList<SuspiciousReviewDto>? SuspiciousReviews = null,
    // MVP-16 actor visibility (names only, appended).
    string? BranchName = null, string? AcceptedByName = null,
    string? RiderName = null, string? WaiterName = null,
    // Accepted Ordering Terms evidence (staff detail only — never on
    // public/customer DTOs): the placement-time snapshot, or null when
    // no terms were published / staff placed the order.
    AcceptedOrderingTermsDto? AcceptedOrderingTerms = null);

/// <summary>Staff-only evidence of the Ordering Terms the customer
/// agreed to. AcceptedAtUtc is the order-placement acceptance time
/// (when the order was placed with consent), not the moment the
/// checkbox was ticked.</summary>
public sealed record AcceptedOrderingTermsDto(int Version, string ContentSha256,
    DateTime AcceptedAtUtc, string Content);

/// <summary>Live order counts by status (PERF-04): one grouped query,
/// explicit fields so the wire shape never depends on enum-key
/// serialization. All statuses present, zero when none.</summary>
public sealed record OrderStatusCountsDto(
    int PendingConfirmation, int Confirmed, int Preparing, int Ready,
    int Completed, int Rejected, int Cancelled,
    // MVP-04: live Needs-check queue size (flagged, unreviewed,
    // non-terminal) for the dashboard — same branch scoping as statuses.
    int NeedsCheck = 0);

/// <summary>The list projection: header fields only — items are never loaded for a list.</summary>
public sealed record OrderSummaryDto(Guid Id, string OrderNumber, Guid BranchId,
    OrderChannel Channel, OrderType OrderType, OrderStatus Status,
    PaymentStatus PaymentStatus, FulfillmentStatus FulfillmentStatus,
    string CustomerName, decimal Total, string Currency, decimal AmountPaid,
    DateTime CreatedAtUtc,
    // D-120 (F4): the assigned rider, appended — a list reader can show
    // which deliveries are still unassigned without opening every order.
    Guid? AssignedRiderUserId = null,
    // Incremental polling cursor legs, appended: when the order last
    // changed and its concurrency stamp, so list consumers can detect
    // changes without opening every order.
    DateTime? UpdatedAtUtc = null, Guid? ConcurrencyStamp = null,
    // Table snapshot (2026-12-16), appended: dine-in table name as
    // sold (legacy fallback: live name). Null otherwise.
    string? TableName = null,
    // MVP-04, appended: suspicious reason codes + matched order + whether
    // the order still waits in the Needs-check queue, so the list can
    // badge it without opening the detail.
    IReadOnlyList<string>? SuspiciousReasons = null,
    string? SuspiciousMatchedOrderNumber = null,
    bool NeedsSuspiciousCheck = false,
    // MVP-16: branch label on list rows.
    string? BranchName = null);

/// <summary>Incremental order-changes feed for ~5s polling: summaries whose
/// (UpdatedAtUtc ?? CreatedAtUtc, Id) is after the caller's cursor, oldest
/// change first, bounded. NextCursor is opaque to clients; ServerTimeUtc
/// lets a fresh client seed its cursor without a clock-skew guess.</summary>
public sealed record OrderChangesDto(IReadOnlyList<OrderSummaryDto> Items,
    string? NextCursor, DateTime ServerTimeUtc, bool HasMore);

/// <summary>List filters (design §10): status, channel, type, date range and a
/// search over order number / customer phone. Paging is bounded by the service.</summary>
public sealed record OrderListQuery(OrderStatus? Status = null, OrderChannel? Channel = null,
    OrderType? OrderType = null, Guid? BranchId = null, DateTime? FromUtc = null, DateTime? ToUtc = null,
    string? Search = null, int Page = 1, int PageSize = 20,
    // A-04 (D-130): the payment-status filter, appended — "unpaid bills"
    // is this list with PaymentStatus = Unpaid. The B-19 CSV export runs
    // over the same ApplyListFilters predicates, so it inherits the
    // filter unchanged.
    PaymentStatus? PaymentStatus = null,
    // MVP-04: true = only the Needs-check queue (flagged, unreviewed,
    // non-terminal). Null/false = no suspicious filtering.
    bool? NeedsCheck = null,
    // ORD queue (2026-12-30): true = oldest first (CreatedAtUtc, Id
    // ascending) so a work queue's first page holds the longest-waiting
    // orders even past one page. Default false keeps the historical
    // newest-first list for every other consumer.
    bool OldestFirst = false);

/// <summary>
/// One kitchen-queue entry (design §10.4): item snapshots and the customer NAME
/// for handover only. Deliberately carries NO payment data and NO customer
/// phone or address — the kitchen projection is a need-to-know surface.
/// </summary>
public sealed record KitchenOrderDto(Guid Id, string OrderNumber, OrderType OrderType,
    OrderStatus Status, string CustomerName, string? Notes, DateTime CreatedAtUtc,
    IReadOnlyList<OrderItemDto> Items,
    // Table snapshot (2026-12-16), appended: which table to serve.
    string? TableName = null);

/// <summary>The kitchen queue answer (B7, 2026-12-11): the bounded oldest-
/// first page of live orders PLUS the truncation signal — TotalCount is the
/// full live queue size and HasMore says the cap cut it, so a kitchen screen
/// can never silently hide orders behind the cap (the paged-list convention:
/// items + total). Cap is the bound applied.</summary>
public sealed record KitchenQueueDto(IReadOnlyList<KitchenOrderDto> Orders,
    int TotalCount, bool HasMore, int Cap);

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
    // + ServiceChargeAmountTotal + DeliveryChargeTotal (the
    // ServiceChargeAmountTotal term is D-133, A-05).
    decimal SubtotalTotal = 0m, decimal DiscountAmountTotal = 0m,
    decimal TaxAmountTotal = 0m, decimal DeliveryChargeTotal = 0m,
    decimal ServiceChargeAmountTotal = 0m,
    // MVP-14: OutstandingAmount split — Due = finished (Completed) orders
    // still owing; Unfinished = live orders not yet finished. The two sum
    // to OutstandingAmount exactly.
    decimal OutstandingDueAmount = 0m, decimal OutstandingUnfinishedAmount = 0m);

// ---------------------------------------------------------------------------
// Reporting (A-04, D-130 — PRD §12)
// ---------------------------------------------------------------------------

/// <summary>One shop-local day of trading (D-146C: bucketed in the
/// configured reporting timezone, Asia/Karachi by default — Date is the
/// local calendar date, not the UTC date). SalesTotal/CollectedAmount use the
/// EXACT GetOrderSummaryAsync definitions (Completed-only sales;
/// collected = AmountPaid − AmountRefunded over the day's live orders),
/// so the series sums to the range summary over the same range. The
/// series is SPARSE: only days with at least one order appear; the
/// client zero-fills for charting.</summary>
public sealed record DailySalesDto(DateOnly Date, int TotalOrders, int CompletedOrders,
    decimal SalesTotal, decimal CollectedAmount, decimal OutstandingAmount, string Currency);

/// <summary>One shop-local hour (0–23) of one trading day, for the Today
/// dashboard's hourly income chart. Measures use the EXACT
/// GetOrderSummaryAsync definitions (SalesTotal over Completed orders
/// only; CollectedAmount = AmountPaid − AmountRefunded over live
/// orders; cancelled/rejected count in TotalOrders only), bucketed by
/// the order's CreatedAtUtc in the reporting timezone — so the 24
/// buckets sum to the summary over that shop-local day.</summary>
public sealed record HourlyIncomeBucketDto(int Hour, int TotalOrders, int CompletedOrders,
    decimal SalesTotal, decimal CollectedAmount, decimal OutstandingAmount);

/// <summary>Hourly income for one shop-local day (Today dashboard):
/// always exactly 24 zero-filled buckets in hour order (unlike the
/// sparse daily series — a chart axis, not a sparse series), plus the
/// day totals the buckets sum to. Date is the shop-local calendar date
/// in TimeZoneId (the configured reporting timezone, Asia/Karachi by
/// default); BranchId echoes the optional branch filter (null = every
/// branch the caller may see). Basic reporting like the range summary:
/// deliberately NOT behind the reports.advanced entitlement.</summary>
public sealed record HourlyIncomeDto(DateOnly Date, Guid? BranchId, string TimeZoneId,
    string Currency, int TotalOrders, int CompletedOrders,
    decimal SalesTotal, decimal CollectedAmount, decimal OutstandingAmount,
    IReadOnlyList<HourlyIncomeBucketDto> Hours);

/// <summary>Today live summary (2027-01-02): the Today screen's money
/// and live-work figures in ONE server aggregate — never a first-page
/// sum. Shop-local today (reporting timezone, Asia/Karachi default)
/// bounds the order/payment legs; delivery/table legs are live-now.
/// Definitions: WaitingValue = Total of today's PendingConfirmation
/// orders; AverageWaitMinutes = their mean age now (1dp, 0 when none);
/// ActiveValue = Total of today's Confirmed/Preparing/Ready orders;
/// CodOrderCount = today's delivery orders (not cancelled/rejected)
/// with outstanding &gt; 0, OldestUnpaid* = the oldest of those;
/// DeliveryToSend/OnWay = non-void delivery jobs AwaitingDispatch /
/// Dispatched on live delivery orders in scope (any day — a job still
/// out is still out), DeliveryOldestMinutes = age of the oldest such
/// job; TablesEating/BillAsked = live Open / BillRequested sessions
/// now; Cash/BankCollected = today's payment rows by method,
/// Paid − Refunded (bank = historical BankTransferManual rows; new
/// recordings are cash-only). BranchId echoes the filter (null = all
/// branches the caller is assigned to). Delivery/table counts read 0
/// when the channel is not in the plan for every branch in scope.</summary>
public sealed record TodayLiveSummaryDto(
    decimal WaitingValue, double AverageWaitMinutes, decimal ActiveValue,
    int CodOrderCount, int? OldestUnpaidMinutes, Guid? OldestUnpaidOrderId,
    int DeliveryToSend, int DeliveryOnWay, int? DeliveryOldestMinutes,
    int TablesEating, int TablesBillAsked,
    decimal CashCollected, decimal BankCollected,
    Guid? BranchId = null, string TimeZoneId = "Asia/Karachi");

/// <summary>One branch's figures over the range — the summary's measure
/// set, grouped by branch instead of collapsed. BranchName (D-146C,
/// additive) is resolved server-side through Store's IBranchResolver
/// contract — the name stays Store's fact, composed here so clients no
/// longer join it themselves; null only when the branch no longer
/// resolves.</summary>
public sealed record BranchSalesDto(Guid BranchId, int TotalOrders,
    IReadOnlyDictionary<OrderStatus, int> CountByStatus,
    decimal SalesTotal, decimal CollectedAmount, decimal OutstandingAmount, string Currency,
    string? BranchName = null);

/// <summary>Money actually moved, grouped by method, over PAYMENT rows
/// whose CreatedAtUtc falls in the range (the day the money moved — the
/// day-end cash-reconciliation question). Collected sums Status=Paid
/// rows; Refunded sums Status=Refunded rows; Net = Collected − Refunded.
/// Both enum members are always present (zero-filled).</summary>
public sealed record PaymentMethodTotalDto(OrderPaymentMethod Method,
    decimal CollectedAmount, decimal RefundedAmount, decimal NetAmount, string Currency,
    // MVP-14 reconciliation leg: of NetAmount, how much sits on
    // cancelled/rejected orders (held, not yet refunded) — so the drawer
    // total and the summary's collected figure can be tied together:
    // summary collected (order-date, live only) vs payment net
    // (money-moved date, all orders) differ by this leg plus timing.
    decimal HeldOnCancelledAmount = 0m);

/// <summary>One best-seller row over the order-item SNAPSHOTS (names and
/// prices as sold — no Catalog read, D-006). Quantity is the ranking
/// key; ties break by revenue, then product name.</summary>
public sealed record TopProductDto(Guid MenuItemId, string ProductName, string? VariantName,
    int QuantitySold, decimal Revenue, int OrderCount);

/// <summary>One staff member's activity over the range, from the actor
/// facts already recorded on orders/history/payments/sessions.
/// DisplayName (B7) is composed server-side through Identity's
/// IUserContactReader contract — the name stays Identity's fact; null only
/// when the user no longer resolves or no reader is wired.
/// DeliveriesAssigned is the CURRENT assignment snapshot (who holds
/// deliveries placed in the range), not a historical assignment log.</summary>
public sealed record StaffActivityDto(Guid UserId, int OrdersCreated, int OrdersCompleted,
    int PaymentsRecorded, decimal PaymentsCollectedAmount, decimal RefundsRecordedAmount,
    int DeliveriesAssigned, int SessionsServed, string? DisplayName = null);

/// <summary>One row of the staff customer list (A-01, D-131 — PRD §7):
/// the derived facts only. HasNotes flags a staff note/preference
/// existing without exposing its content on the list surface.</summary>
public sealed record CustomerListItemDto(Guid Id, string DisplayName, string NormalizedPhone,
    int OrderCount, DateTime LastOrderAtUtc, bool HasNotes);

/// <summary>One saved address in a customer's book (A-01, D-131).</summary>
public sealed record CustomerAddressDto(Guid Id, string AddressText, string? DeliveryInstructions,
    bool IsDefault, DateTime LastUsedAtUtc, Guid ConcurrencyStamp,
    // MVP-10: the map pin for this address when one is known (staff-set,
    // or the pin from the delivery order that saved the address).
    decimal? Latitude = null, decimal? Longitude = null);

/// <summary>The full staff customer read (A-01, D-131): the derived
/// facts, the staff-owned Notes/Preferences, and the address book
/// (default first, then most recently used). Staff plane only — no
/// public projection of this record exists.</summary>
public sealed record CustomerDetailDto(Guid Id, string DisplayName, string NormalizedPhone,
    string? Notes, string? Preferences, int OrderCount,
    DateTime FirstOrderAtUtc, DateTime LastOrderAtUtc, Guid ConcurrencyStamp,
    IReadOnlyList<CustomerAddressDto> Addresses);

/// <summary>Customer list filters (A-01, D-131). Search matches name
/// (substring, case-insensitive) OR phone: when the search text
/// normalizes via OrdersPhone it matches the normalized phone
/// exactly/prefix; otherwise it is matched as a raw phone-prefix AND
/// a name substring (staff paste partial numbers constantly). Paging
/// is bounded by the service.</summary>
public sealed record CustomerListQuery(string? Search = null, int Page = 1, int PageSize = 20,
    // MVP-09: optional branch narrowing — only customers who ordered at
    // that branch. Branch-scoped staff are always narrowed to their own
    // branches server-side whether or not this is set.
    Guid? BranchId = null);

/// <summary>Staff-owned customer fields only (A-01, D-131).
/// DisplayName is NOT here: it is a derived fact refreshed at
/// placement. Null clears the field.</summary>
public sealed record UpdateCustomerRequest(string? Notes, string? Preferences,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>One address-book write (A-01, D-131): the address text
/// (required, ≤1000), optional delivery instructions (≤1000), and
/// whether this address becomes the customer's default (clearing the
/// previous default in the same save).</summary>
public sealed record SaveCustomerAddressRequest(string AddressText, string? DeliveryInstructions = null,
    bool IsDefault = false, Guid? ExpectedConcurrencyStamp = null,
    // MVP-10: optional map pin saved with the address.
    decimal? Latitude = null, decimal? Longitude = null);

/// <summary>MVP-09: merge the source customer record into the survivor
/// (the route id). Orders and addresses move to the survivor; order
/// snapshots are never rewritten.</summary>
public sealed record MergeCustomersRequest(Guid SourceCustomerId);

/// <summary>MVP-09: correct a customer's phone number (any accepted
/// Pakistani spelling; stored normalized). Refused when another customer
/// already holds that number — merge those records instead.</summary>
public sealed record CorrectCustomerPhoneRequest(string Phone);

/// <summary>MVP-09: erase one customer's personal details. The confirm
/// flag is mandatory; order money/history rows stay, anonymised.</summary>
public sealed record EraseCustomerRequest(bool ConfirmIrreversible);

/// <summary>MVP-09: everything held about one customer, for a privacy
/// request: the record, its saved addresses and its order history.</summary>
public sealed record CustomerExportDto(CustomerDetailDto Customer,
    IReadOnlyList<OrderSummaryDto> Orders);

/// <summary>The public status-lookup request body (D-115, N-20; S-01): the
/// customer's phone AND the per-order access token travel in a POST body,
/// never in a URL query string (URLs are logged by proxies and browsers; a
/// phone number is PII and the token is a credential). Both must match —
/// the token is the secret, the phone the second check; every mismatch
/// (including a missing/malformed token) answers the one identical
/// orders.not_found.</summary>
public sealed record PublicOrderStatusRequest(string Phone, string? AccessToken = null);

/// <summary>The public cancel request body (A-11, D-129; S-01): the
/// customer's phone and the per-order access token, in a POST body exactly
/// like the status/receipt lookups (D-115, N-20) — never in a URL. Reason
/// is optional: the transition table requires no reason for a cancel from
/// PendingConfirmation, and a customer who mis-ordered owes no explanation;
/// when given it is stored on the history row (≤500, the history column's
/// limit).</summary>
public sealed record PublicOrderCancelRequest(string Phone, string? Reason = null,
    string? AccessToken = null);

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
/// Total == (Subtotal − DiscountAmount) + TaxAmount + ServiceChargeAmount
/// + DeliveryCharge (the service-charge term is D-133, A-05), and
/// OutstandingAmount == Total − (AmountPaid − AmountRefunded) — a negative
/// outstanding would be change due, which the payment path's
/// exact-balance rule makes unreachable in practice. StoreName and
/// BranchName are SNAPSHOT-first (printer module MVP): the names as
/// sold at placement, so a reprint after a store/branch rename
/// matches the original; the live names through Store's contracts
/// are only the fallback for orders placed before the snapshots
/// existed. StoreSlug is live display identity through Store's
/// contracts.
/// </summary>
public sealed record OrderReceiptDto(Guid OrderId, string OrderNumber, Guid BranchId, string BranchName,
    string StoreSlug, OrderChannel Channel, OrderType OrderType, OrderStatus Status,
    PaymentStatus PaymentStatus, FulfillmentStatus FulfillmentStatus,
    string CustomerName, string CustomerPhone, string? DeliveryAddress, string? Notes,
    IReadOnlyList<OrderItemDto> Items,
    decimal Subtotal, OrderDiscountType DiscountType, decimal DiscountValue, decimal DiscountAmount, string? DiscountReason,
    decimal TaxRatePercent, decimal TaxAmount,
    // D-133 (A-05): the service-charge snapshots, after TaxAmount in the
    // PRD §8 invoice order (subtotal, discount, tax, service charge,
    // delivery).
    decimal ServiceChargeRatePercent, decimal ServiceChargeAmount,
    decimal DeliveryCharge, decimal Total, string Currency,
    decimal AmountPaid, decimal AmountRefunded, decimal OutstandingAmount,
    DateTime CreatedAtUtc, IReadOnlyList<OrderPaymentDto> Payments,
    // D-125 (B-07): the placement-time payment intent snapshot, appended —
    // the receipt's "to pay: …" line renders from this (e.g. cash on
    // delivery). Null when the placement stated no intent.
    OrderPaymentIntent? PaymentIntent = null,
    // Table snapshot (2026-12-16), appended.
    string? TableName = null,
    // Printer module MVP (2026-12-19), appended: everything the
    // printed customer receipt / kitchen ticket needs beyond the
    // figures above, so printing renders from this one authorised
    // payload. StoreName/SectionName/DeliveryInstructions are the
    // order's placement snapshots; StoreLogoUrl/StorePhone/
    // BranchPhone/BranchAddress/BranchTimezone are the branch's
    // current display identity through Store's
    // IBranchResolver.GetBranchReceiptIdentityAsync (staff-scoped,
    // Guid-free). All nullable: absent prints as absent, never
    // invented. TableName above completes the set.
    string? StoreName = null,
    string? SectionName = null,
    string? DeliveryInstructions = null,
    string? StoreLogoUrl = null,
    string? StorePhone = null,
    string? BranchPhone = null,
    string? BranchAddress = null,
    string? BranchTimezone = null);

/// <summary>One modifier on a public receipt line (D-119 review fix-up):
/// name and price delta AS SOLD only — deliberately NO ModifierId, so the
/// anonymous surface never carries an internal Guid.</summary>
public sealed record PublicOrderReceiptModifierDto(string ModifierName, decimal PriceDelta);

/// <summary>One line on the public receipt (D-119 review fix-up): the item
/// snapshot (names and prices as sold) with NO internal ids — no line Id,
/// no MenuItemId, no VariantId. The staff receipt keeps using
/// <see cref="OrderItemDto"/> unchanged; this projection exists so the
/// anonymous endpoint can never serialize an internal Guid by accident.</summary>
public sealed record PublicOrderReceiptItemDto(string ProductName, string? VariantName, int Quantity, decimal UnitPrice, decimal LineTotal, string? Notes,
    IReadOnlyList<PublicOrderReceiptModifierDto> Modifiers,
    // E-07/Q-03 ride-along, appended: a deal line's frozen composition
    // (name + quantity per deal, as sold) so the customer's receipt
    // shows what is inside the bundle, exactly like the cart did.
    // IsDeal false / Components null on a standard line.
    bool IsDeal = false,
    IReadOnlyList<PublicOrderReceiptDealComponentDto>? Components = null,
    // Q-03 (L12-05), appended: price history AS SOLD (see OrderItemDto).
    // SavingsAmount is per unit; the receipt multiplies by quantity.
    decimal? OriginalUnitPrice = null,
    ProductDiscountType? DiscountType = null,
    decimal? DiscountValue = null,
    decimal? SavingsAmount = null);

/// <summary>One deal component on a public receipt line (E-07): name
/// and quantity per deal AS SOLD — no internal ids, the public
/// receipt discipline.</summary>
public sealed record PublicOrderReceiptDealComponentDto(string Name, int Quantity);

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
    // D-133 (A-05): the service-charge snapshots, after TaxAmount — the
    // same printed-bill disclosure class as the tax rate/amount.
    decimal ServiceChargeRatePercent, decimal ServiceChargeAmount,
    decimal DeliveryCharge, decimal Total, string Currency, decimal AmountPaid, decimal OutstandingAmount,
    DateTime CreatedAtUtc,
    // D-125 (B-07): the placement-time payment intent snapshot, appended —
    // the customer's own receipt shows how they said they will pay. An
    // intent enum name is not an internal identifier, so it is safe on
    // this id-free surface.
    OrderPaymentIntent? PaymentIntent = null,
    // B-25(c) (D-128): the amount refunded to the customer, appended — it is
    // the customer's own money record, carried by the staff receipt since
    // D-119; the public projection withheld it without a need-to-know basis.
    // The D-119 withholding of the discount REASON stays: the amount off is
    // the customer's fact, why it was given is the merchant's.
    decimal AmountRefunded = 0m,
    // B9: the branch's public code — its stable public identity (D-049),
    // appended so consumers match the branch by code, never by display
    // name (names repeat and change). No Guid: the id-free discipline of
    // this surface stands; the code is already in every public branch URL.
    string? BranchCode = null,
    // Public-ordering program: the dine-in table's display name,
    // appended — resolved server-side through Store's
    // IBranchTableResolver from the order's own TableId (trusted
    // association, never client input), so the customer's WhatsApp
    // handoff can name the table ("Dine-in — Table {name}"). Null for
    // every non-dine-in order, and when the table cannot be resolved;
    // the name is already shown to the QR holder on the table page,
    // so it is not a new disclosure on this phone-and-token-gated surface.
    string? TableName = null,
    // Phase 2 WhatsApp completeness (L4 F-3): the customer's own delivery
    // facts, appended so the server-composed WhatsApp message can be
    // fulfilled from the message alone. This DTO is only ever returned
    // after the order-number + phone + access-token proof, to the customer who supplied
    // these values at placement; no Guids join it. Null on non-delivery
    // orders (address/instructions) exactly as stored.
    string? CustomerName = null,
    string? DeliveryAddress = null,
    string? DeliveryInstructions = null,
    string? Notes = null,
    // E-07, appended: cancellation/rejection reason from the history
    // row of that transition (the customer's own order, behind the
    // same number+phone+token proof). Null unless Cancelled/Rejected
    // with a recorded reason.
    string? StatusReason = null);

/// <summary>The public receipt-lookup request body (S-01): the customer's
/// phone and the per-order access token, in a POST body exactly like the
/// status lookup (D-115, N-20) — never in a URL. Both must match; every
/// mismatch answers the one identical orders.not_found.</summary>
public sealed record PublicOrderReceiptRequest(string Phone, string? AccessToken = null);

// ---------------------------------------------------------------------------
// Staff notifications (D-119, F3 — PRD §14)
// ---------------------------------------------------------------------------

/// <summary>What a staff order notification reports (D-119, F3). NewOrder
/// fires on every placement, on every channel; OrderCancelled fires when
/// an order is cancelled through the staff transition path. Rejected is
/// deliberately NOT notified: rejection is itself a staff act on a pending
/// order the staff member is already looking at, while a cancel can hit a
/// confirmed/preparing order other staff are working.</summary>
public enum OrderNotificationKind
{
    NewOrder = 0, OrderCancelled = 1,
    // MVP-15: staff inbox completeness — rejected/ready from the order
    // transition, rider-assigned from Delivery, COD-failed from Payments
    // (the last two arrive through IOrderNotificationRaiser).
    OrderRejected = 2, OrderReady = 3, RiderAssigned = 4, CodFailed = 5
}

/// <summary>MVP-15: trusted cross-module raise seam for inbox kinds whose
/// event lives outside Orders (Delivery rider assignment, Payments COD
/// failure). Integration bridges Delivery/Payments ports onto this;
/// implementations must verify the order belongs to the named tenant and
/// never throw into the caller's money/delivery path.
/// CodFailed hardening (2026-12-21): when episodeStartedAtUtc is
/// supplied (the Payments fail transition's timestamp), the raise is
/// dedupe-keyed to that episode — a recovery re-raise from the
/// already-Failed path creates the row only if the first raise was
/// lost, and never duplicates it; a later reopen→fail episode has a
/// later start and raises its own row.</summary>
public interface IOrderNotificationRaiser
{
    Task RaiseOrderNotificationAsync(Guid tenantId, Guid orderId,
        OrderNotificationKind kind, CancellationToken ct = default,
        DateTime? episodeStartedAtUtc = null);
}

/// <summary>One staff-inbox row as the Notifications scan sees it:
/// identity and snapshot facts only (order number, branch) — never
/// customer PII, contents or money. Kind travels as the enum; the
/// Integration bridge maps it to its stored name.</summary>
public sealed record OrderNotificationScanDto(Guid Id, Guid TenantId,
    OrderNotificationKind Kind, Guid OrderId, string OrderNumber,
    Guid BranchId, DateTime CreatedAtUtc);

/// <summary>Trusted scan seam over the staff inbox for push fan-out
/// (Notifications module, bridged in Integration). Cross-tenant by
/// design: the caller is the dispatch worker under RLS system
/// scope, never a tenant request. Rows strictly after the
/// (CreatedAtUtc, Id) cursor, oldest first, bounded by batch;
/// GetLatestCursorAsync is the deploy-time seed (newest row), so
/// first deploy never fans out history. No permission leg: the
/// worker is a system caller and recipient resolution happens in
/// Notifications.</summary>
public interface IOrderNotificationScanReader
{
    Task<IReadOnlyList<OrderNotificationScanDto>> ListSinceAsync(
        DateTime afterCreatedAtUtc, Guid afterId, int batch,
        CancellationToken ct = default);

    Task<(DateTime CreatedAtUtc, Guid Id)?> GetLatestCursorAsync(
        CancellationToken ct = default);
}

/// <summary>One row of the staff order-notification inbox (D-119, F3): the
/// Orders mirror of Subscription's TenantAlertDto (D-044). The facts are
/// snapshots frozen at creation — a later order edit never rewrites the
/// notification — and there is deliberately no message text: the client
/// renders from Kind + facts, keeping rendering client-side (English only, D-151)
/// (PRD §17). IsRead / ReadAtUtc are CALLER-relative since D-124 (B-06):
/// read state is per user (ORD_OrderNotificationReads), so two staff
/// members see independent badges for the same notification.</summary>
public sealed record OrderNotificationDto(Guid Id, OrderNotificationKind Kind, Guid OrderId, string OrderNumber,
    Guid BranchId, OrderChannel Channel, OrderType OrderType, decimal Total, string Currency,
    DateTime CreatedAtUtc, bool IsRead, DateTime? ReadAtUtc,
    // D-126 (B-15): the soft duplicate flag rides the NewOrder notification,
    // appended.
    bool IsPossibleDuplicate = false,
    // Table snapshot (2026-12-16), appended: dine-in table name.
    string? TableName = null,
    // MVP-15: branch label on inbox rows (composed at read time).
    string? BranchName = null,
    // ORD-UX-01 review: the order's CURRENT status, composed at read
    // time (the notification facts above stay frozen snapshots). Lets
    // the inbox say "still waiting" only while that is true. Null when
    // the order row is gone (erasure) — never invented.
    OrderStatus? OrderStatus = null);

// ---------------------------------------------------------------------------
// Dine-in table sessions (D-121, F5 — PRD §2.4/§6; amends D-004)
// ---------------------------------------------------------------------------

/// <summary>The lifecycle of a dine-in table session (D-121, F5): Open
/// (orders may be added) → BillRequested (the bill has been asked for; adds
/// are blocked) → Closed (every order terminal and settled). Cancelled is
/// the staff void for a session that never carried a live order. Sessions
/// are owned by Orders — Store's BranchTable carries no occupancy state
/// and never will; a session is ordering state whose entire content is
/// orders.</summary>
public enum TableSessionStatus { Open = 0, BillRequested = 1, Closed = 2, Cancelled = 3 }

/// <summary>
/// Opens a table session on the staff plane (D-121, F5). Staff can
/// always open a table; whether a guest scan may also open one is the
/// branch activation mode (E-01: scan_and_order default, or
/// waiter_activation for the old staff-first control). BranchId/TableId
/// are plain values staff read from Store's own table list; Orders holds no
/// by-id table read (an accepted MVP seam, recorded in D-121 — a bogus id
/// is tenant-contained and staff-supplied only, while the customer QR path
/// is fully validated through Store's ITableContextResolver). WaiterUserId,
/// when supplied, must be a member of the tenant's staff (validated through
/// the F4 membership port) else orders.waiter_not_member. CustomerName /
/// CustomerPhone are the session's defaults for its orders (an order still
/// needs a phone — the §14 public-lookup key — from the session or its own
/// request).
/// </summary>
public sealed record OpenTableSessionRequest(Guid BranchId, Guid TableId,
    Guid? WaiterUserId = null, string? CustomerName = null, string? CustomerPhone = null);

/// <summary>
/// Adds one order to an open session (D-121, F5). Deliberately NOT
/// CreateStaffOrderRequest: the session is server state, not a client
/// field, so a client can never attach an order to another session (or
/// another tenant's session) by guessing an id on the generic create path —
/// the generic staff create rejects OrderType.DineIn outright. Name/phone
/// default from the session and are optional (E-02: the table is the
/// identity); supplied values must still be usable.
/// </summary>
public sealed record CreateSessionOrderRequest(IReadOnlyList<OrderLineRequest> Lines,
    string IdempotencyKey, string? CustomerName = null, string? CustomerPhone = null,
    string? Notes = null,
    // D-124 (B-04): the optional order-level discount, appended — the same
    // triplet as CreateStaffOrderRequest (D-118), STAFF plane only. The
    // customer QR request (PublicDineInOrderRequest) deliberately carries
    // NO discount fields: a customer can never self-discount (the D-118
    // rule). The discount is per session-ORDER (per placement), not per
    // session, matching the per-order snapshot model; it flows through the
    // same discount guard/snapshot code as generic placement, including
    // the B-03 approval tier.
    OrderDiscountType DiscountType = OrderDiscountType.None, decimal? DiscountValue = null,
    string? DiscountReason = null);

/// <summary>Closes a session (D-121, F5): allowed from Open or
/// BillRequested, only when every session order is terminal AND every
/// Completed order is fully settled, else orders.session_not_settled.
/// Payments are recorded per order through the existing payment path —
/// there is no session-level payment operation and no split bill (PRD §8
/// defers split bills).</summary>
public sealed record CloseTableSessionRequest(Guid? ExpectedConcurrencyStamp = null);

/// <summary>Cancels a session (D-121, F5): a reason is required (≤ 500);
/// allowed only when the session has no orders, or all its orders are
/// already Cancelled/Rejected, else orders.session_not_settled — live
/// orders are cancelled individually through the existing transition path,
/// with the D-115 refund guard applying per order.</summary>
public sealed record CancelTableSessionRequest(string Reason, Guid? ExpectedConcurrencyStamp = null);

/// <summary>One table session (D-121, F5): the staff-facing session header.
/// OpenedByUserId is the staff opener, or null when a guest scan opened
/// the session in scan_and_order mode (E-01 — the opener kind);
/// ClosedAtUtc/closed-by are recorded at closure.</summary>
public sealed record TableSessionDto(Guid Id, Guid BranchId, Guid TableId, TableSessionStatus Status,
    Guid? WaiterUserId, Guid? OpenedByUserId, string? CustomerName, string? CustomerPhone,
    DateTime OpenedAtUtc, DateTime? BillRequestedAtUtc, DateTime? ClosedAtUtc, Guid ConcurrencyStamp,
    // D-126 (B-14/B-13): the snapshotted expiry and the waiter-assignment
    // audit (who + when), appended.
    DateTime? ExpiresAtUtc = null, DateTime? WaiterAssignedAtUtc = null,
    Guid? WaiterAssignedByUserId = null,
    // Table snapshot (2026-12-16), appended: the table name as it
    // was when the session opened (legacy fallback: live name).
    string? TableName = null,
    // Move-bill audit (2027-01-02), appended: the last table move's
    // from-table, instant and actor; null when never moved.
    Guid? LastMovedFromTableId = null, string? LastMovedFromTableName = null,
    DateTime? LastMovedAtUtc = null, Guid? LastMovedByUserId = null);

/// <summary>Moves a live session (bill + guest screen) to a free
/// table in the same branch (2027-01-02). Orders already on the bill
/// keep their as-sold table snapshot; the kitchen is not re-fired.</summary>
public sealed record MoveTableSessionRequest(Guid TargetTableId,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>
/// Reassigns the waiter of a table session (D-126, B-13 — PRD §5's
/// assign/**reassign** leg, the session counterpart of the Delivery
/// module's rider assignment). A null <see cref="WaiterUserId"/>
/// unassigns. The waiter must be a member of the session's tenant — the
/// same open-time validation, answering orders.waiter_not_member.
/// Reassignment is allowed only while the session is Open or BillRequested.
/// </summary>
public sealed record AssignSessionWaiterRequest(Guid? WaiterUserId);

/// <summary>The public session-bill lookup body (D-126, B-12): the table QR
/// token, in a POST body exactly like the dine-in placement — never in a
/// URL. The token is the only credential: it authorizes adding items, so
/// it authorizes reading the bill those items compose.</summary>
public sealed record PublicTableBillRequest(string Token);

/// <summary>One order's line on the PUBLIC session bill (D-126, B-12): the
/// order number and its frozen money snapshots — deliberately NO order id
/// or any other internal Guid (the PublicOrderReceiptDto discipline).
/// E-08: Items carries the round's lines as sold (the id-free public
/// receipt projection — names, variant, quantity, unit/line price,
/// modifiers, deal composition) so the guest can verify every rupee;
/// OutstandingAmount is this round's still-to-pay (0 on a
/// Cancelled/Rejected round, which is listed but never counted);
/// CreatedAtUtc is when the round was submitted. All appended.</summary>
public sealed record PublicTableSessionBillOrderDto(string OrderNumber, OrderStatus Status,
    PaymentStatus PaymentStatus, decimal Subtotal, decimal DiscountAmount, decimal TaxAmount,
    decimal Total, decimal AmountPaid, decimal AmountRefunded,
    // D-133 (A-05): the order's service-charge amount, appended — the
    // public bill carries the same money breakouts as the staff bill.
    decimal ServiceChargeAmount = 0m,
    IReadOnlyList<PublicOrderReceiptItemDto>? Items = null,
    decimal OutstandingAmount = 0m,
    DateTime? CreatedAtUtc = null);

/// <summary>
/// The public (customer) running bill for a table's session (D-126, B-12;
/// E-08): the id-free projection of TableSessionBillDto — same sums over
/// the same frozen snapshots, so the customer's bill always matches the
/// staff bill totals; the backend sums are authoritative and the guest
/// UI never recomputes them. No session id, no table/branch ids, no
/// customer name/phone. Read-only: this plane never changes session
/// state (expiry evaluation aside, which only closes a dead session) and
/// carries no settle/close operation for the guest. E-08 appended:
/// Currency (the orders' own), IsFinal + ClosedAtUtc for the final bill
/// a Closed/Cancelled sitting still returns to the table-token holder
/// for a bounded window after it ends (only while it is the table's
/// most recent sitting and it carried at least one order — a newer
/// sitting, live or empty, replaces it, so the next party never reads
/// the previous party's bill through the shared printed QR).
/// </summary>
public sealed record PublicTableSessionBillDto(TableSessionStatus Status,
    IReadOnlyList<PublicTableSessionBillOrderDto> Orders,
    decimal Subtotal, decimal DiscountAmount, decimal TaxAmount, decimal DeliveryCharge,
    decimal Total, decimal AmountPaid, decimal AmountRefunded, decimal OutstandingAmount,
    // D-133 (A-05): the bill's service-charge sum over live orders,
    // appended — same sums as the staff bill, so the customer's bill
    // reconciles with it exactly.
    decimal ServiceChargeAmount = 0m,
    string? Currency = null,
    bool IsFinal = false,
    DateTime? ClosedAtUtc = null);

/// <summary>One order's line on the running bill (D-121, F5): the order's
/// frozen F1 money snapshots — the bill sums snapshots, it never
/// recomputes.</summary>
public sealed record TableSessionBillOrderDto(Guid OrderId, string OrderNumber, OrderStatus Status,
    PaymentStatus PaymentStatus, decimal Subtotal, decimal DiscountAmount, decimal TaxAmount,
    decimal Total, decimal AmountPaid, decimal AmountRefunded,
    // D-133 (A-05): the order's service-charge amount, appended after
    // TaxAmount's position in the sums (amount only — like tax, the
    // per-order bill line carries no rate).
    decimal ServiceChargeAmount = 0m);

/// <summary>
/// The running bill for a session (D-121, F5): the per-order F1 snapshots
/// summed over the session's LIVE orders (Cancelled/Rejected orders are
/// listed in Orders with their status but excluded from the sums — the
/// summary-report live/dead split). DeliveryCharge is structurally 0 for
/// dine-in and is carried so the bill shape is the receipt shape (F2).
/// OutstandingAmount == Total − (AmountPaid − AmountRefunded).
/// </summary>
public sealed record TableSessionBillDto(Guid SessionId, Guid BranchId, Guid TableId,
    TableSessionStatus Status, IReadOnlyList<TableSessionBillOrderDto> Orders,
    decimal Subtotal, decimal DiscountAmount, decimal TaxAmount, decimal DeliveryCharge,
    decimal Total, decimal AmountPaid, decimal AmountRefunded, decimal OutstandingAmount,
    // D-133 (A-05): the bill's service-charge sum over live orders,
    // appended after TaxAmount's position in the sums.
    decimal ServiceChargeAmount = 0m);

/// <summary>A session with its running bill (D-121, F5): the single staff
/// read behind GET /orders/table-sessions/{id}.</summary>
public sealed record TableSessionDetailDto(TableSessionDto Session, TableSessionBillDto Bill);

/// <summary>
/// A customer dine-in order placed by scanning the table QR (D-121, F5):
/// the QR token travels in the BODY, exactly like /qr/table/validate. The
/// token resolves through Store's ITableContextResolver (oracle-free:
/// every failure is the identical orders.not_found). Session start
/// follows the branch activation mode (E-01): scan_and_order (default)
/// opens/joins the table's session server-side; waiter_activation joins
/// only an already staff-opened Open session — no session, or a
/// BillRequested one, is the same orders.not_found on this plane.
/// Guest identity is OPTIONAL (E-02, owner default): CustomerName /
/// CustomerPhone may both be absent — the table + order number are the
/// identity — and either may be given alone; a supplied phone must
/// still be a valid Pakistani mobile, a supplied name must fit.
/// ExpectedTotal is honoured exactly like public placement
/// (orders.price_changed passes through; it is not an existence signal).
/// </summary>
public sealed record PublicDineInOrderRequest(string Token, IReadOnlyList<OrderLineRequest> Lines,
    string? CustomerName, string? CustomerPhone, string IdempotencyKey,
    decimal? ExpectedTotal = null, string? Notes = null,
    // Dine-in verification (2026-12-16), appended optional: the
    // guest phone's fix and how location permission went
    // (granted | denied | unavailable | unsupported). Evaluated
    // only after token + session validate; raw coordinates are
    // never stored — outcome/policy/rounded accuracy snapshot.
    DineInLocationDto? Location = null, string? LocationStatus = null,
    bool AcceptOrderingTerms = false,
    string? AcceptedTermsContentSha256 = null);

/// <summary>One browser geolocation fix as the guest page reports
/// it: coordinates in decimal degrees and the accuracy radius in
/// metres (the browser's own figure, validated server-side).</summary>
public sealed record DineInLocationDto(decimal Latitude, decimal Longitude, decimal AccuracyMeters);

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

/// <summary>MVP-17: one corrected line quantity (snapshot prices stand).</summary>
public sealed record AmendOrderLineRequest(Guid ItemId, int Quantity);

/// <summary>MVP-17 order correction: null fields keep current values;
/// Reason is mandatory and lands in history with before/after.</summary>
public sealed record AmendOrderRequest(string Reason,
    string? CustomerName = null, string? CustomerPhone = null,
    string? DeliveryAddress = null, string? DeliveryInstructions = null,
    IReadOnlyList<AmendOrderLineRequest>? Lines = null,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>Advances fulfillment (design §8): legal only while the order is
/// Ready, along the fulfillment chain for its type. Reason (D-124, B-05,
/// appended optional) is recorded on the fulfillment history entry the
/// advance writes — it is how a failed delivery carries its reason
/// ("customer unavailable", "address not found"); at most 500 characters.</summary>
public sealed record AdvanceFulfillmentRequest(FulfillmentStatus TargetStatus,
    Guid? ExpectedConcurrencyStamp = null, string? Reason = null);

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

/// <summary>A generated file download (the CatalogFileDto shape): raw bytes,
/// the content type and the download file name.</summary>
public sealed record OrdersFileDto(byte[] Content, string ContentType, string FileName);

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
/// orders.price_changed, orders.channel_not_eligible, orders.branch_closed,
/// orders.channel_not_in_plan, orders.channel_switched_off (E-09: the
/// staff plane names the failed eligibility leg; the public plane gets
/// branch_closed distinctly and channel_not_eligible for the collapsed
/// entitlement/configuration legs),
/// orders.payment_method_not_eligible, orders.invalid_amount,
/// orders.payment_already_collected, orders.forbidden, orders.tenant_suspended,
/// orders.delivery_out_of_area, orders.rider_not_member, orders.validation,
/// orders.session_already_open, orders.session_not_open,
/// orders.session_not_settled, orders.waiter_not_member,
/// orders.discount_approval_required)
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

    /// <summary>Incremental changes since an opaque cursor (orders.view,
    /// branch-scoped exactly like the list). Null cursor = seed: returns
    /// no items and a cursor at server-now, so polling never replays
    /// history. Default body keeps test fakes compiling.</summary>
    Task<OrdersResult<OrderChangesDto>> GetOrderChangesAsync(
        string? cursor = null, Guid? branchId = null, CancellationToken ct = default)
        => Task.FromResult(OrdersResult<OrderChangesDto>.Success(
            new OrderChangesDto(Array.Empty<OrderSummaryDto>(), cursor, DateTime.UtcNow, false)));

    /// <summary>Order counts by status in ONE grouped query (orders.view,
    /// Phase 2 PERF-04): dashboards poll this instead of fetching a page
    /// per status only to read totalCount. Branch-filtered and
    /// authorized-branch intersected exactly like the list. Default body
    /// keeps test fakes compiling; OrderService implements it.</summary>
    Task<OrdersResult<OrderStatusCountsDto>> GetOrderCountsAsync(Guid? branchId = null, CancellationToken ct = default)
        => Task.FromResult(OrdersResult<OrderStatusCountsDto>.Success(
            new OrderStatusCountsDto(0, 0, 0, 0, 0, 0, 0)));

    /// <summary>The full order read (orders.view): items, snapshots, totals,
    /// history and payments. A foreign tenant's order is orders.not_found.</summary>
    Task<OrdersResult<OrderDetailDto>> GetOrderAsync(Guid orderId, CancellationToken ct = default);

    /// <summary>One lifecycle transition (design §8): confirm/reject/cancel/
    /// complete require orders.update; start-preparing/mark-ready require
    /// kitchen.update (or orders.update). Every transition writes history in
    /// the same transaction.</summary>
    Task<OrdersResult<OrderDetailDto>> TransitionAsync(Guid orderId, OrderTransitionRequest request, CancellationToken ct = default);

    /// <summary>MVP-17 smallest amendment path: staff correct contact/
    /// address and line quantities before Ready, unpaid only, with a
    /// reason; totals recalculated server-side from snapshot prices and
    /// before/after written to history. Default body keeps fakes compiling.</summary>
    Task<OrdersResult<OrderDetailDto>> AmendOrderAsync(Guid orderId, AmendOrderRequest request, CancellationToken ct = default)
        => Task.FromResult(OrdersResult<OrderDetailDto>.Fail(
            "orders.not_supported", "Order correction is not available.", 501));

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
    Task<OrdersResult<KitchenQueueDto>> GetKitchenQueueAsync(Guid branchId, CancellationToken ct = default);

    /// <summary>Counts and money summary over a date range (orders.view):
    /// sales from Completed only; collected kept separate from totals.
    /// Same range guard as the reports (B7): inverted or over 366 days
    /// answers orders.validation.</summary>
    Task<OrdersResult<OrderSummaryReportDto>> GetOrderSummaryAsync(DateTime fromUtc, DateTime toUtc, Guid? branchId = null, CancellationToken ct = default);

    /// <summary>Hourly income for one shop-local day (Today dashboard):
    /// the summary's measures in 24 zero-filled hour buckets. Date
    /// defaults to today in the reporting timezone; the day boundaries
    /// are that zone's midnights. Same gate as the summary
    /// (orders.view AND (billing.view OR tenants.members.read)),
    /// branch-scoped callers narrowed to their own branches, and —
    /// like the summary — never gated by reports.advanced.</summary>
    Task<OrdersResult<HourlyIncomeDto>> GetHourlyIncomeAsync(DateOnly? date = null, Guid? branchId = null, CancellationToken ct = default);

    /// <summary>Today live summary (2027-01-02): one aggregate read
    /// for the Today screen. Same money gate as hourly income
    /// (orders.view AND (billing.view OR tenants.members.read));
    /// branchId omitted = all branches the caller is assigned to, a
    /// supplied branchId the caller is not assigned to answers 403
    /// (never a silently narrowed empty summary).</summary>
    Task<OrdersResult<TodayLiveSummaryDto>> GetTodayLiveSummaryAsync(Guid? branchId = null, CancellationToken ct = default)
        => Task.FromResult(OrdersResult<TodayLiveSummaryDto>.Fail(
            "orders.forbidden", "The current user does not have permission to perform this order operation.", 403));

    /// <summary>Daily sales series over a range (orders.view; A-04,
    /// D-130): the summary's measures bucketed by UTC day, sparse,
    /// ascending. An inverted range or a span over 366 days answers
    /// orders.validation.</summary>
    Task<OrdersResult<IReadOnlyList<DailySalesDto>>> GetDailySalesAsync(DateTime fromUtc, DateTime toUtc, Guid? branchId = null, CancellationToken ct = default);

    /// <summary>Branch comparison over a range (orders.view; A-04,
    /// D-130): the summary's measures grouped by branch. A branch with
    /// no orders in range is absent. Same range guard as the daily
    /// series.</summary>
    Task<OrdersResult<IReadOnlyList<BranchSalesDto>>> GetBranchComparisonAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);

    /// <summary>Cash/digital totals over a range (orders.view; A-04,
    /// D-130): payment rows grouped by method, bucketed by the day the
    /// money moved (payment CreatedAtUtc). Both methods always present,
    /// zero-filled. Same range guard.</summary>
    Task<OrdersResult<IReadOnlyList<PaymentMethodTotalDto>>> GetPaymentMethodTotalsAsync(DateTime fromUtc, DateTime toUtc, Guid? branchId = null, CancellationToken ct = default);

    /// <summary>Best sellers over a range (orders.view; A-04, D-130):
    /// item snapshots of LIVE orders (Cancelled/Rejected excluded),
    /// ranked by quantity sold. Limit defaults to 10, clamped to
    /// [1, 50]. Same range guard.</summary>
    Task<OrdersResult<IReadOnlyList<TopProductDto>>> GetTopProductsAsync(DateTime fromUtc, DateTime toUtc, Guid? branchId = null, int limit = 10, CancellationToken ct = default);

    /// <summary>Staff/waiter activity over a range (orders.view; A-04,
    /// D-130): counts and amounts from the actor facts already recorded
    /// on orders, status history, payments and table sessions, with
    /// display names composed through Identity's contact reader (B7).
    /// Same range guard.</summary>
    Task<OrdersResult<IReadOnlyList<StaffActivityDto>>> GetStaffActivityAsync(DateTime fromUtc, DateTime toUtc, Guid? branchId = null, CancellationToken ct = default);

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
    Task<OrdersResult<int>> GetUnreadNotificationCountAsync(Guid? branchId = null, CancellationToken ct = default);

    /// <summary>Marks one staff notification read (orders.view, D-119/F3):
    /// idempotent — re-marking changes nothing. A foreign tenant's
    /// notification is orders.not_found.</summary>
    Task<OrdersResult<OrderNotificationDto>> MarkOrderNotificationReadAsync(Guid notificationId, CancellationToken ct = default);

    /// <summary>Marks every currently-visible unread staff notification read
    /// for the CALLING user (orders.view, D-119/F3 + D-124 per-user reads):
    /// the set-based form of <see cref="MarkOrderNotificationReadAsync"/>,
    /// restricted to the caller's tenant and authorized branches exactly
    /// like the list/count, with the same optional branch filter as the
    /// list. Returns how many notifications this call newly marked read;
    /// idempotent — a repeat call returns 0, other users' read state is
    /// untouched, and first-read times of already-read rows stand. An
    /// actorless system call marks nothing and returns 0.</summary>
    Task<OrdersResult<int>> MarkAllOrderNotificationsReadAsync(Guid? branchId = null, CancellationToken ct = default);

}

/// <summary>
/// Platform-support order reads (D-127, B-17): the Subscription platform
/// surface is the precedent — the tenant id is EXPLICIT (the caller is
/// platform support acting across tenants by design), every operation
/// re-checks the platform.support.read permission in-layer through the
/// platform permission check, and the surface is READ-ONLY: no mutation
/// operation exists here and none may be added without a new decision
/// (impersonation is a recorded non-goal, D-127). A foreign order id under
/// the named tenant answers orders.not_found, exactly like the tenant
/// plane — the read never leaks across tenants.
/// </summary>
public interface IPlatformOrderReadService
{
    /// <summary>Lists one named tenant's orders with the tenant plane's own
    /// filters (<see cref="OrderListQuery"/>). Guard failure answers an
    /// empty page (the ListOrdersAsync pattern).</summary>
    Task<OrdersPage<OrderSummaryDto>> ListOrdersForTenantAsync(Guid tenantId, OrderListQuery query, CancellationToken ct = default);

    /// <summary>The full detail of one of the named tenant's orders
    /// (items, snapshots, totals, history, payments). Guard failure is
    /// orders.forbidden (403); an order that is not the named tenant's is
    /// orders.not_found (404).</summary>
    Task<OrdersResult<OrderDetailDto>> GetOrderForTenantAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
}

/// <summary>
/// Orders CSV export (D-127, B-19; gate closed by MVP-06): the tenant
/// plane's list, exported. The export runs over the SAME
/// <see cref="OrderListQuery"/> filters as
/// <see cref="IOrderService.ListOrdersAsync"/> and is gated like the
/// sales reports — orders.view AND (billing.view OR
/// tenants.members.read), checked in-layer — because the file
/// bulk-carries customer names, phones and amounts, which orders.view
/// alone (waiter/kitchen) must not reach. A stated date range may span
/// at most 366 days (orders.validation beyond that). The row cap is 10,000: a
/// filter set matching more rows fails with orders.export_limit_exceeded
/// and exports NOTHING — a truncated file that looks complete is worse
/// than a clear refusal; narrow the filters instead. The writer follows
/// the Catalog export (CAT-13/14): UTF-8 BOM, invariant formatting, and
/// spreadsheet formula-injection neutralization on every text cell.
/// </summary>
public interface IOrderExportService
{
    Task<OrdersResult<OrdersFileDto>> ExportOrdersCsvAsync(OrderListQuery query, CancellationToken ct = default);
}

/// <summary>
/// Dine-in table sessions (D-121, F5 — PRD §2.4/§6; amends D-004),
/// implemented by the same OrderService as <see cref="IOrderService"/>.
/// Sessions are staff-opened only (the waiter-activation control); orders
/// join a session only through AddSessionOrderAsync on this plane or the
/// QR path on <see cref="IOrderPublicService"/> — never through the generic
/// staff create, which rejects OrderType.DineIn. A foreign tenant's session
/// is orders.not_found on every operation.
/// </summary>
public interface ITableSessionService
{
    /// <summary>Opens a session for a table (orders.create, fresh): at most
    /// one live (Open/BillRequested) session per table — a second open
    /// answers orders.session_already_open (409). A supplied waiter who is
    /// not a tenant member answers orders.waiter_not_member (400).</summary>
    Task<OrdersResult<TableSessionDto>> OpenTableSessionAsync(OpenTableSessionRequest request, CancellationToken ct = default);

    /// <summary>Lists the tenant's sessions (orders.view) with bounded
    /// paging; guard failure answers an empty page (the ListOrdersAsync
    /// pattern).</summary>
    Task<OrdersPage<TableSessionDto>> ListTableSessionsAsync(Guid branchId, TableSessionStatus? status, int page, int pageSize, CancellationToken ct = default);

    /// <summary>One session with its running bill (orders.view): the bill
    /// sums the session orders' frozen F1 snapshots.</summary>
    Task<OrdersResult<TableSessionDetailDto>> GetTableSessionAsync(Guid sessionId, CancellationToken ct = default);

    /// <summary>Adds a DineIn order to an Open session (orders.create,
    /// fresh): a non-Open session answers orders.session_not_open (409).
    /// Tenant/store/branch come from the session row, never the request.</summary>
    Task<OrdersResult<OrderDetailDto>> AddSessionOrderAsync(Guid sessionId, CreateSessionOrderRequest request, CancellationToken ct = default);

    /// <summary>Moves Open → BillRequested (orders.update, fresh) and
    /// stamps BillRequestedAtUtc; blocks further adds on both planes.
    /// Staff-only in MVP — PRD §2.4's customer bill request is served by
    /// the waiter in person (recorded in D-121).</summary>
    Task<OrdersResult<TableSessionDto>> RequestSessionBillAsync(Guid sessionId, CancellationToken ct = default);

    /// <summary>Moves BillRequested → Open (orders.update, fresh; MVP-08):
    /// the guests asked for the bill, then want another round — reopening
    /// clears BillRequestedAtUtc and re-enables adds on both planes (the
    /// guest page learns through its existing session polling). Only a
    /// BillRequested session can reopen; Open/Closed/Cancelled (incl.
    /// just-expired) answer orders.invalid_transition (409). The bill
    /// itself is untouched — every order already on it stays on it.</summary>
    Task<OrdersResult<TableSessionDto>> ReopenTableSessionAsync(Guid sessionId, CancellationToken ct = default);

    /// <summary>Closes a session (orders.update, fresh) from Open or
    /// BillRequested, only when every order is terminal and settled, else
    /// orders.session_not_settled (409). Records ClosedAtUtc + closed-by.</summary>
    Task<OrdersResult<TableSessionDto>> CloseTableSessionAsync(Guid sessionId, CloseTableSessionRequest request, CancellationToken ct = default);

    /// <summary>Cancels a session (orders.update, fresh): reason required;
    /// only with no orders, or all orders Cancelled/Rejected, else
    /// orders.session_not_settled (409).</summary>
    Task<OrdersResult<TableSessionDto>> CancelTableSessionAsync(Guid sessionId, CancelTableSessionRequest request, CancellationToken ct = default);

    /// <summary>Assigns, reassigns or (null) unassigns the session's waiter
    /// (orders.update, fresh; D-126/B-13): allowed only while the session
    /// is Open or BillRequested, else orders.invalid_transition (409); a
    /// waiter who is not a tenant member answers orders.waiter_not_member
    /// (400) — the open-time validation and failure shape, reused.</summary>
    Task<OrdersResult<TableSessionDto>> AssignSessionWaiterAsync(Guid sessionId, AssignSessionWaiterRequest request, CancellationToken ct = default);

    /// <summary>Moves a live (Open/BillRequested) session to a free
    /// table in the same branch (orders.update, fresh — the
    /// request-bill/close discipline). The bill and the guest screen
    /// move together (the new table's QR resolves the session; the
    /// old table becomes free); orders on the bill are untouched, so
    /// the kitchen never sees them again. An occupied target answers
    /// orders.table_occupied (409); a foreign/inactive target table
    /// answers orders.not_found (404); moving to the current table
    /// is an idempotent success.</summary>
    Task<OrdersResult<TableSessionDto>> MoveTableSessionAsync(Guid sessionId, MoveTableSessionRequest request, CancellationToken ct = default)
        => Task.FromResult(OrdersResult<TableSessionDto>.Fail(
            "orders.not_found", "The table session was not found.", 404));
}

/// <summary>
/// Customer management (A-01, D-131 — PRD §7), implemented by the same
/// OrderService as <see cref="IOrderService"/> (the ITableSessionService
/// precedent). The customer record is a staff-side operational record
/// derived from orders at placement, keyed by (tenant, normalized
/// phone) — NOT a customer account: there is no customer-facing
/// operation here and none may be added to any public plane. Reads
/// require orders.view; staff edits require orders.update (fresh).
/// No new permission keys: customer curation is order operations work.
/// A foreign tenant's customer is orders.not_found on every operation.
/// </summary>
public interface IOrderCustomerService
{
    /// <summary>Lists the tenant's customers (orders.view), most
    /// recent order first; guard failure answers an empty page (the
    /// ListOrdersAsync pattern).</summary>
    Task<OrdersPage<CustomerListItemDto>> ListCustomersAsync(CustomerListQuery query, CancellationToken ct = default);

    /// <summary>One customer with its address book (orders.view).</summary>
    Task<OrdersResult<CustomerDetailDto>> GetCustomerAsync(Guid customerId, CancellationToken ct = default);

    /// <summary>Updates the staff-owned Notes/Preferences only
    /// (orders.update, fresh). Over-length answers orders.validation;
    /// a stale ExpectedConcurrencyStamp answers
    /// orders.concurrency_conflict.</summary>
    Task<OrdersResult<CustomerDetailDto>> UpdateCustomerAsync(Guid customerId, UpdateCustomerRequest request, CancellationToken ct = default);

    /// <summary>Adds an address to the customer's book (orders.update,
    /// fresh). A duplicate trimmed address text answers
    /// orders.validation. Staff adds are NOT subject to the placement
    /// auto-capture cap.</summary>
    Task<OrdersResult<CustomerDetailDto>> AddCustomerAddressAsync(Guid customerId, SaveCustomerAddressRequest request, CancellationToken ct = default);

    /// <summary>Edits one address of the customer (orders.update,
    /// fresh); an address not of this customer is orders.not_found.</summary>
    Task<OrdersResult<CustomerDetailDto>> UpdateCustomerAddressAsync(Guid customerId, Guid addressId, SaveCustomerAddressRequest request, CancellationToken ct = default);

    /// <summary>Hard-deletes one address (orders.update, fresh).
    /// Deleting the default promotes NO other address.</summary>
    Task<OrdersResult<CustomerDetailDto>> DeleteCustomerAddressAsync(Guid customerId, Guid addressId, CancellationToken ct = default);

    /// <summary>The customer's paged order history (orders.view),
    /// reusing OrderSummaryDto: orders linked by CustomerId, plus the
    /// defensive leg of unlinked orders whose phone matches the
    /// customer's normalized phone. A missing customer answers an
    /// empty page (list semantics).</summary>
    Task<OrdersPage<OrderSummaryDto>> ListCustomerOrdersAsync(Guid customerId, int page, int pageSize, CancellationToken ct = default);

    /// <summary>MVP-09: merge source into survivor (orders.update, fresh,
    /// tenant-wide). Keeps all orders/addresses under the survivor.</summary>
    Task<OrdersResult<CustomerDetailDto>> MergeCustomersAsync(Guid survivorId, MergeCustomersRequest request, CancellationToken ct = default);

    /// <summary>MVP-09: correct the phone (orders.update, fresh,
    /// tenant-wide). A number another customer holds is refused.</summary>
    Task<OrdersResult<CustomerDetailDto>> CorrectCustomerPhoneAsync(Guid customerId, CorrectCustomerPhoneRequest request, CancellationToken ct = default);

    /// <summary>MVP-09: delete the customer record and its address book
    /// (orders.update, fresh, tenant-wide). Orders keep their snapshots
    /// and lose only the link to this record.</summary>
    Task<OrdersResult<bool>> DeleteCustomerAsync(Guid customerId, CancellationToken ct = default);

    /// <summary>MVP-09: erase personal details (orders.update, fresh,
    /// tenant-wide, confirm flag required): name/phone/notes/addresses
    /// go, orders are anonymised, money rows remain.</summary>
    Task<OrdersResult<bool>> EraseCustomerAsync(Guid customerId, EraseCustomerRequest request, CancellationToken ct = default);

    /// <summary>MVP-09: export everything held about one customer
    /// (orders.view + the Customers gate).</summary>
    Task<OrdersResult<CustomerExportDto>> ExportCustomerAsync(Guid customerId, CancellationToken ct = default);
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

    /// <summary>Places a Website-channel order at the store's MAIN branch
    /// (D-125, B-10): the default-branch sugar over
    /// <see cref="PlacePublicOrderAsync"/> — the main branch is resolved
    /// through Store's public lookup and the placement delegates to the
    /// identical funnel with that branch's code. A store with no Active
    /// main branch (or not publicly visible at all) answers the same
    /// generic orders.not_found as every other non-servable state.</summary>
    Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicOrderAtMainBranchAsync(string? slug,
        PublicOrderRequest request, CancellationToken ct = default);

    /// <summary>The minimal status projection (S-01): the customer's phone
    /// must match the order's phone AND the per-order access token issued
    /// at placement must verify against its stored hash; every mismatch —
    /// unknown store/number, wrong phone, missing/malformed/wrong token,
    /// an order with no token issued — answers the same orders.not_found.</summary>
    Task<OrdersResult<PublicOrderStatusDto>> GetPublicOrderStatusAsync(string? slug, string? orderNumber,
        string? phone, string? accessToken, CancellationToken ct = default);

    /// <summary>The public itemized receipt (D-119, F2; S-01): the same
    /// phone-and-token, oracle-free lookup as the status projection. The
    /// returned DTO's StoreName is left empty — the Integration endpoint
    /// composes it from Store's public profile (see PublicOrderReceiptDto).</summary>
    Task<OrdersResult<PublicOrderReceiptDto>> GetPublicReceiptAsync(string? slug, string? orderNumber,
        string? phone, string? accessToken, CancellationToken ct = default);

    /// <summary>Cancels a customer's own order from the public plane
    /// (A-11, D-129; S-01): the order number + phone + access-token
    /// credential of the status lookup, only from PendingConfirmation,
    /// only while no collected
    /// money is outstanding (the D-115 refund gate — a paid order stays
    /// staff-handled). Success returns the same minimal projection as
    /// the status lookup. Lookup failures are the one identical
    /// orders.not_found; a found order that can no longer be
    /// customer-cancelled answers orders.invalid_transition, and a
    /// paid one orders.refund_required — neither is an existence
    /// signal beyond what the status lookup already shows the
    /// credential holder.</summary>
    Task<OrdersResult<PublicOrderStatusDto>> CancelPublicOrderAsync(string? slug, string? orderNumber,
        PublicOrderCancelRequest request, CancellationToken ct = default);

    /// <summary>Places a customer dine-in order from a table QR scan
    /// (D-121, F5; E-01/E-02): the token resolves through Store's
    /// ITableContextResolver and the order joins the table's Open
    /// session — opened by the scan itself in scan_and_order mode
    /// (the default), staff-opened in waiter_activation mode. Guest
    /// name/mobile are optional. Token/digital-menu/shape failures
    /// are the one identical orders.not_found. Once the token has
    /// resolved, a session-state refusal (BillRequested, waiter mode
    /// not yet opened, closed/ineligible branch, or losing the
    /// S-04 close/request-bill race) answers the additive
    /// orders.table_not_open (409) so the guest page can say plainly
    /// that the table is closed and keep the cart — the token holder
    /// already saw that state on validate, so it is no oracle.
    /// orders.price_changed, orders.idempotency_conflict, the
    /// dine-in verification refusals and orders.too_many_orders
    /// also pass through.</summary>
    Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicDineInOrderAsync(
        PublicDineInOrderRequest request, CancellationToken ct = default);

    /// <summary>The public running bill for a table's session
    /// (D-126, B-12; E-08): the QR token resolves through Store's
    /// ITableContextResolver and the bill composes the session's frozen
    /// snapshots, itemized per round. A live (Open/BillRequested)
    /// session answers its running bill; the table's most recent
    /// Closed/Cancelled session still answers its FINAL bill (read-only,
    /// IsFinal) for a bounded window after it ended, provided it
    /// carried at least one order — after that window, or once a newer
    /// sitting exists, it collapses like every other failure. EVERY
    /// failure — bad token, unknown table, no session, an old/empty
    /// terminal session, or a plan without the digital-menu entitlement
    /// (S-04: the same leg validate, menu and placement enforce) — is
    /// the one identical orders.not_found, exactly like placement on
    /// this plane. The token reaches only its own table's bill (S-03).</summary>
    Task<OrdersResult<PublicTableSessionBillDto>> GetPublicTableSessionBillAsync(
        PublicTableBillRequest request, CancellationToken ct = default);

    /// <summary>B9 + E-01 + S-03: the live table-session state for a
    /// QR token (Open / BillRequested), or null when the token is
    /// invalid or no live session exists — the light read behind
    /// /qr/table/validate. In scan_and_order mode (the default) a
    /// FRESH scan (allowAutoOpen) AUTO-OPENS the session when none
    /// is live, provided the branch channel legs pass (entitled ∧
    /// configured ∧ open — the same composed eligibility staff
    /// opening checks) and the per-table guest auto-open rate cap
    /// has room; a closed or ineligible branch opens nothing and
    /// answers null. allowAutoOpen=false is the join-only poll: it
    /// reports/joins a live sitting but never creates one, so a
    /// guest page left open after staff close the table cannot
    /// reopen it without a new scan. A branch with a location
    /// verification policy (check/strict) never auto-opens on
    /// validate either — the sitting opens at placement, after the
    /// verification verdict — so a photographed QR alone starts
    /// nothing there. In waiter_activation mode it stays a pure
    /// read. Same oracle-free collapse as the bill read.</summary>
    Task<TableSessionStatus?> GetPublicTableSessionStateAsync(string? token,
        bool allowAutoOpen = true, CancellationToken ct = default);
}

// ---------------------------------------------------------------------------
// Trusted order facts for the Delivery module (Integration adapter)
// ---------------------------------------------------------------------------

/// <summary>Order facts the Delivery board/detail/guards compose from.
/// Trusted server code only; explicit tenant; missing = null.</summary>
public sealed record OrderDeliveryFactsDto(Guid OrderId, Guid TenantId, Guid BranchId,
    string OrderNumber, OrderType OrderType, OrderStatus OrderStatus,
    string CustomerName, string CustomerPhone,
    string? DeliveryAddress, string? DeliveryInstructions,
    decimal? DeliveryLatitude, decimal? DeliveryLongitude,
    decimal Total, string Currency, decimal DeliveryCharge, DateTime CreatedAtUtc,
    // Q-14 (L6-06): the matched delivery-area name snapshotted at
    // placement, so staff board/detail can show which area qualified
    // the order even after the area is renamed or deleted.
    string? DeliveryZoneName = null);

/// <summary>Board facts with the truncation signal (audit D-04): the
/// active set is capped oldest-first, TotalActive is the true active
/// count, Truncated says live work exists beyond the cap.</summary>
public sealed record OrderDeliveryBoardFactsDto(IReadOnlyList<OrderDeliveryFactsDto> Items,
    int TotalActive, bool Truncated);

public interface IOrderDeliveryFactsReader
{
    Task<OrderDeliveryFactsDto?> GetOrderFactsAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
    /// <summary>Delivery-type orders for the board, newest first:
    /// Cancelled/Rejected excluded; active capped at the oldest 200 with
    /// a truncation signal; Completed bounded to the newest 200.</summary>
    Task<OrderDeliveryBoardFactsDto> ListDeliveryOrderFactsAsync(Guid tenantId, Guid? branchId, CancellationToken ct = default);
}


// ---------------------------------------------------------------------------
// Trusted payment facts for the Payments module (Integration adapter, D-149)
// ---------------------------------------------------------------------------

/// <summary>Payment facts CoreKit.Payments composes its COD lifecycle
/// from. Trusted server code only; explicit tenant; missing = null.</summary>
public sealed record OrderPaymentFactsDto(Guid OrderId, Guid TenantId, Guid BranchId,
    string OrderNumber, OrderType OrderType, OrderStatus OrderStatus,
    PaymentStatus PaymentStatus, decimal Total, decimal AmountPaid,
    decimal AmountRefunded, string Currency, OrderPaymentIntent? PaymentIntent);

public sealed record OrderCodCollectionResult(bool IsSuccess, string? Code,
    string? Message, int HttpStatus, decimal OutstandingAfter);

/// <summary>Implemented by a reader separate from OrderService (the
/// OrderDeliveryFactsReader DI-cycle discipline): OrderService composes
/// COD state through IOrderCodLifecyclePort, whose adapter reads these
/// facts. RecordCodCollectionAsync is the trusted system recording path
/// Payments calls AFTER its own fresh payments.confirm guard: it appends
/// the one ORD_OrderPayments cash row (idempotency-keyed) and moves
/// PaymentStatus, exactly like RecordPaymentAsync's core.</summary>
public interface IOrderPaymentFactsReader
{
    Task<OrderPaymentFactsDto?> GetPaymentFactsAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
    Task<OrderCodCollectionResult> RecordCodCollectionAsync(Guid tenantId, Guid orderId,
        Guid actorUserId, decimal amount, string idempotencyKey, string? reference,
        CancellationToken ct = default);
}

/// <summary>Orders' view of the Payments COD lifecycle (implemented in
/// Integration over CoreKit.Payments.Contracts; Orders never references
/// Payments contracts directly).</summary>
public interface IOrderCodLifecyclePort
{
    Task EnsureCodAsync(Guid tenantId, Guid orderId, Guid branchId, decimal expectedAmount, string currency, CancellationToken ct = default);
    Task OnOrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
    Task<bool> IsCollectedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);

    /// <summary>L4 F-1: a refund was recorded against a delivery order.
    /// A Collected COD row whose cash was handed back must reopen
    /// (Pending, due again) so the Delivered/Complete gates refuse until
    /// re-collection. The default is a no-op for partial compositions:
    /// Payments reconciles the row against order facts on its
    /// gate/collect/ensure paths regardless, so correctness never
    /// depends on this hook — the production Integration bridge
    /// overrides it to delegate to IPaymentsService.OnOrderRefundedAsync
    /// so the stored row (and COD list) is truthful immediately.</summary>
    Task OnOrderRefundedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        => Task.CompletedTask;
}

// ---------------------------------------------------------------------------
// Trusted print snapshot for the Printing module (Integration adapter, D-173)
// ---------------------------------------------------------------------------

/// <summary>The order snapshot CoreKit.Printing composes the customer
/// receipt / kitchen ticket documents from. Trusted server code only;
/// explicit tenant; missing = null. Names are snapshot-first (as
/// sold) so a reprint after a rename matches the original. The
/// discount REASON is deliberately not carried — no print document
/// may show it. Items reuse OrderItemDto (prep notes included):
/// Printing splits the two documents from this one shape and the
/// split is where omission becomes structural. Branch display
/// identity (logo/phones/address/timezone) is NOT here — Printing
/// composes it through Store's receipt-identity resolver, exactly as
/// GetReceiptAsync does for the staff bill page.</summary>
public sealed record OrderPrintSnapshotDto(Guid OrderId, Guid TenantId, Guid BranchId,
    string OrderNumber, string? StoreName, string BranchName,
    OrderType OrderType, OrderStatus OrderStatus, PaymentStatus PaymentStatus,
    OrderPaymentIntent? PaymentIntent, string? TableName, string? SectionName,
    string CustomerName, string CustomerPhone, string? DeliveryAddress,
    string? DeliveryInstructions, string? Notes,
    IReadOnlyList<OrderItemDto> Items,
    decimal Subtotal, decimal DiscountAmount,
    decimal TaxRatePercent, decimal TaxAmount,
    decimal ServiceChargeRatePercent, decimal ServiceChargeAmount,
    decimal DeliveryCharge, decimal Total, string Currency,
    decimal AmountPaid, decimal AmountRefunded, decimal OutstandingAmount,
    DateTime CreatedAtUtc);

/// <summary>Implemented by a reader separate from OrderService (the
/// OrderDeliveryFactsReader DI-cycle discipline). NO permission leg:
/// Printing enforces permission + own-branch before mapping, which
/// is what lets a kitchen.view-only holder read the kitchen document
/// (GetReceiptAsync's orders.view guard would deny them).</summary>
public interface IOrderPrintSnapshotReader
{
    Task<OrderPrintSnapshotDto?> GetPrintSnapshotAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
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
    /// <summary>Tenant scope: approve an above-threshold discount (B-03,
    /// enforced in the discount guard in CreateOrderAsync: a discount whose
    /// effective percentage of the subtotal exceeds the store threshold
    /// requires the caller to hold BOTH orders.discount and this
    /// permission, else orders.discount_approval_required (403).</summary>
    public const string DiscountsApprove = "discounts.approve";
    public const string Update = "orders.update";
    /// <summary>Tenant scope: view the kitchen queue.</summary>
    public const string KitchenView = "kitchen.view";
    /// <summary>Tenant scope: start preparing / mark ready.</summary>
    public const string KitchenUpdate = "kitchen.update";
    /// <summary>Platform scope: execute a tenant customer-data erasure
    /// (B-21(a), D-128). PlatformOnly with the platform-administrator grant,
    /// declared in Integration beside platform.subscriptions.manage.</summary>
    public const string PlatformDataErasure = "platform.orders.data_erasure";
    /// <summary>Tenant scope: record customer payments.</summary>
    public const string PaymentsConfirm = "payments.confirm";
    /// <summary>Tenant scope: view the customer book and sales reports.
    /// One leg of the Customers/Reports gate (the orders CSV export
    /// rides the same gate since MVP-06) — those surfaces require
    /// orders.view AND (billing.view OR tenants.members.read), enforced
    /// in-layer and at the endpoint filters so contract and UI agree
    /// (waiter/kitchen hold orders.view alone and are denied; cashier
    /// holds billing.view, manager tenants.members.read).</summary>
    public const string BillingView = "billing.view";
    /// <summary>Tenant/branch scope: view tenant members. The other leg
    /// of the Customers/Reports gate (see BillingView). For customers
    /// the grant must be tenant-scope; for reports a branch-scope grant
    /// (Branch Manager) also passes, matching the FE narrowing.</summary>
    public const string MembersRead = "tenants.members.read";
    /// <summary>Platform scope (D-127, B-17): read a tenant's orders for
    /// platform support. PlatformOnly, granted to the platform-admin
    /// template only; the platform order reads re-check it in-layer through
    /// IOrdersPermissionChecker.HasPlatformPermissionAsync. Read-only —
    /// there is deliberately no platform write counterpart.</summary>
    public const string PlatformSupportRead = "platform.support.read";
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

// ---------------------------------------------------------------------------
// Tenant data erasure (B-21(a), D-128 — PRD §7 retention/privacy controls)
// ---------------------------------------------------------------------------

/// <summary>
/// A platform-triggered erasure of one tenant's customer-identifying order
/// data (B-21(a), D-128): the platform operator's answer to a tenant owner's
/// privacy request. IRREVERSIBLE — the API carries that semantics explicitly
/// (<see cref="ConfirmIrreversible"/> must be true or nothing happens).
/// Financial records are NOT touched: amounts, totals, payments and statuses
/// stay exactly as recorded; only personal identifiers (customer name, phone,
/// delivery address/instructions, order notes, and the same fields on dine-in
/// table sessions) are anonymised. Retention PERIODS and automated/scheduled
/// erasure are explicitly out of scope (recorded in D-128).
/// </summary>
public sealed record EraseTenantCustomerDataRequest(Guid TenantId, bool ConfirmIrreversible, string? Reason = null);

/// <summary>MVP-19: one erasure audit row, platform-readable.</summary>
public sealed record OrderDataErasureLogDto(Guid Id, Guid TenantId, Guid? ActorUserId,
    int OrdersAnonymised, int TableSessionsAnonymised, string? Reason, DateTime ErasedAtUtc);

/// <summary>What an erasure did: how many orders and table sessions were
/// anonymised, and when. Written to the module's erasure audit log in the
/// same transaction as the anonymisation itself.</summary>
public sealed record OrderDataErasureResultDto(Guid TenantId, int OrdersAnonymised,
    int TableSessionsAnonymised, DateTime ErasedAtUtc);

/// <summary>
/// The platform-plane erasure operation (B-21(a), D-128). Platform scope
/// only: the caller must hold the platform.orders.data_erasure permission
/// (checked in-layer through IOrdersPermissionChecker's platform leg,
/// fail-closed). There is deliberately NO tenant-plane caller — a tenant
/// cannot erase its own order history; the owner asks the platform, the
/// platform executes and the execution is audited.
/// </summary>
public interface IOrderDataErasureService
{
    Task<OrdersResult<OrderDataErasureResultDto>> EraseTenantCustomerDataAsync(
        EraseTenantCustomerDataRequest request, CancellationToken ct = default);

    /// <summary>MVP-19: erasure log read surface (platform only).</summary>
    Task<OrdersResult<IReadOnlyList<OrderDataErasureLogDto>>> ListDataErasureLogAsync(
        Guid? tenantId = null, CancellationToken ct = default)
        => Task.FromResult(OrdersResult<IReadOnlyList<OrderDataErasureLogDto>>.Success(
            Array.Empty<OrderDataErasureLogDto>()));
}

/// <summary>
/// Answers whether a user is a member of a tenant's staff, for rider
/// assignment (D-120, F4). Membership truth is Tenant's
/// <c>ITenantMembershipReader.FindFreshAsync</c>, consumed through the
/// Integration bridge exactly like every other cross-module membership read
/// (TenantScopeMembershipProvider is the precedent) — Orders never touches
/// Tenant's data directly. Fail-closed by contract: unknown tenant, unknown
/// user, cross-tenant user and an unanswerable check all mean false.
/// Membership only — deliberately NOT a role check (the Delivery module's
/// rider assignment consumes the same rule through its own port).
/// </summary>
public interface IOrdersStaffMembershipChecker
{
    Task<bool> IsTenantMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>Q-06 (L5-09): waiter assignment is branch-true — the
    /// user must be tenant staff AND serve this branch (a tenant-scope
    /// role, which serves every branch, or a branch assignment for
    /// exactly this branch). Default falls back to tenant membership
    /// for fakes/partial compositions; the Integration bridge
    /// overrides with the Access assignment truth. Fail-closed.</summary>
    Task<bool> IsBranchStaffAsync(Guid tenantId, Guid branchId, Guid userId, CancellationToken ct = default)
        => IsTenantMemberAsync(tenantId, userId, ct);
}

/// <summary>Audit F-04: permanent tenant deletion purge. Trusted system
/// callers only (Integration TenantDeleted handler); idempotent. Audit
/// logs are retained (forensic basis, no customer PII); everything else
/// tenant-owned in this module is deleted, releasing slug/host names.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
