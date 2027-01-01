namespace CoreKit.Notifications.Contracts;

/// <summary>
/// Notifications module contracts: staff/platform push alerts over FCM
/// web push, delivered per device after server-side recipient
/// resolution. This project references nothing.
///
/// The two existing inboxes (Orders staff inbox, Subscription tenant
/// alerts) remain the source of truth for order/billing events; this
/// module scan-derives fan-out from them and keeps its own ledger
/// (NOT_NotificationEvents) for dedupe/audit and for security/platform
/// events that have no inbox. Push is a delivery provider seam only:
/// provider "Accepted" means the provider took custody, never that a
/// phone displayed anything.
///
/// Gates (owner rulings 2026-12-21): the entitlement
/// notifications.push_alerts gates ALL business categories (orders,
/// billing, security) at SEND time, fail-closed when unset — an
/// expired/suspended plan WITHOUT the key gets no billing/security
/// push (the inboxes still record and poll); with the key ON on that
/// episode's plan, billing/security push still sends — the value is
/// read on the lapsed episode itself, never as operational
/// entitlement for anything else. The feature flag
/// notifications.push_delivery (born dark, Nobody) gates ALL
/// categories including security at every send attempt; killing it
/// stops queued retries. Platform_ops has no tenant plan: no
/// entitlement check, flag/config only. Device registration is always
/// allowed for a member — gates decide sending, never registration.
/// Customer push, a notification centre and quiet hours are deferred
/// by owner decision and have no surface here.
/// </summary>
public static class NotificationCategories
{
    public const string Orders = "orders";
    public const string Billing = "billing";
    public const string Security = "security";
    public const string PlatformOps = "platform_ops";

    public static IReadOnlyList<string> All { get; } =
        new[] { Orders, Billing, Security, PlatformOps };

    public static bool IsKnown(string? category)
        => category is Orders or Billing or Security or PlatformOps;
}

/// <summary>Binding scope: a device identifier has exactly ONE active
/// binding, tenant or platform, last registration wins (shared-device
/// rule). A person who is both tenant owner and platform operator
/// therefore gets phone alerts for whichever plane they last enabled
/// on that browser profile — stated plainly in Settings copy.</summary>
public static class NotificationScopes
{
    public const string Tenant = "tenant";
    public const string Platform = "platform";
}

/// <summary>Permission names the recipient rules key on. Existing
/// permissions only — a new notifications.* permission would not
/// reach existing tenants' roles. Recipients are permission-keyed,
/// never role-name-keyed (custom roles exist).</summary>
public static class NotificationPermissionNames
{
    public const string OrdersView = "orders.view";
    public const string KitchenView = "kitchen.view";
    public const string PaymentsConfirm = "payments.confirm";
    public const string SubscriptionView = "subscription.view";
    public const string PlatformSubscriptionsManage = "platform.subscriptions.manage";
    public const string PlatformFeatureFlagsManage = "platform.feature_flags.manage";
}

// ---------------------------------------------------------------------------
// Frozen API contract (FE lane builds to these shapes; identifier only
// ever travels in a POST body, never in a URL).
// ---------------------------------------------------------------------------

/// <summary>Register/refresh this browser profile's push identifier.
/// Kind is "fid", "token" or the web client's "fcm-web"
/// (opaque identifier, never parsed; fcm-web sends via the FCM
/// token field). PlatformHint is display-only ("ios-web" |
/// "android-web" | "desktop-web"). The binding (scope, tenant,
/// user) comes from
/// the authenticated context only — the client never names a tenant.
/// Registering an identifier bound to another user/scope/tenant
/// revokes that binding in the same write (last wins).</summary>
public sealed record RegisterDeviceRequest(string Identifier, string Kind, string? PlatformHint = null);

public sealed record RegisterDeviceResponse(Guid DeviceId, string Status);

