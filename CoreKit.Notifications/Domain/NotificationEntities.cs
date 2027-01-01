namespace CoreKit.Notifications.Domain;

/// <summary>
/// One browser-profile push identifier binding. Exactly ONE active
/// binding exists per identifier across both planes (partial unique
/// index on Identifier where RevokedAtUtc IS NULL): registering on a
/// shared device revokes the previous user/tenant/scope binding in
/// the same write, last wins. Revoked rows are history (purged after
/// 30 days); the identifier is a credential-like value, never logged
/// in full.
///
/// TenantId is never null: platform-scope rows carry the fixed
/// platform scope id (AccessScope.PlatformId) as a sentinel, so the
/// tenant query filter and the RLS tenant leg can never admit a
/// platform row under a tenant context, and no PK/index carries a
/// null tenant (Lane D F-04). Scope says which plane the row is on;
/// TenantId says which tenant (or the platform sentinel).
/// </summary>
public sealed class DeviceRegistration
{
    public Guid Id { get; set; }
    public string Scope { get; set; } = null!;
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public string Identifier { get; set; } = null!;
    /// <summary>"fid" | "token" — opaque either way, never parsed.</summary>
    public string IdentifierKind { get; set; } = null!;
    /// <summary>Display-only hint ("android-chrome" | "desktop" |
    /// "ios-pwa" | "other"); never an authorization fact.</summary>
    public string? PlatformHint { get; set; }
    public DateTime FirstRegisteredAtUtc { get; set; }
    public DateTime LastSeenAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    /// <summary>logout | user_change | tenant_switch | scope_switch |
    /// unregistered | stale | cap | deactivated | member_removed.</summary>
    public string? RevokeReason { get; set; }
}

