namespace CoreKit.Store.Contracts;

/// <summary>
/// OB-01 (onboarding readiness): one missing completeness leg as a stable
/// machine code plus the SAME plain-words phrase the activation refusal
/// (store.incomplete) renders. The gate and every readiness read share one
/// evaluation, so the codes can never disagree with the refusal sentence.
/// Codes are additive-only vocabulary: never rename or reuse one.
/// </summary>
public sealed record StoreMissingItem(string Code, string Message);

/// <summary>The stable missing-leg codes (OB-01). Branch legs are evaluated
/// per branch; the store leg once per store.</summary>
public static class StoreMissingCodes
{
    public const string StoreContact = "store.contact";
    public const string BranchAddress = "branch.address";
    public const string BranchPin = "branch.pin";
    public const string BranchContact = "branch.contact";
    public const string BranchHours = "branch.hours";
    public const string BranchChannel = "branch.channel";
    public const string BranchDeliveryCoverage = "branch.delivery_coverage";
    public const string BranchPaymentMethod = "branch.payment_method";
    // OB-07 channel-orderability legs: a configured channel whose own
    // prerequisite is missing would show publicly yet refuse every
    // placement — each leg is named separately so the remedy is plain.
    public const string BranchDineInTables = "branch.dine_in_tables";
    public const string BranchWhatsAppNumber = "branch.whatsapp_number";
    public const string BranchDeliveryPayment = "branch.delivery_payment";
    public const string BranchCounterPayment = "branch.counter_payment";
}

/// <summary>
/// One branch's readiness facts (OB-01): lifecycle, main flag, the exact
/// missing legs the activation gate would name, and the configured channel /
/// payment-method switches (configuration only — entitlement and open-now
/// are the eligibility verdict's legs, never restated here).
/// DeliveryEnabled is the Delivery module's configured switch, read through
/// its system settings reader; delivery coverage appears in Missing only
/// when delivery is enabled (conditional leg).
/// </summary>
public sealed record StoreBranchReadinessDto(
    Guid BranchId, string Name, string Code, bool IsMain, StoreBranchStatus Status,
    IReadOnlyList<StoreMissingItem> Missing,
    bool DineInEnabled, bool TakeawayEnabled, bool WhatsAppOrderingEnabled, bool DeliveryEnabled,
    bool CashAtCounterEnabled, bool CashOnDeliveryEnabled,
    // OB-14, appended: manual pause state at the caller's instant.
    // Deliberately NOT a Missing leg — a paused branch is still set up;
    // pause only stops trading now.
    bool IsPaused = false, DateTime? PausedUntilUtc = null)
{
    /// <summary>True when the activation gate would let this branch open.</summary>
    public bool IsComplete => Missing.Count == 0;
}

/// <summary>
/// The store's readiness facts (OB-01): identity/lifecycle, the store-level
/// missing legs, every branch's readiness (main first), and the MAIN
/// branch's availability + per-channel eligibility verdicts at the instant
/// the caller named — the same verdicts order surfaces compose, so
/// trading-now can be derived without re-implementing hours/entitlement
/// logic. MainBranchAvailability is null when there is no main branch;
/// MainBranchChannels is empty then. HasLogo feeds the optional-profile
/// warning only; it never blocks anything.
/// </summary>
public sealed record StoreReadinessDto(
    Guid StoreId, Guid TenantId, string Slug, StoreStatus Status, bool IsPublic, bool HasLogo,
    IReadOnlyList<StoreMissingItem> Missing,
    IReadOnlyList<StoreBranchReadinessDto> Branches,
    Guid? MainBranchId,
    BranchAvailabilityDto? MainBranchAvailability,
    IReadOnlyList<BranchChannelEligibilityDto> MainBranchChannels);

/// <summary>
/// Server-side readiness read for other modules (OB-01), on the resolver
/// terms: explicit tenant, trusted server callers only (the tenant id must
/// come from server-side association — a validated membership — never raw
/// request data), a tenant with no store answers null (foreign and missing
/// are indistinguishable), nothing cached, nothing written. Permission
/// shaping is the composing caller's job: this read returns the tenant's
/// whole store picture, so a caller serving a branch-scoped user must
/// filter Branches to that user's authorized branches before projecting.
/// </summary>
public interface IStoreReadinessReader
{
    Task<StoreReadinessDto?> GetReadinessAsync(
        Guid tenantId, DateTime utcInstant, CancellationToken ct = default);
}