/// <summary>Revoke this identifier's binding. Idempotent: unknown or
/// already-revoked identifiers answer the same success. A call from a
/// different user than the binding's owner still revokes it
/// (shared-device user-change rule) and reveals nothing about the
/// prior binding.</summary>
public sealed record DeregisterDeviceRequest(string Identifier);

public sealed record DeregisterDeviceResponse(string Status);

/// <summary>Push status for the caller. Identifier optional: when
/// supplied, thisDeviceRegistered says whether THIS browser profile
/// is bound to the caller in this scope (a binding owned by someone
/// else is revoked and reported only as not-registered — never named).
/// POST body, never a query string: identifiers stay out of logs.</summary>
public sealed record PushStatusRequest(string? Identifier = null);

public sealed record NotificationPreferenceDto(string Category, bool Enabled, bool Mandatory);

/// <summary>Public Firebase web config (public by design; the
/// service-account credential never leaves the server). Null until
/// the owner configures Firebase — the client then shows the honest
/// not-configured state and never asks for browser permission.</summary>
public sealed record FirebaseWebConfigDto(
    string ApiKey, string AuthDomain, string ProjectId,
    string MessagingSenderId, string AppId, string VapidKey);

/// <summary>Everything Settings needs for honest states in one call.
/// Configured = provider enabled in config AND Firebase public config
/// AND sender credential present. FlagEnabled = the
/// notifications.push_delivery flag verdict for this scope (tenant:
/// per-tenant evaluation; platform: evaluated against the fixed
/// platform scope id — Released-with-default-on or kill switch decide,
/// Preview does not include the platform plane). Entitled = the
/// notifications.push_alerts entitlement verdict; on the platform
/// plane there is no plan, so Entitled is true by definition and the
/// flag/config legs alone decide. Preferences lists the caller's
/// eligible categories (security always present, mandatory, enabled);
/// EligibleCategories is the same set as plain names.</summary>
public sealed record PushStatusResponse(
    bool Configured,
    bool FlagEnabled,
    bool Entitled,
    bool ThisDeviceRegistered,
    int DeviceCount,
    IReadOnlyList<NotificationPreferenceDto> Preferences,
    IReadOnlyList<string> EligibleCategories,
    FirebaseWebConfigDto? Firebase);

/// <summary>Toggle one category for the caller in this scope.
/// Security is mandatory: attempting to set it is a validation error,
/// never a silent ignore. A category the caller is not eligible for
/// is rejected fail-closed (no phantom preference rows).</summary>
public sealed record UpdatePreferenceRequest(string Category, bool Enabled);

/// <summary>Send a clearly-labelled test alert to the caller's OWN
/// device only. Preference-off does not suppress the test (it proves
/// the device path); entitlement/flag/config off answers Suppressed
/// with the honest reason instead of sending. Rate-limited per user.</summary>
public sealed record TestDeviceRequest(string Identifier);

public sealed record TestDeviceResponse(string Status, string? Reason = null);

/// <summary>Server-side read state for the platform Requests inbox
/// (payment / plan-change requests awaiting a platform decision).
/// A key is an opaque request reference — "payment:{guid}" or
/// "plan:{guid}" — never a user id: the owning platform user always
/// comes from the authenticated claims, so one operator's reads can
/// never mark (or reveal) another's. Read state is per platform
/// user and syncs across that user's devices; it records only that
/// this operator has seen the request, never a decision on it.</summary>
public sealed record PlatformNotificationReadStateResponse(
    IReadOnlyList<string> ReadKeys);

/// <summary>Mark one platform request key read for the caller.
/// Idempotent: marking an already-read key answers the same
/// success with the caller's full read-key set.</summary>
public sealed record MarkPlatformNotificationReadRequest(string Key);

/// <summary>Mark many platform request keys read for the caller
/// ("mark all read"). Idempotent and atomic: if any key is invalid
/// the whole request is refused and nothing is marked.</summary>
public sealed record MarkAllPlatformNotificationsReadRequest(
    IReadOnlyList<string> Keys);

public sealed record NotificationFieldError(string Field, string Message);

