using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;

namespace CoreKit.Identity.Email;

/// <summary>
/// CTO-06 durable email queue tuning (config section "Identity:EmailQueue").
/// Same sized-lease rule as the identity outbox (D-074): the dispatcher claims
/// a whole batch under one lease and sends sequentially, so
/// BatchSize × SendTimeout must stay shorter than LeaseDuration; startup
/// validation enforces it. Defaults retry a provider outage for roughly
/// 15s→30m of exponential backoff over 8 attempts (about an hour), well
/// inside the 24h verification/reset token lifetimes.
/// </summary>
public sealed class IdentityEmailQueueOptions
{
    public const string SectionName = "Identity:EmailQueue";

    public int BatchSize { get; set; } = 5;

    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public int MaxAttempts { get; set; } = 8;

    public TimeSpan BaseBackoff { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(30);

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Terminal rows (sent/dead-lettered, payload already cleared)
    /// are purged after this many days; they are queue bookkeeping, not an
    /// audit trail.</summary>
    public int RetentionDays { get; set; } = 30;
}

/// <summary>
/// The durable front door for identity email: each call writes one
/// <see cref="IdentityEmailOutboxMessage"/> row and returns; the background
/// dispatcher delivers it through the host's <see cref="IIdentityEmailSender"/>
/// with bounded retry and dead-lettering. Callers therefore never wait on a
/// provider, and a queued mail survives process shutdown — the two failure
/// modes of the previous in-process channel. Enqueue is a database write, so
/// it can throw on a database failure; callers on enumeration-sensitive paths
/// catch, log and still answer silently.
/// </summary>
public interface IIdentityEmailQueue
{
    Task EnqueueEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default);

    Task EnqueuePasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default);

    Task EnqueueRegistrationAttemptNoticeAsync(
        Guid userId, string email, string? displayName, CancellationToken ct = default);

    /// <summary>Enumeration defence (must-fix 5): performs the same SHAPE of
    /// work as an enqueue — payload protection plus write-shaped and read
    /// database round-trips against the queue table — but persists and
    /// sends nothing. Callers on silent-success paths (forgot-password,
    /// resend-verification, duplicate registration) invoke this on every
    /// branch where no mail is queued (unknown/inactive account, cooldown,
    /// holder-notice suppression), so observable response work does not
    /// reveal whether the account exists. Repeat the call to match a
    /// branch whose real path does more than one queue-shaped step.
    /// Never throws except on cancellation: a decoy failure must not turn
    /// silent success into a distinguishable error.</summary>
    Task PerformDecoyWorkAsync(CancellationToken ct = default);
}

/// <summary>Queue depth for operator visibility: counts and oldest-pending
/// age only, never recipient or content.</summary>
public sealed record IdentityEmailQueueStats(int Pending, int DeadLettered, TimeSpan? OldestPendingAge);
