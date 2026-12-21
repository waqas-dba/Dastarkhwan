namespace CoreKit.Notifications.Push;

/// <summary>One per-device send. Payload facts are already minimal:
/// plain title/body (order number + branch name at most), kind,
/// category, event id and a same-origin deep-link path. Never
/// customer name/phone/address, contents, money or secrets — the
/// payload transits the provider and may render on a lock screen.</summary>
public sealed record PushSendRequest(
    string Identifier,
    string IdentifierKind,
    string Title,
    string Body,
    string Kind,
    string Category,
    Guid EventId,
    Guid? OrderId,
    string DeepLinkPath,
    string Urgency,
    TimeSpan Ttl);

public enum PushSendOutcome
{
    /// <summary>Provider took custody. NOT delivered/displayed.</summary>
    Accepted,
    /// <summary>Identifier is dead (UNREGISTERED / bad token):
    /// revoke the binding, never retry.</summary>
    InvalidDevice,
    /// <summary>Transient (429 / 5xx / network): retry with
    /// backoff inside the TTL.</summary>
    RetryLater,
    /// <summary>Config or payload fault (sender mismatch, VAPID,
    /// invalid argument): never retry unchanged; dead-letter.</summary>
    Rejected,
    /// <summary>Provider not configured: no send was attempted.</summary>
    NotConfigured,
}

public sealed record PushSendResult(
    PushSendOutcome Outcome,
    string? ProviderMessageId = null,
    string? ErrorKind = null,
    TimeSpan? RetryAfter = null);

/// <summary>The delivery-provider seam. FCM HTTP v1 is the MVP
/// implementation behind it; tests use a fake handler / double.
/// Per-device only — topics are client-subscribable and are never
/// used for private alerts.</summary>
public interface IPushSender
{
    Task<PushSendResult> SendAsync(PushSendRequest request, CancellationToken ct = default);
}

/// <summary>Config-gated off sender: the honest default until the
/// owner supplies Firebase custody. Attempts nothing.</summary>
public sealed class DisabledPushSender : IPushSender
{
    public Task<PushSendResult> SendAsync(PushSendRequest request, CancellationToken ct = default)
        => Task.FromResult(new PushSendResult(PushSendOutcome.NotConfigured, ErrorKind: "not_configured"));
}
