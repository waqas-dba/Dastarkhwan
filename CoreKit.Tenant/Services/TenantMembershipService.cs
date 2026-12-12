using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Events;
using CoreKit.Tenant.Persistence;
using CoreKit.Tenant.Validation;
using FluentValidation;

namespace CoreKit.Tenant.Services;

public sealed class TenantMembershipService : ITenantMembershipService
{
    // Per-tenant advisory lock key: the tenant id MUST be interpolated per call. Passing the
    // literal template would hash the same string for every tenant and serialize all
    // membership mutations platform-wide (verified defect: the const was used verbatim).
    private static string TenantOwnershipLockKey(Guid tenantId) => $"tenant.ownership:{tenantId:N}";

    private readonly ITenantRepository _tenants;
    private readonly ITenantMemberRepository _members;
    private readonly ITenantAuditRecorder _audit;
    private readonly ITenantUnitOfWork _unitOfWork;
    private readonly ITenantEventPublisher _events;
    private readonly TenantAccessGuard _guard;
    private readonly ITenantPlatformAccess _platform;
    private readonly ITenantActor _actor;
    private readonly ITenantPermissionChecker _permissions;
    private readonly TimeProvider _time;
    private readonly ITenantMembershipCache _membershipCache;
    private readonly ITenantOutbox _outbox;
    private readonly IOwnerUserValidator? _ownerUserValidator;
    private readonly IValidator<AddTenantMemberRequest> _addMemberValidator;
    private readonly IValidator<SetTenantOwnerRequest> _setOwnerValidator;
    private readonly IRlsSystemScope? _rls;

    public TenantMembershipService(
        ITenantRepository tenants,
        ITenantMemberRepository members,
        ITenantAuditRecorder audit,
        ITenantUnitOfWork unitOfWork,
        ITenantEventPublisher events,
        TenantAccessGuard guard,
        ITenantPlatformAccess platform,
        ITenantActor actor,
        ITenantPermissionChecker permissions,
        TimeProvider time,
        ITenantMembershipCache membershipCache,
        ITenantOutbox outbox,
        IOwnerUserValidator? ownerUserValidator = null,
        IValidator<AddTenantMemberRequest>? addMemberValidator = null,
        IValidator<SetTenantOwnerRequest>? setOwnerValidator = null,
        IRlsSystemScope? rls = null)
    {
        _tenants = tenants;
        _members = members;
        _audit = audit;
        _unitOfWork = unitOfWork;
        _events = events;
        _guard = guard;
        _platform = platform;
        _actor = actor;
        _permissions = permissions;
        _time = time;
        _membershipCache = membershipCache;
        _outbox = outbox;
        _ownerUserValidator = ownerUserValidator;
        // Optional so hand-built instances (tools, tests) keep working; production
        // composition supplies the registered validators (AddTenant).
        _addMemberValidator = addMemberValidator ?? new AddTenantMemberRequestValidator();
        _setOwnerValidator = setOwnerValidator ?? new SetTenantOwnerRequestValidator();
        // Optional, the IRlsSystemScope pattern: null (and a no-op) while RLS
        // is disabled, so the service constructs and runs identically.
        _rls = rls;
    }

