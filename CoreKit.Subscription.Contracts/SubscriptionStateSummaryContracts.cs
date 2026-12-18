namespace CoreKit.Subscription.Contracts;

/// <summary>The plain subscription states onboarding readiness speaks
/// (OB-02). Stable wire vocabulary — additive only, never rename.</summary>
public static class SubscriptionStates
{
    public const string None = "none";
    public const string PendingPayment = "pending_payment";
    public const string PendingReview = "pending_review";
    public const string Trialing = "trialing";
    public const string Active = "active";
    public const string PastDueGrace = "past_due_grace";
    public const string Expired = "expired";
    public const string Suspended = "suspended";
    public const string Cancelled = "cancelled";
}

/// <summary>
/// One tenant's subscription state in a single read (OB-02), composed
/// inside Subscription so no consumer joins billing rows: the plain
/// <see cref="State"/> (pending-payment and pending-review are distinct —
/// whose move it is differs), whether plan features are entitled right
/// now (the operations-entitled verdict), the effective status (which can
/// differ from the stored status between period end and the lifecycle
/// sweep), and the two billing flags. Flags only — no amounts, invoice
/// numbers or payment references travel in this shape; even so, the
/// composing caller shapes it behind subscription.view (OB-03): members
/// without it see entitled + effective status only.
/// </summary>
public sealed record SubscriptionStateSummaryDto(
    string State,
    bool IsEntitled,
    SubscriptionStatus? EffectiveStatus,
    bool InvoiceOutstanding,
    bool PaymentPendingReview);

/// <summary>
/// Server-side subscription-state read for other modules (OB-02), on the
/// entitlement-reader terms: explicit tenant from server-side association
/// (a validated membership), trusted callers only, a tenant with no
/// subscription episode answers State=none (never an error, never an
/// existence oracle), nothing cached — a payment verified a second ago
/// flips the very next read. Read-only.
/// </summary>
public interface ISubscriptionStateReader
{
    Task<SubscriptionStateSummaryDto> GetStateSummaryAsync(
        Guid tenantId, CancellationToken ct = default);
}
