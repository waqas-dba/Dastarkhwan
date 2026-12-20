using CoreKit.Orders.Contracts;

namespace CoreKit.Orders.Domain;

/// <summary>
/// One customer order (design §9): the central model for every channel (PR §4).
/// StoreId/BranchId are plain values (Store-owned; no cross-schema FK), resolved
/// and validated through Store's contracts at placement. Prices and names on the
/// child rows are SNAPSHOTS taken at placement (D-006): later catalog changes
/// never rewrite this order. DeliveryCharge is the branch's flat delivery fee,
/// read through Store's IBranchOrderingSettingsReader at placement (D-118) —
/// never client-supplied.
/// </summary>
public sealed class Order
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Guid BranchId { get; set; }
    /// <summary>Human, staff-speakable number: DK-{branchCode}-{yyyyMMdd}-{seq:D4},
    /// allocated per branch per day from ORD_OrderCounters under an advisory lock
    /// (design §14 — a conscious deviation from Subscription's GUID-suffix invoice
    /// numbers). UNIQUE (TenantId, OrderNumber) is the backstop.</summary>
    public string OrderNumber { get; set; } = null!;
    public OrderChannel Channel { get; set; }
    public OrderType OrderType { get; set; }
    public OrderStatus OrderStatus { get; set; } = OrderStatus.PendingConfirmation;
    public PaymentStatus PaymentStatus { get; set; } = PaymentStatus.Unpaid;
    /// <summary>Pickup fulfilment only. A Delivery order's fulfilment is
    /// its CoreKit.Delivery job status (composed into DTOs); this column
    /// stays AwaitingPickup for delivery orders and is never read for them.</summary>
    public FulfillmentStatus FulfillmentStatus { get; set; }
    public string CustomerName { get; set; } = null!;
    /// <summary>Stored normalized to E.164 (+92…) by the same rule Identity's
    /// MobileValidator applies (D-044); the public status lookup matches on it.</summary>
    public string CustomerPhone { get; set; } = null!;
    /// <summary>Delivery only; null for Takeaway/WalkIn.</summary>
    public string? DeliveryAddress { get; set; }
    public string? DeliveryInstructions { get; set; }
    public string? Notes { get; set; }
    /// <summary>The validator's total for the lines — the ONLY price source.</summary>
    public decimal Subtotal { get; set; }
    public decimal DeliveryCharge { get; set; }
    // Money snapshots (D-118, F1): all set once at placement and never
    // rewritten — later fee/tax settings changes never touch a placed order.
    /// <summary>How the order's discount was expressed (None when none).</summary>
    public OrderDiscountType DiscountType { get; set; } = OrderDiscountType.None;
    /// <summary>The discount as entered: the percentage (10.00 = 10%) or the
    /// fixed money amount, per <see cref="DiscountType"/>.</summary>
    public decimal DiscountValue { get; set; }
    /// <summary>The computed money taken off the subtotal.</summary>
    public decimal DiscountAmount { get; set; }
    /// <summary>Why the discount was given; required when a discount applies.</summary>
    public string? DiscountReason { get; set; }
    /// <summary>Snapshot of the store's tax rate (percent) at placement.</summary>
    public decimal TaxRatePercent { get; set; }
    /// <summary>Snapshot of the store's discount-approval threshold
    /// (percent) in effect at placement (D-124, B-03); null when the store
    /// had no approval tier configured. Frozen like every money snapshot —
    /// a later threshold change never rewrites a placed order.</summary>
    public decimal? DiscountApprovalThresholdPercent { get; set; }
    /// <summary>Whether the discounts.approve tier was exercised for this
    /// order (D-124, B-03): its discount's effective percentage of the
    /// subtotal exceeded the snapshotted threshold and the caller held
    /// discounts.approve. False for undiscounted orders and for discounts
    /// at or below the threshold.</summary>
    public bool DiscountApprovalExercised { get; set; }
    /// <summary>The tax computed on the discounted base (subtotal − discount).</summary>
    public decimal TaxAmount { get; set; }
    /// <summary>Snapshot of the store's service-charge rate (percent) at placement (D-133, A-05).</summary>
    public decimal ServiceChargeRatePercent { get; set; }
    /// <summary>The service charge computed on the discounted base (subtotal − discount); not itself taxed (D-133, A-05).</summary>
    public decimal ServiceChargeAmount { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "PKR";
    /// <summary>Sum of recorded payments; moves only through the payment path.</summary>
    public decimal AmountPaid { get; set; }
    /// <summary>Sum of recorded refunds (D-115, N-04); moves only through the
    /// refund path. Collected-but-unrefunded money on an order is
    /// AmountPaid − AmountRefunded; a cancel/reject transition is refused
    /// while that figure is positive.</summary>
    public decimal AmountRefunded { get; set; }
    // Delivery completion (D-120, F4): the placement geo snapshots and the
    // rider assignment. Coordinates/distance are frozen at placement (the
    // audit evidence for the service-area decision); the assignment is the
    // one mutable group here — re-assignable while the order is
    // non-terminal, with the assigning actor recorded alongside the stamp
    // (the module's audit discipline: who + when on every staff action).
    /// <summary>The customer's delivery latitude as supplied at placement
    /// (Delivery orders only; null when none was supplied).</summary>
    public decimal? DeliveryLatitude { get; set; }
    /// <summary>See <see cref="DeliveryLatitude"/>.</summary>
    public decimal? DeliveryLongitude { get; set; }
    /// <summary>The branch→customer great-circle distance computed at
    /// placement (km), when both the customer coordinates and the branch
    /// marker were present.</summary>
    public decimal? DeliveryDistanceKm { get; set; }
    /// <summary>Delivery zone snapshot at placement: the matched zone's id
    /// as a plain historical value — deliberately NO foreign key to the
    /// live zone (the CustomerId/TableSessionId precedent), so editing or
    /// deleting the zone never changes or blocks order history. Null when
    /// no zone matched (legacy address-only / pre-zones orders). The fee
    /// snapshot is DeliveryCharge; coordinates are above.</summary>
    public Guid? DeliveryZoneId { get; set; }
    /// <summary>Matched zone name as it was at placement.</summary>
    public string? DeliveryZoneName { get; set; }
    // Dine-in link (D-121, F5): set once at placement for DineIn orders and
    // null for every other type. Plain values — the session is Orders' own
    // row (same schema, deliberately no FK: the session row and its orders
    // are written by different operations, and the (TenantId, TableSessionId)
    // index is the access path); the table is Store's furniture, referenced
    // by value like StoreId/BranchId.
    /// <summary>The table session this dine-in order belongs to.</summary>
    public Guid? TableSessionId { get; set; }
    /// <summary>The table this dine-in order was placed for.</summary>
    public Guid? TableId { get; set; }
    /// <summary>Table name AS SOLD (2026-12-16), frozen at placement
    /// on both the QR and staff paths — renaming, deactivating or
    /// reusing the table name never rewrites order history. Null on
    /// non-dine-in and pre-snapshot orders (DTOs fall back to the
    /// live name for those).</summary>
    /// <summary>Branch display name AS SOLD (Q-03/L12-11), frozen at
    /// placement — renaming the branch never rewrites old receipts.
    /// Null on pre-snapshot orders (projections fall back to the live
    /// name for those, plainly).</summary>
    public string? BranchNameSnapshot { get; set; }
    /// <summary>Store display name as sold, beside BranchNameSnapshot.</summary>
    public string? StoreNameSnapshot { get; set; }
    public string? TableNameSnapshot { get; set; }
    /// <summary>Section name as sold, beside TableNameSnapshot.</summary>
    public string? SectionNameSnapshot { get; set; }
    /// <summary>Dine-in verification outcome at QR placement
    /// (not_required | verified | uncertain | denied | unavailable).
    /// Null on non-dine-in orders. NO raw guest coordinates or
    /// distance are ever stored.</summary>
    public string? DineInVerificationOutcome { get; set; }
    /// <summary>The branch policy in effect at placement
    /// (qr_only | check | strict); null for staff-placed dine-in
    /// orders (staff presence is the verification) and non-dine-in.</summary>
    public string? DineInVerificationPolicy { get; set; }
    /// <summary>The fix's accuracy radius, rounded to whole metres,
    /// when a usable fix was evaluated.</summary>
    public int? DineInAccuracyMeters { get; set; }
    /// <summary>When the fix verified inside the area; null unless
    /// the outcome is verified.</summary>
    public DateTime? DineInVerifiedAtUtc { get; set; }
    /// <summary>The customer's stated payment intent, snapshotted at
    /// placement (D-125, B-07): validated against the branch's
    /// payment-method settings before the insert and never rewritten.
    /// Null = the placement stated no intent. INFORMATIONAL ONLY — it
    /// never moves PaymentStatus; collection is still recorded staff-side
    /// through the payment path.</summary>
    public OrderPaymentIntent? PaymentIntent { get; set; }
    /// <summary>Soft duplicate flag (D-126, B-15, detection-lite): true when
    /// an identical (branch, phone, line-set) order was placed inside the
    /// 10-minute window before this one. FLAG ONLY — placement is never
    /// refused for it (PRD §6: flag for review, not auto-fraud).</summary>
    public bool IsPossibleDuplicate { get; set; }
    /// <summary>The SHA-256 hex digest of the duplicate-detection canonical
    /// string (branch + normalized phone + sorted line set) — the same
    /// hashing discipline as IdempotencyFingerprint, over the narrower
    /// duplicate inputs. Null on orders placed before the field existed.</summary>
    public string? DuplicateLineHash { get; set; }
    /// <summary>MVP-04 suspicious-order reasons frozen at placement:
    /// comma-joined SuspiciousOrderReasons codes (duplicate /
    /// excessive_quantity / excessive_total), null when nothing looked
    /// unusual. FLAG ONLY — placement is never refused, held or
    /// auto-cancelled for these; staff record a check outcome instead
    /// (OrderSuspiciousReview) and the order follows the normal path.</summary>
    public string? SuspiciousReasons { get; set; }
    /// <summary>The earlier live order a duplicate flag matched (plain
    /// value, no FK — history must survive either order's lifecycle).</summary>
    public Guid? SuspiciousMatchedOrderId { get; set; }
    /// <summary>Matched order's number as placed, for staff display.</summary>
    public string? SuspiciousMatchedOrderNumber { get; set; }
    /// <summary>The customer record this order belongs to (A-01, D-131):
    /// a plain value, deliberately NO FK (the D-121 TableSessionId
    /// precedent) — the link is written inside the placement transaction
    /// by the customer upsert, and the (TenantId, CustomerId) index is
    /// the access path for the customer's order history. Null on orders
    /// the migration backfill could not link (matched defensively by
    /// phone on the history read).</summary>
    public Guid? CustomerId { get; set; }
    /// <summary>S-01 (L4-01): SHA-256 hex digest (64 lowercase chars) of
    /// the per-order public access token — the unguessable credential for
    /// the public status/receipt/cancel/WhatsApp-link surfaces. The
    /// plaintext (256-bit CSPRNG, base64url) is returned ONCE in the
    /// public placement response and never stored, logged or projected
    /// into a staff DTO. Null on orders placed before S-01 and on
    /// staff-placed orders (no public credential was issued): those fail
    /// closed on the public plane — order number + phone alone is never
    /// sufficient again. Rotated only by an exact idempotent replay of
    /// the public placement (same key + same fingerprint), which returns
    /// the fresh plaintext and invalidates the previous one.</summary>
    public string? PublicAccessTokenHash { get; set; }
    /// <summary>Immutable proof of the Ordering Terms accepted at public
    /// placement. Null as a set for staff orders and orders placed before
    /// terms were published. No cross-module FK by design.</summary>
    public Guid? AcceptedOrderingTermsVersionId { get; set; }
    public int? AcceptedOrderingTermsVersion { get; set; }
    public string? AcceptedOrderingTermsContentSha256 { get; set; }
    public string? AcceptedOrderingTermsContent { get; set; }
    public DateTime? AcceptedOrderingTermsAtUtc { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public string IdempotencyKey { get; set; } = null!;
    /// <summary>
    /// The SHA-256 hex digest (64 lowercase chars) of the canonical fingerprint
    /// string of the creation request's details, stored so an idempotent replay
    /// can be told apart from a key REUSE with different details (the
    /// Subscription precedent compares details; Orders stores the comparison,
    /// §14). Only the digest is stored (ORD-17 F-1) — the canonical string
    /// itself exceeds the column. Never projected into any DTO. S-05
    /// (L5-05): the dine-in guest fix/status are excluded from the
    /// canonical string, so this digest cannot be brute-forced back to
    /// precise coordinates.
    /// </summary>
    public string IdempotencyFingerprint { get; set; } = null!;
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public ICollection<OrderItem> Items { get; set; } = new List<OrderItem>();
    public ICollection<OrderStatusHistory> History { get; set; } = new List<OrderStatusHistory>();
    public ICollection<OrderPayment> Payments { get; set; } = new List<OrderPayment>();
}

/// <summary>One order line with its placement-time snapshot (design §9).</summary>
public sealed class OrderItem
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public Guid MenuItemId { get; set; }
    public Guid? VariantId { get; set; }
    public string ProductName { get; set; } = null!;
    public string? VariantName { get; set; }
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal LineTotal { get; set; }
    /// <summary>Q-03 (L12-05): undiscounted unit price AS SOLD (leg +
    /// modifier deltas, the twin of UnitPrice). Null on pre-snapshot
    /// orders / payload-less validation — receipts then show no
    /// struck-through price rather than recomputing from live catalog.</summary>
    public decimal? OriginalUnitPrice { get; set; }
    /// <summary>Product discount type as frozen at placement (null =
    /// none/unknown); value is percent or fixed amount as entered.</summary>
    public ProductDiscountType? DiscountType { get; set; }
    public decimal? DiscountValue { get; set; }
    /// <summary>Deal saving per unit AS SOLD (components separately
    /// minus the discounted deal leg); null when unknown/not positive
    /// or not a deal — never recomputed after placement.</summary>
    public decimal? SavingsAmount { get; set; }
    public string? Notes { get; set; }
    /// <summary>The product's prep notes AS SOLD (B-24, D-128): the
    /// product-level default frozen from the published snapshot at placement,
    /// merged onto the line alongside the customer's own line note. Kitchen /
    /// staff-visible only — the public receipt projection never carries it.</summary>
    public string? PrepNotes { get; set; }
    public Order Order { get; set; } = null!;
    public ICollection<OrderItemModifier> Modifiers { get; set; } = new List<OrderItemModifier>();
    /// <summary>Deal composition AS SOLD (2026-12-15): empty for a
    /// standard line; a deal line carries its frozen components so the
    /// kitchen knows what to make. Presence of rows IS the deal marker
    /// on the line (a validated deal always carries at least 2 items).</summary>
    public ICollection<OrderItemDealComponent> DealComponents { get; set; } = new List<OrderItemDealComponent>();
}

