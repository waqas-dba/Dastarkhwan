using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using CoreKit.Access.Constants;
using CoreKit.Access.Entities;
using CoreKit.Access.Persistence;
using CoreKit.Access.Validation;
using FluentValidation;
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
    private readonly IValidator<AddPlatformMemberRequest> _addMemberValidator;
    private readonly IRlsSystemScope? _rls;

    public PlatformMembershipService(
        AccessDbContext db,
        IAccessUnitOfWork unitOfWork,
        IAccessAuditRecorder audit,
        IAccessCurrentUser actor,
        IAccessCache cache,
        TimeProvider time,
        AccessGuard guard,
        IAccessAssignmentRepository assignments,
        IAccessUserDirectory? users = null,
        IValidator<AddPlatformMemberRequest>? addMemberValidator = null,
        IRlsSystemScope? rls = null)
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
        // Optional so hand-built instances (tools, tests) keep working; production
        // composition supplies the registered validator (AddAccess).
        _addMemberValidator = addMemberValidator ?? new AddPlatformMemberRequestValidator();
        _rls = rls;
    }

    public Task<PlatformMemberResult> AddMemberAsync(Guid userId, CancellationToken ct = default)
        => AddMemberCoreAsync(userId, provenanceVerified: false, ct);

    public Task<PlatformMemberResult> AddMemberWithVerifiedProvenanceAsync(
        Guid userId, CancellationToken ct = default)
        => AddMemberCoreAsync(userId, provenanceVerified: true, ct);

    private async Task<PlatformMemberResult> AddMemberCoreAsync(
        Guid userId, bool provenanceVerified, CancellationToken ct)
    {
        // Shape validation (FluentValidation Stage 4): AddPlatformMemberRequestValidator
        // lifts this method's former empty-user-id check verbatim — same position
        // (before the authorization guard below), same kind, code and message. The
        // service receives only the unwrapped id (the endpoint binds the request
        // type), so the request is reconstituted for the validator.
        var validation = await _addMemberValidator.ValidateAsync(
            new AddPlatformMemberRequest { UserId = userId }, ct);
        if (!validation.IsValid)
            return new PlatformMemberResult(false, AccessErrors.Validation(validation));
        var guardResult = await _guard.RequirePlatformScopePermissionAsync(AccessPermissionNames.PlatformMembersManage, ct);
        if (guardResult.IsFailure)
            return PlatformMemberResult.Fail(guardResult.Error!.Kind, guardResult.Error!.Code, guardResult.Error!.Message);

        // FA-DB-01 must-fix, members-manage leg: the Access tables'
        // app.platform_scope policy leg is SELECT-only, so the member
        // write below must not rely on it. platform.members.manage is
        // proven above; enter system scope for the write (the endpoint
        // filter already does this on the HTTP path — this keeps the
        // service correct on any composition path). No-op while RLS is
        // disabled.
        using var system = _rls?.EnterSystem();
        if (_users is not null && !await _users.IsActiveUserAsync(userId, ct))
            return PlatformMemberResult.Fail(AccessErrorKind.Validation, "validation.failed", "The user does not exist or is not active.");

        var existing = await _db.PlatformMembers
            .FirstOrDefaultAsync(m => m.UserId == userId && m.PlatformId == AccessScope.PlatformId, ct);
        // REV-R2-01: re-adding a current member grants nothing new and
        // stays idempotent; a NEW grant (first add or reactivation of a
        // revoked membership) must pass the provenance guard, so the
        // fragment endpoint cannot hand platform access to a pending
        // D-154 employee or an unconfirmed non-member account. No
        // directory wired = standalone Access with no Identity
        // provenance to check (previous behaviour, as with the active
        // check above). The orchestrated staff-create path verifies
        // provenance itself and uses the verified leg.
        if (!provenanceVerified && _users is not null
            && existing is not { RevokedAt: null }
            && !await _users.CanReceivePlatformGrantAsync(userId, isExistingMember: false, ct))
            return PlatformMemberResult.Fail(AccessErrorKind.Conflict, "conflict",
                "This account cannot be given platform access yet. It may be a pending " +
                "employee account, or its email is not verified. Ask the person to finish " +
                "activation or verify their email first, then add them as staff.");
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

        // FA-DB-01 must-fix, members-manage leg: see AddMemberCoreAsync —
        // platform_scope is SELECT-only on the Access tables; the revoke
        // write runs in system scope after members-manage is proven.
        using var system = _rls?.EnterSystem();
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
                if (await AccessPlatformInvariants.IsSoleAdministratorAsync(_assignments, userId, _users, innerCt))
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

    public async Task<IReadOnlyList<PlatformMemberDto>> ListMembersAsync(
        bool includeRevoked = false, CancellationToken ct = default)
    {
        var query = _db.PlatformMembers.AsNoTracking()
            .Where(m => m.PlatformId == AccessScope.PlatformId);
        if (!includeRevoked)
            query = query.Where(m => m.RevokedAt == null);
        var rows = await query
            .OrderBy(m => m.JoinedAt).ThenBy(m => m.UserId)
            .ToListAsync(ct);
        return rows.Select(m => new PlatformMemberDto
        {
            UserId = m.UserId,
            PlatformId = m.PlatformId,
            MembershipGeneration = m.MembershipGeneration,
            JoinedAt = m.JoinedAt,
            RevokedAt = m.RevokedAt
        }).ToList();
    }

    private async Task<long> NextGenerationAsync(CancellationToken ct)
    {
        var max = await _db.PlatformMembers
            .Where(m => m.PlatformId == AccessScope.PlatformId)
            .MaxAsync(m => (long?)m.MembershipGeneration, ct);
        return (max ?? 0L) + 1L;
    }
}