    public async Task<TenantResult<IReadOnlyList<TenantMemberDto>>> ListMembersAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (await _guard.EnsureCanAccessAsync(tenantId, ct) is { } denied)
            return denied;
        if (!await _permissions.HasPermissionAsync(TenantPermissionNames.MembersRead, ct))
            return TenantErrors.Forbidden(TenantPermissionNames.MembersRead);
        if (await _tenants.FindByIdAsync(tenantId, ct) is null)
            return TenantErrors.NotFound("Tenant");
        var members = await _members.ListAsync(tenantId, ct);
        return TenantResult.Success<IReadOnlyList<TenantMemberDto>>(members.Select(m => TenantMapper.ToDto(m)).ToList());
    }

    public async Task<TenantResult<TenantMemberDto>> AddMemberAsync(
        Guid tenantId, AddTenantMemberRequest request, CancellationToken ct = default)
    {
        if (await _guard.EnsureCanAccessAsync(tenantId, ct) is { } denied)
            return denied;
        if (!await _permissions.HasFreshPermissionAsync(TenantPermissionNames.MembersManage, ct))
            return TenantErrors.Forbidden(TenantPermissionNames.MembersManage);
        if (request.IsOwner)
        {
            if (_actor.UserId is null || _actor.UserId == Guid.Empty)
                return TenantErrors.Forbidden("An identified actor is required to assign ownership.");
            if (_actor.UserId == request.UserId)
                return TenantErrors.Forbidden("You cannot promote yourself to owner.");
            if (!await _platform.IsGrantedAsync(ct))
            {
                var caller = await _members.FindAsync(tenantId, _actor.UserId.Value, ct);
                if (caller is null || !caller.IsOwner)
                    return TenantErrors.Forbidden("Only a tenant owner or platform administrator can assign ownership.");
            }
        }
        // Shape validation (FluentValidation Stage 4) at exactly the position the
        // manual check occupied: AFTER the ownership-authorization block above
        // (actor identified, no self-promotion, owner-or-platform) — only the
        // shape operand migrated to AddTenantMemberRequestValidator; every
        // authorization operand stayed verbatim in this service.
        var validation = await _addMemberValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return TenantErrors.Validation(validation.Errors[0].ErrorMessage);
        if (_ownerUserValidator is not null
            && !await _ownerUserValidator.ValidateOwnerUserAsync(request.UserId, ct))
            return TenantErrors.UserNotEligible;
        TenantMember? member = null;
        string? eventType = null;
        var result = await _unitOfWork.ExecuteWithAdvisoryLockAsync(
            TenantOwnershipLockKey(tenantId),
            async innerCt =>
            {
                var tenant = await _tenants.FindForUpdateAsync(tenantId, innerCt);
                if (tenant is null)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.NotFound("Tenant")), false);
                if (tenant.Status == TenantStatus.Archived)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.ArchivedReadOnly), false);
                var now = Now();
                if (await _members.FindIncludingRemovedAsync(tenantId, request.UserId, innerCt) is { } existing)
                {
                    if (existing.RemovedAt is null)
                        return (TenantResult.Failure<TenantMemberDto>(TenantErrors.Conflict("The user is already a member of this tenant.")), false);
                    existing.RemovedAt = null;
                    existing.SuspendedAt = null;
                    existing.MembershipGeneration++;
                    existing.JoinedAt = now;
                    existing.IsOwner = request.IsOwner;
                    existing.IsDefault = !await _members.HasDefaultAsync(request.UserId, innerCt);
                    member = existing;
                    eventType = TenantOutboxEventTypes.MemberReactivated;
                }
                else
                {
                    var memberEntity = new TenantMember
                    {
                        TenantId = tenantId,
                        UserId = request.UserId,
                        IsOwner = request.IsOwner,
                        IsDefault = !await _members.HasDefaultAsync(request.UserId, innerCt),
                        JoinedAt = now,
                        MembershipGeneration = 1
                    };
                    _members.Add(memberEntity);
                    member = memberEntity;
                    eventType = TenantOutboxEventTypes.MemberAdded;
                }
                _audit.Record(tenantId, TenantAuditActions.MemberAdded, request.IsOwner ? $"user: {request.UserId}; owner" : $"user: {request.UserId}");
                _outbox.StageMembershipEvent(tenant, eventType, member, now);
                if ((await _unitOfWork.SaveAsync(innerCt)).ToError() is { } saveError)
                    return (TenantResult.Failure<TenantMemberDto>(saveError), false);
                return (TenantResult.Success(TenantMapper.ToDto(member)), true);
            },
            ct);

        if (result.IsFailure)
            return result;

        _membershipCache.Invalidate(tenantId, member!.UserId);
        await _events.PublishAsync(new TenantMemberAddedEvent(tenantId, member.UserId, member.IsOwner, member.JoinedAt), ct);
        return result;
    }


    // D-154 trusted employee paths. The Integration orchestration
    // authorizes the actor (tenant or branch level) before calling;
    // these methods enforce only state invariants (archived tenant,
    // last owner, self, suspended state) and keep audit/outbox/cache/
    // event discipline identical to the guarded paths.
    public async Task<TenantResult<TenantMemberDto>> AddEmployeeMemberTrustedAsync(
        Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return TenantErrors.Validation("A user id is required.");
        TenantMember? member = null;
        var added = false;
        var result = await _unitOfWork.ExecuteWithAdvisoryLockAsync(
            TenantOwnershipLockKey(tenantId),
            async innerCt =>
            {
                var tenant = await _tenants.FindForUpdateAsync(tenantId, innerCt);
                if (tenant is null)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.NotFound("Tenant")), false);
                if (tenant.Status == TenantStatus.Archived)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.ArchivedReadOnly), false);
                var now = Now();
                string eventType;
                if (await _members.FindIncludingRemovedAsync(tenantId, userId, innerCt) is { } existing)
                {
                    if (existing.RemovedAt is null)
                    {
                        if (existing.SuspendedAt is not null)
                            return (TenantResult.Failure<TenantMemberDto>(TenantErrors.EmployeeSuspended), false);
                        member = existing;
                        // Idempotent retry of a resumable create: already a
                        // member, nothing to write or publish.
                        return (TenantResult.Success(TenantMapper.ToDto(existing)), false);
                    }
                    existing.RemovedAt = null;
                    existing.SuspendedAt = null;
                    existing.MembershipGeneration++;
                    existing.JoinedAt = now;
                    existing.IsOwner = false;
                    existing.IsDefault = !await _members.HasDefaultAsync(userId, innerCt);
                    member = existing;
                    eventType = TenantOutboxEventTypes.MemberReactivated;
                }
                else
                {
                    var entity = new TenantMember
                    {
                        TenantId = tenantId, UserId = userId, IsOwner = false,
                        IsDefault = !await _members.HasDefaultAsync(userId, innerCt),
                        JoinedAt = now, MembershipGeneration = 1
                    };
                    _members.Add(entity);
                    member = entity;
                    eventType = TenantOutboxEventTypes.MemberAdded;
                }
                _audit.Record(tenantId, TenantAuditActions.MemberAdded, $"user: {userId}; employee");
                _outbox.StageMembershipEvent(tenant, eventType, member, now);
                if ((await _unitOfWork.SaveAsync(innerCt)).ToError() is { } saveError)
                    return (TenantResult.Failure<TenantMemberDto>(saveError), false);
                added = true;
                return (TenantResult.Success(TenantMapper.ToDto(member)), true);
            }, ct);
        if (result.IsFailure || !added)
            return result;
        _membershipCache.Invalidate(tenantId, userId);
        await _events.PublishAsync(
            new TenantMemberAddedEvent(tenantId, userId, false, member!.JoinedAt), ct);
        return result;
    }

    public async Task<TenantResult> SuspendEmployeeTrustedAsync(
        Guid tenantId, Guid userId, Guid actorUserId, CancellationToken ct = default)
    {
        if (actorUserId == userId)
            return new TenantError(TenantErrorKind.Forbidden, "employee.self_deactivate",
                "You cannot deactivate yourself.");
        DateTime suspendedAt = default;
        var result = await _unitOfWork.ExecuteWithAdvisoryLockAsync(
            TenantOwnershipLockKey(tenantId),
            async innerCt =>
            {
                var tenant = await _tenants.FindForUpdateAsync(tenantId, innerCt);
                if (tenant is null)
                    return (TenantResult.Failure(TenantErrors.NotFound("Tenant")), false);
                if (tenant.Status == TenantStatus.Archived)
                    return (TenantResult.Failure(TenantErrors.ArchivedReadOnly), false);
                var member = await _members.FindForUpdateAsync(tenantId, userId, innerCt);
                if (member is null)
                    return (TenantResult.Failure(TenantErrors.NotFound("Member")), false);
                if (member.SuspendedAt is not null)
                    return (TenantResult.Success(), false);
                if (member.IsOwner && await _members.CountOwnersAsync(tenantId, innerCt) <= 1)
                    return (TenantResult.Failure(new TenantError(TenantErrorKind.Conflict,
                        "employee.last_owner", "The last owner cannot be deactivated.")), false);
                suspendedAt = Now();
                member.SuspendedAt = suspendedAt;
                member.IsDefault = false;
                // Generation bump makes every existing assignment inert
                // even if the cleanup handler below fails; the handler
                // then deletes tenant+branch assignments (seat released).
                member.MembershipGeneration++;
                _audit.Record(tenantId, TenantAuditActions.MemberSuspended, $"user: {userId}");
                _outbox.StageMembershipEvent(tenant, TenantOutboxEventTypes.MemberSuspended, member, suspendedAt);
                if ((await _unitOfWork.SaveAsync(innerCt)).ToError() is { } saveError)
                    return (TenantResult.Failure(saveError), false);
                return (TenantResult.Success(), true);
            }, ct);
        if (result.IsFailure || suspendedAt == default)
            return result;
        _membershipCache.Invalidate(tenantId, userId);
        // Access-revocation signal: the existing handler deletes tenant
        // and branch assignments and invalidates Access caches. The
        // membership row itself stays (suspended, not removed).
        await _events.PublishAsync(new TenantMemberRemovedEvent(tenantId, userId, suspendedAt), ct);
        return TenantResult.Success();
    }

    public async Task<TenantResult> ReactivateEmployeeTrustedAsync(
        Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        DateTime now = default;
        var wasOwner = false;
        var result = await _unitOfWork.ExecuteWithAdvisoryLockAsync(
            TenantOwnershipLockKey(tenantId),
            async innerCt =>
            {
                var tenant = await _tenants.FindForUpdateAsync(tenantId, innerCt);
                if (tenant is null)
                    return (TenantResult.Failure(TenantErrors.NotFound("Tenant")), false);
                if (tenant.Status == TenantStatus.Archived)
                    return (TenantResult.Failure(TenantErrors.ArchivedReadOnly), false);
                var member = await _members.FindForUpdateAsync(tenantId, userId, innerCt);
                if (member is null)
                    return (TenantResult.Failure(TenantErrors.NotFound("Member")), false);
                if (member.SuspendedAt is null)
                    return (TenantResult.Success(), false);
                now = Now();
                wasOwner = member.IsOwner;
                member.SuspendedAt = null;
                // Bump again so no pre-suspend assignment can revive;
                // a manager reassigns branch roles (seat re-checked then).
                member.MembershipGeneration++;
                _audit.Record(tenantId, TenantAuditActions.MemberReactivated, $"user: {userId}");
                _outbox.StageMembershipEvent(tenant, TenantOutboxEventTypes.MemberReactivated, member, now);
                if ((await _unitOfWork.SaveAsync(innerCt)).ToError() is { } saveError)
                    return (TenantResult.Failure(saveError), false);
                return (TenantResult.Success(), true);
            }, ct);
        if (result.IsFailure || now == default)
            return result;
        _membershipCache.Invalidate(tenantId, userId);
        // Owner-role sync only (handler reads fresh IsOwner); branch
        // roles are deliberately not restored.
        await _events.PublishAsync(new TenantMemberAddedEvent(tenantId, userId, wasOwner, now), ct);
        return TenantResult.Success();
    }

    public async Task<TenantResult> RemoveMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        if (await _guard.EnsureCanAccessAsync(tenantId, ct) is { } denied)
            return denied;
        if (!await _permissions.HasFreshPermissionAsync(TenantPermissionNames.MembersManage, ct))
            return TenantErrors.Forbidden(TenantPermissionNames.MembersManage);

        DateTime removedAt = default;
        var result = await _unitOfWork.ExecuteWithAdvisoryLockAsync(
            TenantOwnershipLockKey(tenantId),
            async innerCt =>
            {
                var trackedTenant = await _tenants.FindForUpdateAsync(tenantId, innerCt);
                if (trackedTenant is null)
                    return (TenantResult.Failure(TenantErrors.NotFound("Tenant")), false);
                if (trackedTenant.Status == TenantStatus.Archived)
                    return (TenantResult.Failure(TenantErrors.ArchivedReadOnly), false);
                var member = await _members.FindForUpdateAsync(tenantId, userId, innerCt);
                if (member is null)
                    return (TenantResult.Failure(TenantErrors.NotFound("Member")), false);
                if (member.IsOwner)
                {
                    if (_actor.UserId is null || _actor.UserId == Guid.Empty)
                        return (TenantResult.Failure(TenantErrors.Forbidden("An identified actor is required to remove an owner.")), false);
                    if (!await _platform.IsGrantedAsync(innerCt))
                    {
                        var caller = await _members.FindAsync(tenantId, _actor.UserId.Value, innerCt);
                        if (caller is null || !caller.IsOwner)
                            return (TenantResult.Failure(TenantErrors.Forbidden("Only a tenant owner or platform administrator can remove an owner.")), false);
                    }
                    if (await _members.CountOwnersAsync(tenantId, innerCt) <= 1)
                        return (TenantResult.Failure(TenantErrors.Conflict("The last owner of a tenant cannot be removed.")), false);
                }

                var wasDefault = member.IsDefault;
                removedAt = _time.GetUtcNow().UtcDateTime;
                member.RemovedAt = removedAt;
                member.IsDefault = false;
                member.MembershipGeneration++;
                if (wasDefault)
                {
                    var next = (await _members.ListForUserForUpdateAsync(userId, innerCt))
                        .FirstOrDefault(m => m.TenantId != tenantId);
                    if (next is not null)
                        next.IsDefault = true;
                }
                _audit.Record(tenantId, TenantAuditActions.MemberRemoved, $"user: {userId}");
                _outbox.StageMembershipEvent(trackedTenant, TenantOutboxEventTypes.MemberRemoved, member, removedAt);
                if ((await _unitOfWork.SaveAsync(innerCt)).ToError() is { } saveError)
                    return (TenantResult.Failure(saveError), false);
                return (TenantResult.Success(), true);
            },
            ct);

        if (result.IsFailure)
            return result;

        _membershipCache.Invalidate(tenantId, userId);
        await _events.PublishAsync(new TenantMemberRemovedEvent(tenantId, userId, removedAt), ct);
        return TenantResult.Success();
    }

    public async Task<TenantResult<TenantMemberDto>> SetOwnerAsync(
        Guid tenantId, Guid userId, SetTenantOwnerRequest request, CancellationToken ct = default)
    {
        if (await _guard.EnsureCanAccessAsync(tenantId, ct) is { } denied)
            return denied;
        if (!await _permissions.HasFreshPermissionAsync(TenantPermissionNames.MembersManage, ct))
            return TenantErrors.Forbidden(TenantPermissionNames.MembersManage);

        // Service-boundary validation point (FluentValidation Stage 4) after the
        // guard and permission check above. The validator is deliberately
        // rule-free (see SetTenantOwnerRequestValidator): ownership authority and
        // the last-owner invariant are checked inside the lock below, verbatim.
        var validation = await _setOwnerValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return TenantErrors.Validation(validation.Errors[0].ErrorMessage);

        var changed = false;
        DateTime now = default;
        var result = await _unitOfWork.ExecuteWithAdvisoryLockAsync(
            TenantOwnershipLockKey(tenantId),
            async innerCt =>
            {
                changed = false;
                var trackedTenant = await _tenants.FindForUpdateAsync(tenantId, innerCt);
                if (trackedTenant is null)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.NotFound("Tenant")), false);
                if (trackedTenant.Status == TenantStatus.Archived)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.ArchivedReadOnly), false);
                var member = await _members.FindForUpdateAsync(tenantId, userId, innerCt);
                if (member is null)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.NotFound("Member")), false);
                if (member.IsOwner == request.IsOwner)
                    return (TenantResult.Success(TenantMapper.ToDto(member)), false);
                if (_actor.UserId is null || _actor.UserId == Guid.Empty)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.Forbidden("An identified actor is required to change ownership.")), false);
                if (request.IsOwner && _actor.UserId == userId)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.Forbidden("You cannot promote yourself to owner.")), false);
                if (!await _platform.IsGrantedAsync(innerCt))
                {
                    var caller = await _members.FindAsync(tenantId, _actor.UserId.Value, innerCt);
                    if (caller is null || !caller.IsOwner)
                        return (TenantResult.Failure<TenantMemberDto>(TenantErrors.Forbidden("Only a tenant owner or platform administrator can change ownership.")), false);
                }
                if (!request.IsOwner && await _members.CountOwnersAsync(tenantId, innerCt) <= 1)
                    return (TenantResult.Failure<TenantMemberDto>(TenantErrors.Conflict("The last owner of a tenant cannot lose ownership.")), false);

                member.IsOwner = request.IsOwner;
                now = Now();
                _audit.Record(tenantId, TenantAuditActions.OwnerChanged, $"user: {userId}; owner: {request.IsOwner}");
                _outbox.StageMembershipEvent(trackedTenant, TenantOutboxEventTypes.MemberOwnershipChanged, member, now);
                if ((await _unitOfWork.SaveAsync(innerCt)).ToError() is { } saveError)
                    return (TenantResult.Failure<TenantMemberDto>(saveError), false);
                changed = true;
                return (TenantResult.Success(TenantMapper.ToDto(member)), true);
            },
            ct);

        if (result.IsFailure || !changed)
            return result;

        _membershipCache.Invalidate(tenantId, userId);
        await _events.PublishAsync(new TenantMemberOwnershipChangedEvent(tenantId, userId, result.Value.IsOwner, now), ct);
        return result;
    }

    public async Task<TenantResult<IReadOnlyList<TenantMembershipDto>>> ListForUserAsync(Guid userId, CancellationToken ct = default)
    {
        // By-user, pre-tenant-scope read (RLS plan §5): it lists the caller's
        // OWN memberships across tenants before any tenant GUC can exist, so
        // it takes the system branch — under the tenant_isolation policy the
        // rows are otherwise invisible and the list is always empty. The
        // self-or-platform guard above still authorizes the read. No-op
        // while RLS is disabled (_rls is null then).
        using var _ = _rls?.EnterSystem();
        if (await _guard.EnsureSelfOrPlatformAsync(userId, ct) is { } denied)
            return denied;
        var memberships = await _members.ListForUserAsync(userId, ct);
        return TenantResult.Success<IReadOnlyList<TenantMembershipDto>>(
            memberships.Select(m => TenantMapper.ToMembershipDto(m)).ToList());
    }

    public async Task<TenantResult> SetDefaultTenantAsync(Guid userId, Guid tenantId, CancellationToken ct = default)
    {
        // By-user, pre-tenant-scope write (RLS plan §5): switching the
        // caller's default tenant reads and updates their OWN membership
        // rows across tenants, and writes the audit row for the target
        // tenant — none of which the tenant_isolation policy can see before
        // a tenant scope exists (the read found nothing and the save
        // violated WITH CHECK, SQLSTATE 42501). System branch, like
        // ListForUserAsync above; the self-or-platform guard still
        // authorizes the change. No-op while RLS is disabled.
        using var _ = _rls?.EnterSystem();
        if (await _guard.EnsureSelfOrPlatformAsync(userId, ct) is { } denied)
            return denied;
        var memberships = await _members.ListForUserForUpdateAsync(userId, ct);
        var target = memberships.FirstOrDefault(m => m.TenantId == tenantId);
        if (target is null)
            return TenantErrors.NotFound("Membership");
        // D-153 (A-09): never switch/default to a non-Active tenant — the
        // minted token cannot carry it, so the client would be told it
        // switched shops while its token scopes another shop.
        var tenant = await _tenants.FindByIdAsync(tenantId, ct);
        if (tenant is null)
            return TenantErrors.NotFound("Membership");
        if (tenant.Status != TenantStatus.Active)
            return TenantErrors.ForStatus(tenant.Status);
        foreach (var membership in memberships)
            membership.IsDefault = membership.TenantId == tenantId;
        _audit.Record(tenantId, TenantAuditActions.DefaultChanged, $"user: {userId}");
        if ((await _unitOfWork.SaveAsync(ct)).ToError() is { } saveError)
            return saveError;
        return TenantResult.Success();
    }

    public async Task<bool> IsMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => await _members.FindAsync(tenantId, userId, ct) is { SuspendedAt: null };

    public async Task<int> RemoveAllMembershipsForDeletedUserAsync(Guid userId, CancellationToken ct = default)
    {
        var memberships = await _members.ListForUserIncludingRemovedAsync(userId, ct);
        if (memberships.Count == 0)
            return 0;
        foreach (var membership in memberships)
        {
            _members.Remove(membership);
        }
        var outcome = await _unitOfWork.SaveAsync(ct);
        if (outcome != SaveOutcome.Saved)
            throw new InvalidOperationException(
                $"Failed to remove tenant memberships for deleted user {userId}: {outcome}.");
        foreach (var membership in memberships)
        {
            _membershipCache.Invalidate(membership.TenantId, userId);
        }
        return memberships.Count;
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
