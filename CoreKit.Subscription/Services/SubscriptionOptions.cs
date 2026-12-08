namespace CoreKit.Subscription.Services;

/// <summary>Tunable Subscription behaviour, bound from the "Subscription" configuration section.</summary>
public sealed class SubscriptionOptions
{
    public const string SectionName = "Subscription";

    /// <summary>
    /// Days a tenant-submitted payment may sit in PendingReview before the lifecycle
    /// sweep expires it (D-037). Expiry frees the invoice for a fresh submission and
    /// releases the payment reference, so a submission the tenant abandoned — or the
    /// operator never got to — cannot block the invoice forever.
    /// </summary>
    public int PendingPaymentExpiryDays { get; set; } = 7;

    /// <summary>
    /// How many days before expiry the lifecycle warns operators about a pending
    /// payment that still has not been reviewed (D-037 / B-3). A warning audit entry
    /// is written so the operator queue can act before the tenant's payment silently
    /// expires and the invoice lapses.
    /// </summary>
    public int PendingPaymentSlaWarningDays { get; set; } = 2;

    /// <summary>
    /// How many days before a PastDue subscription's grace window closes the lifecycle
    /// sends the owner the grace-ending alert (D-043). The alert fires once per grace
    /// episode, the first time a sweep sees the grace end inside this lead window.
    /// </summary>
    public int GraceReminderLeadDays { get; set; } = 2;

    /// <summary>Maximum monthly price accepted for any subscription plan (D-085).</summary>
    public decimal MaxSubscriptionPrice { get; set; } = 9999999999999999.99m;

    /// <summary>Maximum entitlement value accepted for any plan (D-085).</summary>
    public decimal MaxEntitlementValue { get; set; } = 99999999999999.9999m;
}
