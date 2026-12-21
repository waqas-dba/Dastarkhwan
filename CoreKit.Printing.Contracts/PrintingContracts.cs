namespace CoreKit.Printing.Contracts;

/// <summary>
/// Printing module contracts (D-173): branch print policy and the
/// customer-receipt / kitchen-ticket print document contracts. This
/// project references nothing; every fact Printing needs from Store or
/// Orders arrives through the ports below, implemented in Integration
/// over those modules' own contracts. Browser printing only — no
/// print-event record, no silent printing, no new permission or
/// entitlement (the D-172 rules, now owned by this module).
/// </summary>
public static class PrintingPermissionNames
{
    /// <summary>Settings read leg: the store viewer.</summary>
    public const string StoreView = "store.view";
    /// <summary>Settings read + receipt document: the cashier.</summary>
    public const string OrdersView = "orders.view";
    /// <summary>Settings read + kitchen document: the kitchen.</summary>
    public const string KitchenView = "kitchen.view";
    /// <summary>Settings write: tenant store manager.</summary>
    public const string StoreManage = "store.manage";
    /// <summary>Settings write: own-branch manager (MVP-18).</summary>
    public const string BranchManage = "branches.manage";
}

/// <summary>
/// One branch's print policy: whether the customer receipt and the
/// kitchen ticket may be printed for this branch, whether the store
/// logo shows on the receipt, and the optional footer line (≤120
/// characters; null = the built-in thank-you line). No stored row =
/// the defaults (all on, no footer), so an existing branch wakes up
/// printing exactly as before. Paper width is a per-device fact and
/// never lives here.
/// </summary>
public sealed record BranchPrintSettingsDto(Guid BranchId,
    bool ReceiptPrintingEnabled, bool KitchenPrintingEnabled,
    bool ShowLogoOnReceipt, string? ReceiptFooterText);

/// <summary>Full replace of a branch's print policy. A null or blank
/// footer CLEARS the saved footer back to the built-in line.</summary>
public sealed record UpdateBranchPrintSettingsRequest(bool ReceiptPrintingEnabled,
    bool KitchenPrintingEnabled, bool ShowLogoOnReceipt,
    string? ReceiptFooterText = null);

/// <summary>One field-level validation failure (the Delivery OB-09
/// shape): Field is the JSON name of the caller's own input field.</summary>
public sealed record PrintingFieldError(string Field, string Message);

public sealed record PrintingFailure(string Code, string Message, int HttpStatus,
    IReadOnlyList<PrintingFieldError>? FieldErrors = null);

public sealed class PrintingResult<T>
{
    private PrintingResult(T? value, PrintingFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public PrintingFailure? Failure { get; }
    public static PrintingResult<T> Success(T value) => new(value, null);
    public static PrintingResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new PrintingFailure(code, message, httpStatus));
    public static PrintingResult<T> Fail(string code, string message, int httpStatus,
        IReadOnlyList<PrintingFieldError> fieldErrors)
        => new(default, new PrintingFailure(code, message, httpStatus, fieldErrors));
}

// ---------------------------------------------------------------------------
// Print documents. The two shapes are split on purpose so omission is
// structural, not render-level: the kitchen document has no field for
// phone, address or any money; the customer document has no field for
// prep notes or the discount reason. Everything is the order-time
// snapshot; branch policy gates the print ACTION in the UI, never the
// document read (a disabled branch must not strand staff who need the
// document to decide a reprint).
// ---------------------------------------------------------------------------

/// <summary>One modifier on a printed customer line: name and price
/// delta as sold.</summary>
public sealed record ReceiptPrintModifierDto(string Name, decimal PriceDelta);

/// <summary>One deal component on a printed line: name and quantity
/// per deal as sold.</summary>
public sealed record PrintDealComponentDto(string Name, int Quantity);

/// <summary>One customer-receipt line: money, never prep notes.</summary>
public sealed record ReceiptPrintItemDto(string ProductName, string? VariantName,
    int Quantity, decimal UnitPrice, decimal LineTotal, string? Notes,
    IReadOnlyList<ReceiptPrintModifierDto> Modifiers,
    bool IsDeal, IReadOnlyList<PrintDealComponentDto> DealComponents,
    decimal? OriginalUnitPrice = null, decimal? SavingsAmount = null);