public sealed record NotificationFailure(string Code, string Message, int HttpStatus,
    IReadOnlyList<NotificationFieldError>? FieldErrors = null);

public sealed class NotificationResult<T>
{
    private NotificationResult(T? value, NotificationFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public NotificationFailure? Failure { get; }
    public static NotificationResult<T> Success(T value) => new(value, null);
    public static NotificationResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new NotificationFailure(code, message, httpStatus));
    public static NotificationResult<T> Fail(string code, string message, int httpStatus,
        IReadOnlyList<NotificationFieldError> fieldErrors)
        => new(default, new NotificationFailure(code, message, httpStatus, fieldErrors));
}

// ---------------------------------------------------------------------------
// Ports (implemented in Integration over the owning modules' contracts;
// Notifications references no Orders/Subscription/Store contracts)
// ---------------------------------------------------------------------------

/// <summary>One inbox row as push fan-out sees it: identity, tenant,
/// branch, kind name as stored, order facts for the payload snapshot
/// (order number + branch name only — never customer name/phone,
/// contents or money), and creation time. Kind travels as its stored
/// name so this contract takes no Orders/Subscription reference.</summary>
public sealed record PushSourceEventDto(
    string Source,
    Guid SourceEventId,
    Guid TenantId,
    Guid? BranchId,
    string? BranchName,
    string Kind,
    Guid? OrderId,
    string? OrderNumber,
    DateTime CreatedAtUtc);

/// <summary>Scan seam over the two inboxes (source of truth).
/// ListSinceAsync returns rows strictly after the (CreatedAtUtc, Id)
/// cursor, oldest first, bounded by batch. GetLatestCursorAsync is
/// the deploy-time seed: the newest row's cursor, so first deploy
/// never fans out history. Trusted system callers only (the dispatch
/// worker); implementations read cross-tenant under RLS system scope
/// with explicit ordering — never a caller-scoped inbox list.</summary>
public interface IPushSourceReader
{
    Task<IReadOnlyList<PushSourceEventDto>> ListSinceAsync(
        string source, DateTime afterCreatedAtUtc, Guid afterId, int batch,
        CancellationToken ct = default);

    Task<(DateTime CreatedAtUtc, Guid Id)?> GetLatestCursorAsync(
        string source, CancellationToken ct = default);
}

/// <summary>Tenant-status port (the Printing tenant-status precedent,
/// widened), fail-closed: null when the tenant is unknown or Tenant
/// is not composed. The status NAME travels ("Active" | "Suspended" |
/// "Pending" | "Archived") so this contract takes no Tenant
/// reference. Active AND Suspended tenants may register devices,
/// read status, set preferences and test: a suspended tenant's owner
/// is exactly who billing alerts are for. Recipient resolution keys
/// on it too: while Suspended, billing + security recipients resolve
/// and orders recipients do not (queued order deliveries suppress
/// permission_revoked); Pending/Archived/unknown resolve nobody.
/// The entitlement leg — not tenant status — decides whether
/// billing/security push sends (owner ruling).</summary>
public interface INotificationsTenantStatusChecker
{
    Task<string?> GetTenantStatusAsync(Guid tenantId, CancellationToken ct = default);
}

// ---------------------------------------------------------------------------
// Service
// ---------------------------------------------------------------------------

/// <summary>The caller-facing service. Tenant methods bind to the
/// resolved tenant context; platform methods bind to the platform
/// plane and require platform membership. Both re-check membership
/// in-layer — endpoint authorization is never the only leg.</summary>
public interface INotificationsService
{
    Task<NotificationResult<RegisterDeviceResponse>> RegisterDeviceAsync(
        RegisterDeviceRequest request, CancellationToken ct = default);
    Task<NotificationResult<DeregisterDeviceResponse>> DeregisterDeviceAsync(
        DeregisterDeviceRequest request, CancellationToken ct = default);
    Task<NotificationResult<PushStatusResponse>> GetPushStatusAsync(
        PushStatusRequest request, CancellationToken ct = default);
    Task<NotificationResult<IReadOnlyList<NotificationPreferenceDto>>> UpdatePreferenceAsync(
        UpdatePreferenceRequest request, CancellationToken ct = default);
    Task<NotificationResult<TestDeviceResponse>> SendTestAsync(
        TestDeviceRequest request, CancellationToken ct = default);