/// <summary>One component of a deal line, snapshotted as sold (name +
/// quantity per deal; the line quantity multiplies it in the kitchen).</summary>
public sealed class OrderItemDealComponent
{
    public Guid Id { get; set; }
    public Guid OrderItemId { get; set; }
    public string ComponentName { get; set; } = null!;
    public int Quantity { get; set; }
    public int DisplayOrder { get; set; }
    public OrderItem OrderItem { get; set; } = null!;
}

/// <summary>One chosen modifier on a line, snapshotted as sold.</summary>
public sealed class OrderItemModifier
{
    public Guid Id { get; set; }
    public Guid OrderItemId { get; set; }
    public Guid ModifierId { get; set; }
    public string ModifierName { get; set; } = null!;
    public decimal PriceDelta { get; set; }
    public OrderItem OrderItem { get; set; } = null!;
}

/// <summary>Append-only audit of every status transition (design §8) and —
/// since D-124 (B-05) — every fulfillment advance: written in the same
/// transaction as the move; never updated or deleted. One stream, two
/// kinds (see <see cref="Kind"/>): staff read a single interleaved
/// timeline on the order detail.</summary>
public sealed class OrderStatusHistory
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    /// <summary>Which stream this entry belongs to (D-124, B-05). Status
    /// for every pre-B-05 row and every lifecycle transition; Fulfillment
    /// for rows written by AdvanceFulfillmentAsync.</summary>
    public OrderHistoryKind Kind { get; set; } = OrderHistoryKind.Status;
    /// <summary>Null only on the creation entry (there is no prior status).
    /// On a Fulfillment entry this carries the order's (unchanged) status
    /// at the move — fulfillment advances only from Ready.</summary>
    public OrderStatus? FromStatus { get; set; }
    public OrderStatus ToStatus { get; set; }
    /// <summary>The fulfillment state before the move (D-124, B-05);
    /// Fulfillment entries only — null on Status entries.</summary>
    public FulfillmentStatus? FromFulfillmentStatus { get; set; }
    /// <summary>The fulfillment state after the move (D-124, B-05);
    /// Fulfillment entries only — null on Status entries.</summary>
    public FulfillmentStatus? ToFulfillmentStatus { get; set; }
    public Guid? ActorUserId { get; set; }
    public OrderActorKind ActorKind { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Order Order { get; set; } = null!;
}

/// <summary>Append-only record of one collected customer payment (design §9).
/// UNIQUE (OrderId, IdempotencyKey) carries the §14 payment idempotency.</summary>
public sealed class OrderPayment
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public OrderPaymentMethod Method { get; set; }
    public decimal Amount { get; set; }
    public PaymentStatus Status { get; set; }
    public Guid? RecordedByUserId { get; set; }
    public string? Reference { get; set; }
    public string IdempotencyKey { get; set; } = null!;
    // P1 payload binding: SHA-256 of the canonical payment payload
    // (tenant, order, kind, amount, method, reference). Null on rows
    // recorded before the binding shipped (legacy field compare).
    public string? IdempotencyFingerprint { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Order Order { get; set; } = null!;
}

/// <summary>
/// The per-branch per-day order-number sequence (design §9/§14): one row per
/// (TenantId, BranchId, BusinessDate), incremented inside the creation
/// transaction under pg_advisory_xact_lock so concurrent placements can never
/// draw the same sequence value.
/// </summary>
public sealed class OrderCounter
{
    public Guid TenantId { get; set; }
    public Guid BranchId { get; set; }
    public DateOnly BusinessDate { get; set; }
    public int LastSequence { get; set; }
}