/// <summary>
/// The customer receipt print document: snapshot identity and money
/// only, plus the branch print policy the paper honours (logo/footer/
/// enabled flags). OrderType/OrderStatus/PaymentStatus/PaymentIntent
/// travel as their stored names so Printing takes no Orders.Contracts
/// reference. No discount reason, no prep notes, no internal line ids.
/// </summary>
public sealed record ReceiptPrintDocumentDto(Guid OrderId, Guid BranchId,
    string OrderNumber, string? StoreName, string BranchName,
    string? StoreLogoUrl, string? StorePhone, string? BranchPhone,
    string? BranchAddress, string? BranchTimezone,
    string OrderType, string OrderStatus, string PaymentStatus,
    string? PaymentIntent, string? TableName, string? SectionName,
    string CustomerName, string CustomerPhone, string? DeliveryAddress,
    string? DeliveryInstructions, string? Notes,
    IReadOnlyList<ReceiptPrintItemDto> Items,
    decimal Subtotal, decimal DiscountAmount,
    decimal TaxRatePercent, decimal TaxAmount,
    decimal ServiceChargeRatePercent, decimal ServiceChargeAmount,
    decimal DeliveryCharge, decimal Total, string Currency,
    decimal AmountPaid, decimal AmountRefunded, decimal OutstandingAmount,
    DateTime CreatedAtUtc, BranchPrintSettingsDto Settings);

/// <summary>One modifier on a kitchen line: name only, never money.</summary>
public sealed record KitchenPrintModifierDto(string Name);

/// <summary>One kitchen-ticket line: prep notes, never money.</summary>
public sealed record KitchenPrintItemDto(string ProductName, string? VariantName,
    int Quantity, string? Notes, string? PrepNotes,
    IReadOnlyList<KitchenPrintModifierDto> Modifiers,
    bool IsDeal, IReadOnlyList<PrintDealComponentDto> DealComponents);

/// <summary>
/// The kitchen ticket print document: what to cook, for which order
/// and table. Customer name stays (needed to call pickup orders);
/// phone, address, delivery instructions and every money figure are
/// structurally absent.
/// </summary>
public sealed record KitchenPrintDocumentDto(Guid OrderId, Guid BranchId,
    string OrderNumber, string BranchName, string? BranchTimezone,
    string OrderType, string? TableName, string? SectionName,
    string CustomerName, string? Notes,
    IReadOnlyList<KitchenPrintItemDto> Items,
    DateTime CreatedAtUtc, bool KitchenPrintingEnabled);

// ---------------------------------------------------------------------------
// Ports (implemented in Integration over Store/Orders contracts;
// Printing references neither module's contracts)
// ---------------------------------------------------------------------------

/// <summary>Branch facts Printing needs from Store: existence inside
/// the tenant, the display name, and the Closed-freeze verdicts
/// (store or branch Closed). Null = branch not in this tenant
/// (foreign ≡ missing).</summary>
public sealed record PrintingBranchFactsDto(Guid BranchId, string Name,
    bool IsStoreClosed, bool IsBranchClosed);

/// <summary>The branch's current display identity for paper (logo,
/// store/branch phone copies, formatted address, timezone) — Store's
/// fact, composed through its receipt-identity resolver. Every field
/// nullable: absent prints as absent, never invented.</summary>
public sealed record PrintingBranchIdentityDto(string? StoreLogoUrl,
    string? StorePhone, string? BranchPhone, string? BranchAddress,
    string? BranchTimezone);

public interface IPrintingBranchPort
{
    Task<PrintingBranchFactsDto?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);
    Task<PrintingBranchIdentityDto?> GetBranchIdentityAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);
}