/// <summary>
/// The event ledger: one row per push-relevant event, deduped by
/// (Source, SourceEventId) for inbox-derived events and by DedupeKey
/// for raised security/platform/test events. For orders/billing this
/// is a fan-out mirror — the inbox row stays the source of truth and
/// read state is never duplicated here. For security/platform it is
/// the durable record (no inbox exists). Payload facts are snapshots
/// (order number, branch name) frozen at fan-out; no customer PII,
/// no money, no message text beyond the kind's plain copy.
/// </summary>
public sealed class NotificationEvent
{
    public Guid Id { get; set; }
    public string Scope { get; set; } = null!;
    /// <summary>Tenant id, or the platform sentinel for platform rows.</summary>
    public Guid TenantId { get; set; }
    public Guid? BranchId { get; set; }
    public string? BranchNameSnapshot { get; set; }
    /// <summary>orders | subscription | security | platform | notifications (test).</summary>
    public string Source { get; set; } = null!;
    /// <summary>Inbox row id for scan-derived events; null for raised
    /// events (DedupeKey carries their identity).</summary>
    public Guid? SourceEventId { get; set; }
    public string? DedupeKey { get; set; }
    public string Kind { get; set; } = null!;
    public string Category { get; set; } = null!;
    /// <summary>Security kinds: the account holder (own devices
    /// only). Null for permission-keyed kinds.</summary>
    public Guid? SubjectUserId { get; set; }
    public Guid? OrderId { get; set; }
    public string? OrderNumber { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    /// <summary>Fan-out/send deadline (created + kind TTL). A
    /// delivery never sends after this — a stale "new order" buzz is
    /// misinformation.</summary>
    public DateTime ExpiresAtUtc { get; set; }
}

/// <summary>One user's read of one security/platform ledger event
/// (orders/billing read state lives in their inboxes). No centre in
/// MVP reads this yet; the row shape mirrors the inbox pattern so
/// Phase 2 does not need a schema change. TenantId carries the same
/// sentinel discipline as the event.</summary>
public sealed class NotificationEventRead
{
    public Guid EventId { get; set; }
    public string Scope { get; set; } = null!;
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public DateTime ReadAtUtc { get; set; }
}

/// <summary>
/// One candidate delivery: event × device, unique on
/// (EventId, DeviceRegistrationId) — cursor re-scans, worker
/// restarts and duplicate raises cannot double-send. Fan-out only
/// proposes; eligibility (permission + preference + entitlement +
/// flag + config) is rechecked at EVERY send attempt, and a failed
/// recheck lands here as Suppressed with the reason, so "why didn't
/// it buzz" is answerable without DB spelunking. Accepted means the
/// provider took custody — never "delivered".
/// </summary>
public sealed class PushDelivery
{
    public Guid Id { get; set; }
    public Guid EventId { get; set; }
    public Guid DeviceRegistrationId { get; set; }
    public string Scope { get; set; } = null!;
    public Guid TenantId { get; set; }
    /// <summary>Recipient snapshot; the device binding is re-verified
    /// against it at send time (a rebound device never receives the
    /// previous binding's alerts).</summary>
    public Guid UserId { get; set; }
    /// <summary>Pending | Sending | Accepted | RetryScheduled |
    /// DeadLettered | Expired | InvalidDevice | Suppressed.</summary>
    public string Status { get; set; } = null!;
    /// <summary>Suppression reason code when Status = Suppressed:
    /// not_configured | flag_disabled | not_entitled |
    /// preference_off | permission_revoked | device_revoked.</summary>
    public string? SuppressionReason { get; set; }
    public int AttemptCount { get; set; }
    public DateTime NextAttemptAtUtc { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    /// <summary>Provider error KIND only (e.g. UNREGISTERED,
    /// QUOTA_EXCEEDED) — never a payload or identifier.</summary>
    public string? LastErrorKind { get; set; }
    public string? ProviderMessageId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? TerminalAtUtc { get; set; }
}

/// <summary>
/// One explicit category toggle. A row exists only when the user
/// toggled; absence = the permission-derived default (on for
/// eligible categories). Security rows are never written (mandatory
/// category; setting it is a validation error). PK carries the
/// sentinel TenantId for platform rows — never null (F-04).
/// </summary>
public sealed class NotificationPreference
{
    public string Scope { get; set; } = null!;
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public string Category { get; set; } = null!;
    public bool Enabled { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>Scan position per inbox source, seeded at deploy-time
/// max on first scan (history never fans out), advanced only after
/// the fan-out rows commit. (LastCreatedAtUtc, LastId) is the
/// tie-break; each scan re-reads a 10-minute overlap behind the
/// cursor and the ledger unique key absorbs the repeats, so a
/// raising transaction that commits late is still seen.</summary>
public sealed class PushSourceCursor
{
    public string Source { get; set; } = null!;
    public DateTime LastCreatedAtUtc { get; set; }
    public Guid LastId { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>One platform operator's read of one platform Requests
/// item, keyed by the opaque request key ("payment:{guid}" |
/// "plan:{guid}", stored canonical lowercase). Read state is per
/// platform user — syncs across that user's devices, never shared
/// with other operators, and says nothing about the request's
/// decision. Scope/TenantId carry the platform sentinel discipline
/// (F-04) so the tenant query filter and RLS tenant leg can never
/// admit the row under a tenant context. PK (UserId,
/// NotificationKey) is the unique key: marking read twice is one
/// row, by construction.</summary>
public sealed class PlatformNotificationRead
{
    public Guid UserId { get; set; }
    public string NotificationKey { get; set; } = null!;
    public string Scope { get; set; } = null!;
    public Guid TenantId { get; set; }
    public DateTime ReadAtUtc { get; set; }
}

public static class DeliveryStatuses
{
    public const string Pending = "Pending";
    public const string Sending = "Sending";
    public const string Accepted = "Accepted";
    public const string RetryScheduled = "RetryScheduled";
    public const string DeadLettered = "DeadLettered";
    public const string Expired = "Expired";
    public const string InvalidDevice = "InvalidDevice";
    public const string Suppressed = "Suppressed";

    public static bool IsTerminal(string status)
        => status is Accepted or DeadLettered or Expired or InvalidDevice or Suppressed;
}

public static class SuppressionReasons
{
    public const string NotConfigured = "not_configured";
    public const string FlagDisabled = "flag_disabled";
    public const string NotEntitled = "not_entitled";
    public const string PreferenceOff = "preference_off";
    public const string PermissionRevoked = "permission_revoked";
    public const string DeviceRevoked = "device_revoked";
}
