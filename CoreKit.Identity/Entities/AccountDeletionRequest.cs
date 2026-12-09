using CoreKit.Identity.Models;

namespace CoreKit.Identity.Entities;

/// <summary>
/// A user's self-service account deletion request (B-21(b), D-128). One row
/// per request; at most one Pending request per user (enforced by the service
/// and backstopped by the filtered unique index in the configuration). The
/// row deliberately survives the user's deletion as the execution record —
/// it carries no personal data beyond the user id.
/// </summary>
public sealed class AccountDeletionRequest
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public AccountDeletionRequestStatus Status { get; set; } = AccountDeletionRequestStatus.Pending;
    public DateTime RequestedAt { get; set; }
    public DateTime? ExecutedAt { get; set; }
    public Guid? ExecutedByUserId { get; set; }
}