    Task<NotificationResult<RegisterDeviceResponse>> RegisterPlatformDeviceAsync(
        RegisterDeviceRequest request, CancellationToken ct = default);
    Task<NotificationResult<DeregisterDeviceResponse>> DeregisterPlatformDeviceAsync(
        DeregisterDeviceRequest request, CancellationToken ct = default);
    Task<NotificationResult<PushStatusResponse>> GetPlatformPushStatusAsync(
        PushStatusRequest request, CancellationToken ct = default);
    Task<NotificationResult<IReadOnlyList<NotificationPreferenceDto>>> UpdatePlatformPreferenceAsync(
        UpdatePreferenceRequest request, CancellationToken ct = default);
    Task<NotificationResult<TestDeviceResponse>> SendPlatformTestAsync(
        TestDeviceRequest request, CancellationToken ct = default);

    /// <summary>Platform Requests read state, per platform user.
    /// Platform plane only, and narrower than the device surface:
    /// the caller must hold platform.subscriptions.manage (the same
    /// permission that gates the platform Requests/subscriptions
    /// surface the keys point at) — re-checked in-layer, endpoint
    /// authorization is never the only leg. The user id comes from
    /// the authenticated claims only; no request shape carries one.</summary>
    Task<NotificationResult<PlatformNotificationReadStateResponse>>
        GetPlatformNotificationReadStateAsync(CancellationToken ct = default);
    Task<NotificationResult<PlatformNotificationReadStateResponse>>
        MarkPlatformNotificationReadAsync(
            MarkPlatformNotificationReadRequest request, CancellationToken ct = default);
    Task<NotificationResult<PlatformNotificationReadStateResponse>>
        MarkAllPlatformNotificationsReadAsync(
            MarkAllPlatformNotificationsReadRequest request, CancellationToken ct = default);

    /// <summary>Trusted system callers only (Integration lifecycle
    /// bridges): revoke every active binding of a user, optionally
    /// narrowed to one tenant. Idempotent. Eligibility rechecks
    /// already stop sends to removed members; this also kills the
    /// binding so a shared device stops buzzing immediately.</summary>
    Task RevokeUserDevicesAsync(Guid userId, Guid? tenantId = null, CancellationToken ct = default);
}

/// <summary>Ledger raise seam for events with no inbox to scan
/// (security, platform_ops). Trusted internal callers only; never
/// throws into auth/billing paths — failure is logged by kind only.
/// MVP ships the ledger, preference and fan-out for these kinds;
/// the raise sites themselves are Phase 2 (security) / Phase 3
/// (platform_ops) and are deliberately not wired yet. DedupeKey makes
/// a repeated raise one ledger event; the key MUST name its scope —
/// it must contain the tenant id in "N" format (the platform
/// sentinel id on the platform plane) and, when SubjectUserId is
/// set, the subject id in "N" format too — because the unique key
/// is (Source, DedupeKey) and an unscoped key would let one
/// tenant's/user's raise swallow another's. A key that does not
/// name both is refused. SubjectUserId is the account holder for
/// security kinds (own devices only); null for platform_ops kinds
/// (permission-keyed recipients).</summary>
public interface INotificationEventRaiser
{
    Task RaiseAsync(string scope, Guid? tenantId, string kind,
        Guid? subjectUserId, string dedupeKey, CancellationToken ct = default);
}

/// <summary>Permanent tenant deletion purge. Trusted system callers
/// only; idempotent. All tenant-scope rows (devices, events,
/// deliveries, preferences, reads) are deleted; platform rows and
/// source cursors are unaffected.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
