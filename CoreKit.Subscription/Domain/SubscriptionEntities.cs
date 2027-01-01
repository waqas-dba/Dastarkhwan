using CoreKit.Subscription.Contracts;

namespace CoreKit.Subscription.Domain;

public sealed class SubscriptionPlan
{
    public Guid Id { get; set; }
    public string Code { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string? Description { get; set; }
    public PlanVisibility Visibility { get; set; }
    public PlanStatus Status { get; set; }
    public int DisplayOrder { get; set; }
    public bool Recommended { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public ICollection<SubscriptionPlanVersion> Versions { get; set; } = new List<SubscriptionPlanVersion>();
}

public sealed class SubscriptionPlanVersion
{
    public Guid Id { get; set; }
    public Guid PlanId { get; set; }
    public SubscriptionPlan Plan { get; set; } = null!;
    public int VersionNumber { get; set; }
    public string Name { get; set; } = null!;
    public string? Description { get; set; }
    public decimal MonthlyPrice { get; set; }
    public decimal AnnualPrice { get; set; }
    public string Currency { get; set; } = "PKR";
    public int TrialDays { get; set; }
    public int GracePeriodDays { get; set; }
    // BILL-03 (D-174): the plan leg of commission rate resolution —
    // the ONLY plan-rate representation. Null = plan sets no rate
    // (inherit platform); 0 = explicit free-commission plan. Percent
    // 0-100, numeric(9,4). Frozen with the version at publish by the
    // published-version immutability guard; existing shops move to a
    // new rate only at renewal re-snapshot (version pinning).
    public decimal? CommissionRatePercent { get; set; }
    public PlanStatus Status { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? EffectiveAtUtc { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    public Guid? PublishedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<PlanEntitlement> Entitlements { get; set; } = new List<PlanEntitlement>();
}

public sealed class SubscriptionFeature
{
    public string Key { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string? Description { get; set; }
    public EntitlementType Type { get; set; }
    public string? Unit { get; set; }
    public bool PubliclyDisplayed { get; set; }
    public bool UnlimitedAllowed { get; set; }
    public bool Active { get; set; }
    // B2: a mandatory feature must be included (Boolean on; Numeric limit
    // above 0 or unlimited — 0 grants nothing) in every plan version that
    // gets published or assigned.
    public bool Mandatory { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class PlanEntitlement
{
    public Guid PlanVersionId { get; set; }
    public SubscriptionPlanVersion PlanVersion { get; set; } = null!;
    public string FeatureKey { get; set; } = null!;
    public SubscriptionFeature Feature { get; set; } = null!;
    public bool? BooleanValue { get; set; }
    public decimal? NumericValue { get; set; }
    public bool Unlimited { get; set; }
}

public sealed class TenantSubscription
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid PlanId { get; set; }
    public Guid PlanVersionId { get; set; }
    public SubscriptionPlanVersion PlanVersion { get; set; } = null!;
    public SubscriptionStatus Status { get; set; }
    public BillingCycle BillingCycle { get; set; }
    public decimal AgreedPrice { get; set; }
    public string Currency { get; set; } = "PKR";
    public string PlanNameSnapshot { get; set; } = null!;
    public int PlanVersionNumber { get; set; }
    public int GracePeriodDays { get; set; }
    // Accumulated platform-granted grace extension days (D-041). The platform owner adds
    // days to one tenant's subscription — per-store under the one-tenant-one-store model —
    // when the business needs more time; the total is added to GracePeriodDays wherever the
    // lifecycle computes GraceEndsAtUtc on entering PastDue, and shifts an already-running
    // GraceEndsAtUtc when the extension is granted mid-grace. Granted to an Expired
    // subscription, the extension revives it into PastDue with a fresh grace window of the
    // granted days starting at the grant moment. It never decreases and is not a plan term:
    // a plan change re-snapshots GracePeriodDays from the new version but leaves this
    // accumulated extension untouched.
    public int GraceExtensionDays { get; set; }
    public string? TermsReason { get; set; }
    public DateTime StartsAtUtc { get; set; }
    public DateTime CurrentPeriodStartsAtUtc { get; set; }
    public DateTime? CurrentPeriodEndsAtUtc { get; set; }
    public DateTime? TrialEndsAtUtc { get; set; }
    // Durable record that this subscription started with a trial. Unlike TrialEndsAtUtc —
    // a current-state field cleared when the trial converts or the period rolls over — this
    // marker is never cleared, so "has this tenant ever trialled" survives conversion (F-01).
    public DateTime? TrialStartedAtUtc { get; set; }
    // CT fix cycle 1 (P1-3): durable trial-end / conversion instant.
    // Mirrors the scheduled TrialEndsAtUtc while the trial runs
    // (extension moves both), then freezes at conversion/rollover
    // (earlier of scheduled end and the converting period start /
    // settlement instant) and is NEVER cleared or moved by later
    // renewals. Commission trial snapshots derive from this, so a
    // late-processed order completed after the trial but before a
    // renewal is not mislabelled trial by the moved period start.
    public DateTime? TrialEndedAtUtc { get; set; }
    public DateTime? GraceEndsAtUtc { get; set; }
    public DateTime? CancelAtUtc { get; set; }
    public DateTime? CancelledAtUtc { get; set; }
    public string? CancellationReason { get; set; }
    public Guid? PendingPlanVersionId { get; set; }
    // "Upgrade" (prorated-difference invoice issued at request,
    // current plan keeps working, entitlements switch only on
    // verified payment or admin acceptance when nothing is due;
    // unpaid at renewal it expires) or "Downgrade" (scheduled at
    // renewal, current entitlements until then). Null on rows
    // scheduled before the kind was recorded — those keep the
    // scheduled-at-renewal behaviour they were created under.
    public string? PendingChangeKind { get; set; }
    public BillingCycle? PendingBillingCycle { get; set; }
    public DateTime? PendingChangeAtUtc { get; set; }
    // When the pending change was requested. An invoice issued before this moment was priced
    // from the old plan, so settling it must not apply the change (F-03); the change applies
    // from the next invoice issued at or after the request.
    public DateTime? PendingChangeRequestedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<SubscriptionOverride> Overrides { get; set; } = new List<SubscriptionOverride>();
}

public sealed class SubscriptionOverride
{
    public Guid SubscriptionId { get; set; }
    public TenantSubscription Subscription { get; set; } = null!;
    public string FeatureKey { get; set; } = null!;
    public bool? BooleanValue { get; set; }
    public decimal? NumericValue { get; set; }
    public bool Unlimited { get; set; }
    public Guid UpdatedBy { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class SubscriptionInvoice
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid SubscriptionId { get; set; }
    public string Number { get; set; } = null!;
    public string OperationKey { get; set; } = null!;
    public string Purpose { get; set; } = null!;
    public DateTime IssuedAtUtc { get; set; }
    public DateTime DueAtUtc { get; set; }
    public DateTime PeriodStartUtc { get; set; }
    public DateTime PeriodEndUtc { get; set; }
    public string Currency { get; set; } = "PKR";
    public decimal Subtotal { get; set; }
    public decimal Total { get; set; }
    public decimal Paid { get; set; }
    public InvoiceStatus Status { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<SubscriptionInvoiceLine> Lines { get; set; } = new List<SubscriptionInvoiceLine>();
}

public sealed class SubscriptionInvoiceLine
{
    public Guid Id { get; set; }
    public Guid InvoiceId { get; set; }
    public SubscriptionInvoice Invoice { get; set; } = null!;
    public string Description { get; set; } = null!;
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Amount { get; set; }
    // BILL-06 (BILL-02 §7.4): Subscription lines are the existing
    // shape; a commission invoice (BILL-07) has exactly one
    // aggregated Commission line naming its statement. Branch ×
    // rate-band detail renders from statement accruals, never
    // stored as lines; reversals/credit are never negative lines
    // (the Amount >= 0 check is untouched).
    public string LineKind { get; set; } = "Subscription";
    public Guid? CommissionStatementId { get; set; }
}

public sealed class ManualPayment
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InvoiceId { get; set; }
    public string IdempotencyKey { get; set; } = null!;
    // P1 payload binding: SHA-256 of the canonical submission payload
    // (tenant, invoice, amount, method, reference, proof, paid-at,
    // remarks). Null on rows submitted before the binding shipped and
    // on platform-recorded rows whose keys are server-minted.
    public string? IdempotencyFingerprint { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "PKR";
    public string Method { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public DateTime PaidAtUtc { get; set; }
    public string? Remarks { get; set; }
    public ManualPaymentStatus Status { get; set; }
    // How this payment entered the system: reported by the tenant, or recorded by a
    // platform operator (e.g. cash received in person, D-029). Gateway is a
    // historical stored value only — no online payment exists (D-149).
    // Never inferred from Method or actor.
    public PaymentSource Source { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public DateTime SubmittedAtUtc { get; set; }
    public Guid? SubmittedBy { get; set; }
    public DateTime? VerifiedAtUtc { get; set; }
    public Guid? VerifiedBy { get; set; }
    public string? VerificationReason { get; set; }
    // The tenant-visible reason recorded when a submission is rejected (D-037), so the
    // tenant learns why and can correct the resubmission. VerificationReason above is
    // the operator's review note for either outcome and is not tenant-facing; this one
    // is set only on rejection and cleared if the payment is ever approved afterwards.
    public string? RejectionReason { get; set; }
    // The tenant-submitted payment-proof URL (D-1xx, completion program):
    // the /media/upload URL (or an absolute URL) of the transfer receipt the
    // tenant attached to this submission, shown to the platform operator in
    // the review queue. Null for operator-recorded cash and older rows.
    public string? ProofUrl { get; set; }
    // Pay Bill (owner 2026-12-30): who sent the money, required on
    // every tenant submission from now on. Nullable in storage:
    // legacy rows and operator-recorded cash have no sender, and
    // no value is ever invented for them. SenderMobile is stored
    // normalized to E.164 (+92…) by the shared PhoneNumbers rule.
    public string? SenderName { get; set; }
    public string? SenderMobile { get; set; }
}

/// <summary>
/// Platform-owned payment instructions: how tenants pay by each method (the account or
/// wallet to send to). Global reference data like plans and features — no TenantId —
/// maintained by the platform and read by every tenant (D-037).
/// </summary>
public sealed class PaymentInstruction
{
    public Guid Id { get; set; }
    public string Method { get; set; } = null!;
    public string AccountTitle { get; set; } = null!;
    public string AccountNumber { get; set; } = null!;
    public string? Instructions { get; set; }
    public bool Active { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>
/// The tenant-portal copy of a payment alert (D-044): the inbox row behind the
/// D-043 alert collection. Persisted where the alert is collected — inside the
/// lifecycle transaction for a payment-due alert — so an alert can never be
/// visible for a rolled-back episode. The row doubles as the inbox's
/// "already raised" record: while no alert sender is registered no D-043
/// alert-sent audit entries are written, so the sweep dedupes against these
/// rows as well as the audit log. ReadAtUtc is set when the tenant marks the
/// alert read; the facts (amount, days remaining) are as computed at creation.
/// </summary>
public sealed class TenantAlert
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public SubscriptionAlertKind Kind { get; set; }
    public string PlanName { get; set; } = null!;
    public Guid? InvoiceId { get; set; }
    public string? InvoiceNumber { get; set; }
    public decimal AmountDue { get; set; }
    public string Currency { get; set; } = "PKR";
    public DateTime PeriodStartUtc { get; set; }
    public DateTime PeriodEndUtc { get; set; }
    public DateTime? GraceEndsAtUtc { get; set; }
    public int? DaysRemaining { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    /// <summary>Legacy tenant-wide read stamp; superseded by per-user
    /// TenantAlertRead rows (MVP-15), kept for schema history.</summary>
    public DateTime? ReadAtUtc { get; set; }
    /// <summary>MVP-15 dedupe identity (unique when set): one lifecycle
    /// alert per episode can never insert twice, even racing sweeps.</summary>
    public string? DedupeKey { get; set; }
}

/// <summary>MVP-15: one user's read of one tenant alert — reading a
/// billing alert must not clear it for the owner/other staff.</summary>
public sealed class TenantAlertRead
{
    public Guid AlertId { get; set; }
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public DateTime ReadAtUtc { get; set; }
}

public sealed class SubscriptionAuditLog
{
    public Guid Id { get; set; }
    public Guid? TenantId { get; set; }
    public string Operation { get; set; } = null!;
    public string EntityType { get; set; } = null!;
    public string EntityId { get; set; } = null!;
    public Guid? ActorId { get; set; }
    public string? Reason { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}

/// <summary>
/// One append-only money correction (MVP-05): void invoice/payment,
/// credit, refund record, overpayment credit, paid-period extension.
/// Rows are never edited or deleted; Before/After carry the plain facts
/// an operator needs to reconstruct what changed. Tenant-direct with
/// the fail-closed filter, like invoices/payments.
/// </summary>
public sealed class SubscriptionMoneyCorrection
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? SubscriptionId { get; set; }
    public Guid? InvoiceId { get; set; }
    public Guid? PaymentId { get; set; }
    public MoneyCorrectionKind Kind { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "PKR";
    public int Days { get; set; }
    public string Reason { get; set; } = null!;
    public string Before { get; set; } = null!;
    public string After { get; set; } = null!;
    public Guid? ActorId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    // BILL-06 schema (BILL-02 §8.5.4): stranded commission-credit
    // conversion idempotency (BILL-07 act). Nullable; only the
    // conversion sets them initially, existing correction paths
    // are untouched. Partial unique (TenantId, IdempotencyKey).
    public string? IdempotencyKey { get; set; }
    public string? IdempotencyFingerprint { get; set; }
}

/// <summary>
/// J-09 (I-6/H-03) explicit private agreement record. Before this row
/// existed, a negotiated deal was INFERRED from AgreedPrice differing
/// from the catalogue price, so an equal-to-catalogue deal silently
/// repriced at renewal and no register of deals existed. One Active row
/// per subscription (partial unique index); replacing or ending an
/// agreement retains the old row (Superseded/Ended) as auditable
/// history. PlanId/BillingCycle pin the scope the price was agreed
/// for: a plan or cycle change leaves the agreement behind (renewal
/// then follows the new plan's catalogue terms) instead of carrying a
/// price negotiated for different terms.
/// </summary>
public sealed class SubscriptionAgreement
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid SubscriptionId { get; set; }
    public Guid PlanId { get; set; }
    public Guid PlanVersionId { get; set; }
    public decimal AgreedPrice { get; set; }
    public string Currency { get; set; } = "PKR";
    public BillingCycle BillingCycle { get; set; }
    public string Terms { get; set; } = null!;
    public DateTime ValidFromUtc { get; set; }
    public DateTime? ValidUntilUtc { get; set; }
    public AgreementRenewalBehaviour RenewalBehaviour { get; set; }
    public AgreementStatus Status { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? EndedAtUtc { get; set; }
    public string? EndReason { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// D-175: the platform default plan VERSION — the single version
/// every NEW shop is auto-assigned at business creation. Singleton
/// by construction (Id is pinned to 1 by a check constraint): the
/// config references the specific VERSION (owner extension
/// 2026-12-28), and assignment pins the new subscription to
/// exactly that version even after a newer version publishes —
/// publishing reaches nobody until the admin deliberately
/// re-points the default, and existing shops keep their pinned
/// version either way. Absent row = not set: new shops then get
/// no subscription at all (explicit setup-pending, never a silent
/// fallback plan). Platform/system data only — RLS grants no
/// tenant leg, and the EF query filter matches nothing so every
/// read must opt out explicitly behind a platform/system guard.
/// </summary>
public sealed class SubscriptionDefaultPlan
{
    public int Id { get; set; }
    public Guid PlanId { get; set; }
    // D-175 owner extension: the default is a specific plan VERSION,
    // not "whatever is current at signup". Assignment pins exactly
    // this version even after a newer one publishes; the admin
    // re-points deliberately. PlanId is kept beside it for the
    // pause/archive guard and history readability.
    public Guid PlanVersionId { get; set; }
    public Guid? ChangedBy { get; set; }
    public DateTime ChangedAtUtc { get; set; }
    public string Reason { get; set; } = null!;
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>
/// D-175: structured default-plan change history (old/new plan,
/// actor, reason, time) — the audit log's free-text reason alone
/// truncates at 500 chars and cannot reconstruct old→new, so the
/// history is rows, append-only, written in the same save as the
/// config change. Plan names are snapshots: renaming a plan later
/// must not rewrite what the default was called when it changed.
/// Platform/system only, like the config row.
/// </summary>
public sealed class SubscriptionDefaultPlanChange
{
    public Guid Id { get; set; }
    public Guid? OldPlanId { get; set; }
    public string? OldPlanName { get; set; }
    public Guid? OldPlanVersionId { get; set; }
    public int? OldVersionNumber { get; set; }
    public Guid NewPlanId { get; set; }
    public string NewPlanName { get; set; } = null!;
    public Guid NewPlanVersionId { get; set; }
    public int NewVersionNumber { get; set; }
    public Guid? ActorId { get; set; }
    public string Reason { get; set; } = null!;
    public DateTime ChangedAtUtc { get; set; }
}
