namespace CoreKit.Identity.Entities;

public enum IdentityEmailKind
{
    EmailVerification = 1,
    PasswordReset = 2,
    RegistrationAttemptNotice = 3
}

public enum IdentityEmailStatus
{
    Pending = 1,
    Sent = 2,
    DeadLettered = 3
}

/// <summary>
/// CTO-06: one durable outbound identity email. Written to the database before
/// the request that asked for it answers, so a restart or a provider outage
/// cannot silently lose a verification/reset mail (the previous in-process
/// channel dropped queued mail on shutdown and when full). The recipient,
/// display name and token live only inside <see cref="PayloadCiphertext"/>
/// (AES-GCM, see IdentityEmailPayloadProtector): the row itself carries no
/// PII and no usable token, and the ciphertext is cleared the moment the row
/// reaches a terminal state. Kind/user/timing/attempt columns stay readable
/// so operators can see queue depth and dead letters without seeing content.
/// </summary>
public sealed class IdentityEmailOutboxMessage
{
    public Guid Id { get; set; }

    public IdentityEmailKind Kind { get; set; }

    public Guid UserId { get; set; }

    /// <summary>Encrypted payload; null once Sent or DeadLettered.</summary>
    public string? PayloadCiphertext { get; set; }

    /// <summary>When the enclosed token stops working (null for token-less mail).
    /// A row still pending past this is dead-lettered unsent: mailing a dead
    /// link only confuses the holder.</summary>
    public DateTime? TokenExpiresAt { get; set; }

    public IdentityEmailStatus Status { get; set; } = IdentityEmailStatus.Pending;

    public int AttemptCount { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime NextAttemptAt { get; set; }

    public string? LeaseOwner { get; set; }

    public DateTime? LeaseExpiresAt { get; set; }

    public DateTime? LastAttemptAt { get; set; }

    public DateTime? SentAt { get; set; }

    public DateTime? DeadLetteredAt { get; set; }

    /// <summary>Failure KIND only (exception type name or a fixed reason code),
    /// never provider error text, which can embed the recipient address.</summary>
    public string? LastError { get; set; }
}
