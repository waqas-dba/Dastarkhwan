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
}
