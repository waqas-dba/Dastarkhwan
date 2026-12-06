namespace CoreKit.Identity.Outbox;

/// <summary>
/// Identity outbox tuning. Sizing rule (D-074): the whole claimed batch must fit
/// inside one lease — BatchSize × DeliveryTimeout (default 5 × 30 s = 2.5 min)
/// must be shorter than LeaseDuration (default 5 min). The invariant is enforced
/// by startup validation in AddIdentityOutbox, so configuration alone cannot
/// reintroduce a mid-batch lease expiry.
/// </summary>
public sealed class IdentityOutboxOptions
{
    public int BatchSize { get; set; } = 5;

    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan DeliveryTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public int MaxAttempts { get; set; } = 10;

    public TimeSpan BaseBackoff { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// When true, application startup fails if no real <see cref="IIdentityOutboxTransport"/> is registered.
    /// Set true in integrated deployments that rely on outbox delivery (e.g. cross-module deletion cleanup);
    /// leave false for standalone Identity hosts with no downstream outbox consumers.
    /// </summary>
    public bool RequireConfiguredTransport { get; set; } = false;
}

public sealed record IdentityOutboxEnvelope(
    Guid EventId,
    string EventType,
    int SchemaVersion,
    Guid? SubjectUserId,
    string PayloadJson,
    DateTime OccurredAt,
    int AttemptCount);

public enum IdentityOutboxDeliveryOutcome
{
    Accepted = 1,
    RetryLater = 2,
    Rejected = 3
}

public readonly record struct IdentityOutboxDeliveryResult(IdentityOutboxDeliveryOutcome Outcome, string? Error = null)
{
    public static IdentityOutboxDeliveryResult Accepted() => new(IdentityOutboxDeliveryOutcome.Accepted);

    public static IdentityOutboxDeliveryResult RetryLater(string error) => new(IdentityOutboxDeliveryOutcome.RetryLater, error);

    public static IdentityOutboxDeliveryResult Rejected(string error) => new(IdentityOutboxDeliveryOutcome.Rejected, error);
}

public interface IIdentityOutboxTransport
{
    Task<IdentityOutboxDeliveryResult> DeliverAsync(IdentityOutboxEnvelope envelope, CancellationToken ct);
}

public sealed record IdentityOutboxStats(int Pending, int DeadLettered, TimeSpan? OldestPendingAge);