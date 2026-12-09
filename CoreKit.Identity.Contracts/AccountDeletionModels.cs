namespace CoreKit.Identity.Models;

/// <summary>The lifecycle of a self-service account deletion request
/// (B-21(b), D-128): Pending (the user has requested; the account is
/// deactivated and awaits platform execution) → Executed (the platform has
/// carried out the deletion). There is no Cancelled state in the MVP — a
/// user who changes their mind before execution is reactivated by a platform
/// administrator through the ordinary user update, and the stale request is
/// superseded when execution is attempted against a live account.</summary>
public enum AccountDeletionRequestStatus { Pending = 0, Executed = 1 }

/// <summary>One account deletion request: who asked, when, and where the
/// deactivation→deletion pipeline stands. Carries no credential or contact
/// data beyond the user id.</summary>
public sealed record AccountDeletionRequestDto(Guid Id, Guid UserId,
    AccountDeletionRequestStatus Status, DateTime RequestedAtUtc,
    DateTime? ExecutedAtUtc, Guid? ExecutedByUserId);
