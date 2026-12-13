using CoreKit.Identity.Common;
using CoreKit.Identity.Models;

namespace CoreKit.Identity.Contracts;

/// <summary>
/// One identity audit row as the platform reads it (T4-05). Mirrors the
/// Access audit DTO shape. <see cref="Detail"/> is the stored
/// attempted-identifier column: for admin actions it carries
/// "actor:{userId}" (the target is <see cref="UserId"/>), for login
/// events the identifier as presented. Passwords/tokens are never stored.
/// </summary>
public sealed class IdentityAuditEntryDto
{
    public Guid Id { get; set; }

    public string EventType { get; set; } = null!;

    public Guid? UserId { get; set; }

    public string? Detail { get; set; }

    public DateTime OccurredAtUtc { get; set; }
}

/// <summary>
/// T4-05: read side of the identity audit trail. The events were always
/// recorded (admin user create/update/password-reset/delete, MFA
/// enrolment/reset, login outcomes) but no surface could read them, so
/// "who created/deactivated/reset this staff account" was unanswerable
/// in-product. Gated on the ReadUsers operation (identity.users.read)
/// inside the service, like every other user-administration read.
/// </summary>
public interface IIdentityAuditLog
{
    /// <summary>Newest first, optionally filtered to one user and/or one
    /// exact event type (see IdentityAuditEventTypes vocabulary).</summary>
    Task<IdentityResult<PagedResult<IdentityAuditEntryDto>>> ListAsync(
        int page = 1, int pageSize = 50,
        Guid? userId = null, string? eventType = null,
        CancellationToken ct = default);
}
