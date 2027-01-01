using CoreKit.Access.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Notifications.Services;

/// <summary>
/// Platform Requests read state: which payment / plan-change
/// requests THIS platform operator has already seen, synced across
/// their devices (the client-local set it replaces could not).
///
/// Authorization is narrower than the device surface: membership
/// alone is not enough — the caller must hold
/// platform.subscriptions.manage, the same permission that gates
/// the platform Requests/subscriptions surface the keys point at.
/// The endpoint filter checks it first; this layer re-checks it
/// fresh (endpoint authorization is never the only leg) and only
/// then enters RLS system scope, with explicit scope/tenant/user
/// predicates on every query (FA-DB-01 check-then-scope).
///
/// The user id comes from the authenticated claims only — no
/// request shape carries one, so one operator can neither mark nor
/// read another's state. Keys are opaque request references
/// ("payment:{guid}" | "plan:{guid}"); anything else is refused
/// before it reaches the table, and the stored form is canonical
/// (lowercase prefix + lowercase "D" guid) so the same request
/// spelled with different casing is still one row.
/// </summary>
public sealed partial class NotificationsService
{
    /// <summary>Upper bound on one mark-all batch. A safety bound
    /// against unbounded writes, not a product limit: the Requests
    /// inbox a single operator can face is far smaller.</summary>
    internal const int MaxReadKeysPerBatch = 500;

    public async Task<NotificationResult<PlatformNotificationReadStateResponse>>
        GetPlatformNotificationReadStateAsync(CancellationToken ct = default)
    {
        if (await ResolvePlatformRequestsCallerAsync(ct)
            is not { } caller)
            return Forbidden<PlatformNotificationReadStateResponse>();
        using var _ = _rls?.EnterSystem();
        return NotificationResult<PlatformNotificationReadStateResponse>.Success(
            new PlatformNotificationReadStateResponse(await ReadKeysForAsync(caller, ct)));
    }

    public Task<NotificationResult<PlatformNotificationReadStateResponse>>
        MarkPlatformNotificationReadAsync(
            MarkPlatformNotificationReadRequest request, CancellationToken ct = default)
        => MarkPlatformNotificationsReadAsync(
            request?.Key is null ? null : new[] { request.Key }, ct);

    public Task<NotificationResult<PlatformNotificationReadStateResponse>>
        MarkAllPlatformNotificationsReadAsync(
            MarkAllPlatformNotificationsReadRequest request, CancellationToken ct = default)
        => MarkPlatformNotificationsReadAsync(request?.Keys, ct);

    private async Task<NotificationResult<PlatformNotificationReadStateResponse>>
        MarkPlatformNotificationsReadAsync(
            IReadOnlyList<string>? keys, CancellationToken ct)
    {
        if (await ResolvePlatformRequestsCallerAsync(ct)
            is not { } caller)
            return Forbidden<PlatformNotificationReadStateResponse>();

        // Validate the whole batch before writing anything: an
        // invalid key refuses the request atomically, never a
        // partial mark the client cannot reason about.
        if (keys is null || keys.Count > MaxReadKeysPerBatch)
            return Fail<PlatformNotificationReadStateResponse>(
                "notifications.validation",
                $"Between 0 and {MaxReadKeysPerBatch} request keys are required.");
        var canonical = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!TryCanonicalizeRequestKey(key, out var normalized))
                return NotificationResult<PlatformNotificationReadStateResponse>.Fail(
                    "notifications.validation",
                    "A request key must look like payment:{id} or plan:{id}.",
                    400,
                    new[] { new NotificationFieldError("key",
                        "A request key must look like payment:{id} or plan:{id}.") });
            canonical.Add(normalized);
        }

        using var _ = _rls?.EnterSystem();
        if (canonical.Count > 0)
        {
            var existing = await _db.PlatformReads.IgnoreQueryFilters()
                .Where(x => x.Scope == caller.Scope && x.TenantId == caller.TenantId
                    && x.UserId == caller.UserId && canonical.Contains(x.NotificationKey))
                .Select(x => x.NotificationKey)
                .ToListAsync(ct);
            var now = UtcNow;
            foreach (var key in canonical.Except(existing, StringComparer.Ordinal))
            {
                _db.PlatformReads.Add(new PlatformNotificationRead
                {
                    UserId = caller.UserId,
                    NotificationKey = key,
                    Scope = caller.Scope,
                    TenantId = caller.TenantId,
                    ReadAtUtc = now,
                });
            }
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Idempotency under concurrency: a parallel request
                // for the same operator inserted some of these keys
                // first and the (UserId, NotificationKey) PK refused
                // the duplicate. That is the desired end state, not
                // an error — but only claim it if every key is now
                // actually present; anything else is a real failure.
                _db.ChangeTracker.Clear();
                var present = await _db.PlatformReads.IgnoreQueryFilters()
                    .Where(x => x.Scope == caller.Scope && x.TenantId == caller.TenantId
                        && x.UserId == caller.UserId && canonical.Contains(x.NotificationKey))
                    .Select(x => x.NotificationKey)
                    .ToListAsync(ct);
                if (!canonical.SetEquals(present))
                    throw;
            }
        }
        return NotificationResult<PlatformNotificationReadStateResponse>.Success(
            new PlatformNotificationReadStateResponse(await ReadKeysForAsync(caller, ct)));
    }

    /// <summary>The caller's full read-key set, stable order. Only
    /// ever the caller's own rows: scope, sentinel tenant and user
    /// are all named explicitly.</summary>
    private async Task<IReadOnlyList<string>> ReadKeysForAsync(
        CallerScope caller, CancellationToken ct)
        => await _db.PlatformReads.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Scope == caller.Scope && x.TenantId == caller.TenantId
                && x.UserId == caller.UserId)
            .OrderBy(x => x.NotificationKey)
            .Select(x => x.NotificationKey)
            .ToListAsync(ct);

    /// <summary>Platform caller holding the Requests permission, or
    /// null (answered as the uniform forbidden). Fresh access, so a
    /// revoked permission stops working immediately.</summary>
    private async Task<CallerScope?> ResolvePlatformRequestsCallerAsync(
        CancellationToken ct)
    {
        if (ActorId is not { } userId) return null;
        if (!await _resolver.HasPlatformPermissionAsync(
                userId, NotificationPermissionNames.PlatformSubscriptionsManage, ct))
            return null;
        return new CallerScope(
            NotificationScopes.Platform, AccessScope.PlatformId, userId);
    }

    /// <summary>Canonical form of an opaque request key, or false.
    /// Exactly "payment:" or "plan:" (lowercase) followed by a
    /// 36-character hyphenated guid; total length is therefore
    /// bounded (41–44) well inside the 64-char column. Empty guid
    /// is not a request. Surrounding whitespace is refused, not
    /// trimmed — the client sends machine keys, and silently
    /// accepting near-misses hides client bugs.</summary>
    internal static bool TryCanonicalizeRequestKey(string? key, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrEmpty(key) || key.Length > 64) return false;
        var separator = key.IndexOf(':');
        if (separator <= 0) return false;
        var prefix = key[..separator];
        if (prefix is not ("payment" or "plan")) return false;
        var idPart = key[(separator + 1)..];
        if (idPart.Length != 36
            || !Guid.TryParseExact(idPart, "D", out var id)
            || id == Guid.Empty)
            return false;
        canonical = $"{prefix}:{id:D}";
        return true;
    }
}
