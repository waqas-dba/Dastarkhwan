namespace CoreKit.Subscription.Contracts;

/// <summary>
/// MVP-05 smallest money-correction slice for manual subscription
/// payments. Platform-admin only, every correction append-only and
/// audited with before/after facts. There is NO online payment, gateway
/// or bank-rail refund anywhere here (D-149): a "refund" records money
/// the operator handed back outside the system (cash/transfer) so the
/// books tell the truth; a "credit" records value the platform grants
/// against a bill without money moving.
/// </summary>
public enum MoneyCorrectionKind
{
    /// <summary>An unpaid invoice was cancelled (voided).</summary>
    VoidInvoice,
    /// <summary>An approved/pending payment was voided; its allocation
    /// to the invoice was reversed.</summary>
    VoidPayment,
    /// <summary>Credit granted against an invoice (settles like a
    /// platform-recorded payment, clearly labelled).</summary>
    Credit,
    /// <summary>Money handed back to the tenant for an approved payment
    /// (recorded here; the actual handover happens outside).</summary>
    Refund,
    /// <summary>Excess from an overpayment, held as tenant credit.</summary>
    OverpaymentCredit,
    /// <summary>The paid period was extended by whole days.</summary>
    ExtendPaidPeriod,
    /// <summary>Overpayment credit balance applied to a later invoice
    /// (PaymentId = the overpaying payment, InvoiceId = the invoice it
    /// settled part/all of). Spends the balance.</summary>
    CreditApplied,
    /// <summary>Overpayment credit balance handed back to the tenant as
    /// part of a refund (excess is refunded before the settled part).
    /// Spends the balance.</summary>
    CreditRefunded,
    /// <summary>Unspent overpayment credit removed because its payment
    /// was voided. Spends the balance.</summary>
    CreditReversed,
    /// <summary>Applied overpayment credit returned to the balance
    /// because the invoice it settled was voided.</summary>
    CreditRestored,
    /// <summary>Applied overpayment credit taken back off a later
    /// invoice because its source payment was voided. Balance-neutral:
    /// the application already spent the balance.</summary>
    CreditClawedBack,
    /// <summary>BILL-06 schema / BILL-07 act (BILL-02 §8.5.4):
    /// stranded commission credit converted to a recorded cash
    /// refund after closure. Distinct from CreditRefunded, which
    /// spends the OVERPAYMENT balance — this kind is excluded
    /// from CreditBalanceKinds and every overpayment leg, and
    /// pairs with commission-credit application rows naming it.
    /// 24 chars: fits the existing Kind varchar(24).</summary>
    CommissionCreditRefunded,
}

/// <summary>One recorded correction. Before/After are plain facts
/// (e.g. "Invoice DK-… Paid 0.00 of 1000.00, status Issued") so an
/// operator can read the audit without decoding ids.</summary>
public sealed record MoneyCorrectionDto(
    Guid Id, Guid TenantId, Guid? InvoiceId, Guid? PaymentId,
    MoneyCorrectionKind Kind, decimal Amount, string Currency, int Days,
    string Reason, string Before, string After,
    Guid? ActorId, DateTime CreatedAtUtc);

/// <summary>Void an unpaid invoice. Reason required (tenant-visible on
/// any payment waiting on it).</summary>
public sealed record VoidInvoiceRequest(string Reason);

/// <summary>Void a payment (pending or approved). Reason required.</summary>
public sealed record VoidPaymentRequest(string Reason);

/// <summary>Grant credit against an open invoice. Amount must be
/// positive and no more than the amount still owed.</summary>
public sealed record GrantCreditRequest(Guid InvoiceId, decimal Amount, string Reason);

/// <summary>Record money handed back for an approved payment. Amount
/// must be positive and no more than the not-yet-refunded part.</summary>
public sealed record RecordRefundRequest(decimal Amount, string Reason);

/// <summary>Extend the current paid period by whole days (1–365).</summary>
public sealed record ExtendPaidPeriodRequest(int AdditionalDays, string Reason);

/// <summary>Platform-admin money corrections on the same scoped
/// SubscriptionService. Every operation requires
/// platform.subscriptions.manage in-layer and writes both a correction
/// row and an audit entry in one transaction.</summary>
public interface ISubscriptionMoneyCorrectionService
{
    Task<SubscriptionResult<MoneyCorrectionDto>> VoidInvoiceAsync(
        Guid tenantId, Guid invoiceId, VoidInvoiceRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<MoneyCorrectionDto>> VoidPaymentAsync(
        Guid paymentId, VoidPaymentRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<MoneyCorrectionDto>> GrantCreditAsync(
        Guid tenantId, GrantCreditRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<MoneyCorrectionDto>> RecordRefundAsync(
        Guid paymentId, RecordRefundRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<MoneyCorrectionDto>> ExtendPaidPeriodAsync(
        Guid tenantId, ExtendPaidPeriodRequest request, CancellationToken ct = default);
    /// <summary>Correction history for one tenant, newest first
    /// (platform admin). Empty page when not permitted.</summary>
    Task<SubscriptionPage<MoneyCorrectionDto>> ListMoneyCorrectionsAsync(
        Guid tenantId, int page, int pageSize, CancellationToken ct = default);
    /// <summary>Payments of one tenant for the platform correction
    /// surface (newest first). Empty page when not permitted.</summary>
    Task<SubscriptionPage<ManualPaymentDto>> ListTenantPaymentsForPlatformAsync(
        Guid tenantId, int page, int pageSize, CancellationToken ct = default);
}
