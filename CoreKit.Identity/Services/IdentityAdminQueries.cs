using CoreKit.Identity.Common;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Models;
using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Identity.Services;

/// <summary>
/// T4-05/T4-03 read queries over Identity's own tables: the audit trail
/// read (gated on ReadUsers, like UserService.ListAsync) and the batch
/// staff summary the Integration composition enriches member lists with
/// (unguarded, caller gates — see IPlatformStaffDirectory).
/// </summary>
public sealed class IdentityAdminQueries : IIdentityAuditLog, IPlatformStaffDirectory
{
    private readonly IdentityDbContext _db;
    private readonly IIdentityAdminAuthorizer _authorizer;

    public IdentityAdminQueries(IdentityDbContext db, IIdentityAdminAuthorizer authorizer)
    {
        _db = db;
        _authorizer = authorizer;
    }

    public async Task<IdentityResult<PagedResult<IdentityAuditEntryDto>>> ListAsync(
        int page = 1, int pageSize = 50,
        Guid? userId = null, string? eventType = null,
        CancellationToken ct = default)
    {
        if (!await _authorizer.IsAllowedAsync(IdentityAdminOperation.ReadUsers, ct))
            return IdentityErrors.AccessDenied("You cannot view the identity audit trail.");

        var safePage = Math.Max(page, 1);
        var safeSize = Math.Clamp(pageSize, 1, 200);

        var query = _db.IdentityAuditLogs.AsNoTracking();
        if (userId is { } id && id != Guid.Empty)
            query = query.Where(e => e.UserId == id);
        var type = eventType?.Trim();
        if (!string.IsNullOrEmpty(type))
            query = query.Where(e => e.EventType == type);

        var totalCount = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(e => e.CreatedAtUtc).ThenByDescending(e => e.Id)
            .Skip((safePage - 1) * safeSize).Take(safeSize)
            .ToListAsync(ct);

        // B9 (UX-048): plain names for the account each event is about
        // and for the acting administrator ("actor:{id}" in Detail) —
        // one batch read over this page's ids, in-module.
        var nameIds = rows.Where(e => e.UserId is not null).Select(e => e.UserId!.Value)
            .Concat(rows.Select(e => ParseActorId(e.AttemptedIdentifier))
                .Where(id => id is not null).Select(id => id!.Value))
            .Distinct().ToList();
        var names = nameIds.Count == 0
            ? new Dictionary<Guid, (string? DisplayName, string? Email)>()
            : (await _db.Users.AsNoTracking()
                .Where(u => nameIds.Contains(u.Id))
                .Select(u => new { u.Id, u.DisplayName, u.Email })
                .ToListAsync(ct))
                .ToDictionary(u => u.Id, u => (u.DisplayName, u.Email));

        return Common.IdentityResult.Success(new PagedResult<IdentityAuditEntryDto>
        {
            Items = rows.Select(e =>
            {
                var actorId = ParseActorId(e.AttemptedIdentifier);
                return new IdentityAuditEntryDto
                {
                    Id = e.Id,
                    EventType = e.EventType,
                    UserId = e.UserId,
                    UserDisplayName = e.UserId is { } uid && names.TryGetValue(uid, out var user)
                        ? user.DisplayName : null,
                    UserEmail = e.UserId is { } uid2 && names.TryGetValue(uid2, out var user2)
                        ? user2.Email : null,
                    ActorDisplayName = actorId is { } aid && names.TryGetValue(aid, out var actor)
                        ? actor.DisplayName ?? actor.Email : null,
                    Detail = e.AttemptedIdentifier,
                    OccurredAtUtc = e.CreatedAtUtc
                };
            }).ToList(),
            Page = safePage,
            PageSize = safeSize,
            TotalCount = totalCount
        });
    }

    private static Guid? ParseActorId(string? detail)
        => detail is not null
           && detail.StartsWith("actor:", StringComparison.Ordinal)
           && Guid.TryParse(detail.AsSpan(6), out var id)
            ? id
            : null;

    public async Task<IReadOnlyDictionary<Guid, PlatformStaffUserSummary>> GetSummariesAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        var ids = userIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, PlatformStaffUserSummary>();
        var rows = await _db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new PlatformStaffUserSummary(
                u.Id, u.DisplayName, u.Email, u.Mobile,
                u.IsActive, u.EmailConfirmed, u.PlatformTotpEnabled,
                u.MustChangePassword, false))
            .ToListAsync(ct);
        // REV-R2-01: open D-154 activation tokens (unused + unrevoked)
        // in one batch query, for the staff roll-forward guard.
        var openTokenUserIds = (await _db.AccountActivationTokens.AsNoTracking()
                .Where(t => ids.Contains(t.UserId)
                    && t.UsedAt == null && t.RevokedAt == null)
                .Select(t => t.UserId).Distinct().ToListAsync(ct))
            .ToHashSet();
        return rows.ToDictionary(r => r.UserId,
            r => openTokenUserIds.Contains(r.UserId)
                ? r with { HasOpenActivationToken = true }
                : r);
    }
}
