using CoreKit.Access.Abstractions;
using CoreKit.Access.Abstractions;
using CoreKit.Access.Constants;
using CoreKit.Access.Entities;
using CoreKit.Access.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Access.Services;

internal sealed class PlatformMembershipService : IPlatformMembershipService
{
    private readonly AccessDbContext _db;
    private readonly IAccessUnitOfWork _unitOfWork;
    private readonly IAccessAuditRecorder _audit;
    private readonly IAccessCurrentUser _actor;
    private readonly IAccessCache _cache;
    private readonly TimeProvider _time;
    private readonly AccessGuard _guard;
    private readonly IAccessAssignmentRepository _assignments;
    private readonly IAccessUserDirectory? _users;

    public PlatformMembershipService(
        AccessDbContext db,
        IAccessUnitOfWork unitOfWork,
        IAccessAuditRecorder audit,
        IAccessCurrentUser actor,
        IAccessCache cache,
        TimeProvider time,
        AccessGuard guard,
        IAccessAssignmentRepository assignments,
        IAccessUserDirectory? users = null)
    {
        _db = db;
        _unitOfWork = unitOfWork;
        _audit = audit;
        _actor = actor;
        _cache = cache;
        _time = time;
        _guard = guard;
        _assignments = assignments;
        _users = users;
    }

    public async Task<PlatformMemberResult> AddMemberAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return PlatformMemberResult.Fail(AccessErrorKind.Validation, "validation.failed", "A user id is required.");
        var guardResult = await _guard.RequirePlatformScopePermissionAsync(AccessPermissionNames.PlatformMembersManage, ct);
        if (guardResult.IsFailure)
            return PlatformMemberResult.Fail(guardResult.Error!.Kind, guardResult.Error!.Code, guardResult.Error!.Message);

        if (_users is not null && !await _users.IsActiveUserAsync(userId, ct))
            return PlatformMemberResult.Fail(AccessErrorKind.Validation, "validation.failed", "The user does not exist or is not active.");

        var existing = await _db.PlatformMembers
            .FirstOrDefaultAsync(m => m.UserId == userId && m.PlatformId == AccessScope.PlatformId, ct);
        var now = _time.GetUtcNow().UtcDateTime;
        if (existing is not null)
        {
            if (existing.RevokedAt is null)
                return PlatformMemberResult.Ok();
            existing.RevokedAt = null;
            existing.MembershipGeneration++;
            existing.JoinedAt = now;
        }
        else
        {
            var generation = await NextGenerationAsync(ct);
            _db.PlatformMembers.Add(new AccessPlatformMember
            {
                UserId = userId,
                PlatformId = AccessScope.PlatformId,
                MembershipGeneration = generation,
                JoinedAt = now,
                RevokedAt = null
            });
        }
        _audit.Record(AccessScope.ForPlatform(AccessScope.PlatformId),
            AccessAuditActions.MemberAdded, $"user: {userId}");
        _unitOfWork.StageCacheInvalidation(AccessScope.PlatformType, AccessScope.PlatformId, userId);
        if ((await _unitOfWork.SaveAsync(ct)).ToError() is { } saveError)
        {
            if (saveError.Kind == AccessErrorKind.Conflict)
            {
                var raced = await _db.PlatformMembers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(m => m.UserId == userId && m.PlatformId == AccessScope.PlatformId, ct);
                if (raced is not null && raced.RevokedAt is null)
                {
                    _cache.InvalidateUser(AccessScope.ForPlatform(AccessScope.PlatformId), userId);
                    return PlatformMemberResult.Ok();
                }
            }
            return PlatformMemberResult.Fail(saveError.Kind, saveError.Code, saveError.Message);
        }
        _cache.InvalidateUser(AccessScope.ForPlatform(AccessScope.PlatformId), userId);
        return PlatformMemberResult.Ok();
    }

    public async Task<PlatformMemberResult> RevokeMemberAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return PlatformMemberResult.Fail(AccessErrorKind.Validation, "validation.failed", "A user id is required.");
        var guardResult = await _guard.RequirePlatformScopePermissionAsync(AccessPermissionNames.PlatformMembersManage, ct);
        if (guardResult.IsFailure)
            return PlatformMemberResult.Fail(guardResult.Error!.Kind, guardResult.Error!.Code, guardResult.Error!.Message);

        var nothingToRevoke = false;
        var lastAdministrator = false;
        var outcome = await _unitOfWork.SaveWithAdvisoryLockAsync(
            AccessPlatformInvariants.AdministratorsLockKey,
            async innerCt =>
            {
                nothingToRevoke = false;
                lastAdministrator = false;
                var existing = await _db.PlatformMembers
                    .FirstOrDefaultAsync(m => m.UserId == userId && m.PlatformId == AccessScope.PlatformId, innerCt);
                if (existing is not null)
                    await _db.Entry(existing).ReloadAsync(innerCt);
                if (existing is null || existing.RevokedAt is not null)
                {
                    nothingToRevoke = true;
                    return;
                }
                if (await AccessPlatformInvariants.IsSoleAdministratorAsync(_assignments, userId, innerCt))
                {
                    lastAdministrator = true;
                    return;
                }
                existing.RevokedAt = _time.GetUtcNow().UtcDateTime;
                existing.MembershipGeneration++;
                _audit.Record(AccessScope.ForPlatform(AccessScope.PlatformId),
                    AccessAuditActions.MemberRevoked, $"user: {userId}");
                _unitOfWork.StageCacheInvalidation(
                    AccessScope.PlatformType, AccessScope.PlatformId, userId);
            },
            ct);

        if (lastAdministrator)
            return PlatformMemberResult.Fail(
                AccessErrorKind.Conflict, "conflict", "The last platform administrator cannot be revoked.");
        if (nothingToRevoke)
            return PlatformMemberResult.Ok();
        if (outcome.ToError() is { } saveError)
            return PlatformMemberResult.Fail(saveError.Kind, saveError.Code, saveError.Message);
        _cache.InvalidateUser(AccessScope.ForPlatform(AccessScope.PlatformId), userId);
        return PlatformMemberResult.Ok();
    }

    public async Task<bool> IsMemberAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;
        return await _db.PlatformMembers
            .AnyAsync(m => m.UserId == userId && m.PlatformId == AccessScope.PlatformId && m.RevokedAt == null, ct);
    }

    private async Task<long> NextGenerationAsync(CancellationToken ct)
    {
        var max = await _db.PlatformMembers
            .Where(m => m.PlatformId == AccessScope.PlatformId)
            .MaxAsync(m => (long?)m.MembershipGeneration, ct);
        return (max ?? 0L) + 1L;
    }
}