/// <summary>One order line as sold, trusted-internal shape: carries
/// BOTH money and prep notes because the two documents are split from
/// it inside Printing (the split is where omission becomes
/// structural). Never serialized to a client.</summary>
public sealed record PrintingOrderItemDto(string ProductName, string? VariantName,
    int Quantity, decimal UnitPrice, decimal LineTotal, string? Notes,
    string? PrepNotes,
    IReadOnlyList<ReceiptPrintModifierDto> Modifiers,
    bool IsDeal, IReadOnlyList<PrintDealComponentDto> DealComponents,
    decimal? OriginalUnitPrice = null, decimal? SavingsAmount = null);

/// <summary>The order snapshot Printing composes documents from.
/// Trusted server callers only, explicit tenant; the discount reason
/// is deliberately not carried at all. Names are snapshot-first
/// (as sold), so a reprint after a rename matches the original.</summary>
public sealed record PrintingOrderSnapshotDto(Guid OrderId, Guid TenantId, Guid BranchId,
    string OrderNumber, string? StoreName, string BranchName,
    string OrderType, string OrderStatus, string PaymentStatus,
    string? PaymentIntent, string? TableName, string? SectionName,
    string CustomerName, string CustomerPhone, string? DeliveryAddress,
    string? DeliveryInstructions, string? Notes,
    IReadOnlyList<PrintingOrderItemDto> Items,
    decimal Subtotal, decimal DiscountAmount,
    decimal TaxRatePercent, decimal TaxAmount,
    decimal ServiceChargeRatePercent, decimal ServiceChargeAmount,
    decimal DeliveryCharge, decimal Total, string Currency,
    decimal AmountPaid, decimal AmountRefunded, decimal OutstandingAmount,
    DateTime CreatedAtUtc);

public interface IPrintingOrderPort
{
    /// <summary>Null = order not in this tenant (foreign ≡ missing).
    /// No permission leg here: Printing enforces permission +
    /// own-branch before mapping, which is what lets a kitchen.view-
    /// only holder read the kitchen document.</summary>
    Task<PrintingOrderSnapshotDto?> GetOrderSnapshotAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
}

/// <summary>Permission re-check port (Access authority via Integration).</summary>
public interface IPrintingPermissionChecker
{
    Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default);
    Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default);
}

/// <summary>Tenant-active (T-3) port, fail-closed.</summary>
public interface IPrintingTenantStatusChecker
{
    Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default);
}

// ---------------------------------------------------------------------------
// Service
// ---------------------------------------------------------------------------

public interface IPrintingService
{
    /// <summary>Branch print policy read (store.view | orders.view |
    /// kitchen.view, own-branch). NOT feature-flag gated: the read
    /// stays available while printing is turned off.</summary>
    Task<PrintingResult<BranchPrintSettingsDto>> GetSettingsAsync(Guid branchId, CancellationToken ct = default);

    /// <summary>Branch print policy replace (fresh store.manage |
    /// branches.manage own-branch; Closed freeze; no-change succeeds
    /// without a save or audit row). Also requires the
    /// printing.enabled feature flag for the caller's tenant:
    /// flag off answers 403 printing.feature_disabled after the
    /// permission/branch legs.</summary>
    Task<PrintingResult<BranchPrintSettingsDto>> UpdateSettingsAsync(
        Guid branchId, UpdateBranchPrintSettingsRequest request, CancellationToken ct = default);

    /// <summary>Customer receipt document (orders.view, own-branch).
    /// Branch policy gates the print action, not this read; the
    /// printing.enabled feature flag DOES gate generating the
    /// document (403 printing.feature_disabled when off).</summary>
    Task<PrintingResult<ReceiptPrintDocumentDto>> GetReceiptDocumentAsync(Guid orderId, CancellationToken ct = default);

    /// <summary>Kitchen ticket document (kitchen.view | orders.view,
    /// own-branch — a kitchen-only holder works). Gated by the
    /// printing.enabled feature flag like the receipt document.</summary>
    Task<PrintingResult<KitchenPrintDocumentDto>> GetKitchenDocumentAsync(Guid orderId, CancellationToken ct = default);
}

/// <summary>Permanent tenant deletion purge. Trusted system callers
/// only; idempotent. Audit logs are retained (forensic basis, no
/// customer PII); the settings rows are deleted.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
