using CoreKit.Access.Validation;
using FluentValidation;

namespace CoreKit.Access.Services;

internal sealed class AccessAssignmentService : IAccessAssignmentService
{
    private readonly AccessGuard _guard;
    private readonly IAccessService _access;
    private readonly IAccessMembership _membership;
    private readonly IAccessRoleRepository _roles;
    private readonly IAccessAssignmentRepository _assignments;
    private readonly IAccessAuditRecorder _audit;
    private readonly IAccessUnitOfWork _unitOfWork;
    private readonly IAccessCache _cache;
    private readonly AccessOptions _options;
    private readonly TimeProvider _time;
    private readonly IValidator<SetAccessUserRolesRequest> _setRolesValidator;
    private readonly IBranchEmployeeLimitPort? _employeeLimits;
    private readonly IAccessUserDirectory? _users;

    public AccessAssignmentService(
        AccessGuard guard,
        IAccessService access,
        IAccessMembership membership,
        IAccessRoleRepository roles,
        IAccessAssignmentRepository assignments,
        IAccessAuditRecorder audit,
        IAccessUnitOfWork unitOfWork,
        IAccessCache cache,
        IOptions<AccessOptions> options,
        TimeProvider time,
        IValidator<SetAccessUserRolesRequest>? setRolesValidator = null,
        IBranchEmployeeLimitPort? employeeLimits = null,
        IAccessUserDirectory? users = null)
    {
        _guard = guard;
        _access = access;
        _membership = membership;
        _roles = roles;
        _assignments = assignments;
        _audit = audit;
        _unitOfWork = unitOfWork;
        _cache = cache;
        _options = options.Value;
        _time = time;
        // Optional so hand-built instances (tools, tests) keep working; production
        // composition supplies the registered validator (AddAccess).
        _setRolesValidator = setRolesValidator ?? new SetAccessUserRolesRequestValidator();
        // D-154 optional port, fail-closed when unwired: a composition
        // without the limit port grants no NEW branch seats (existing
        // holders' role changes/removals are never blocked).
        _employeeLimits = employeeLimits;
        // T4-02 optional port, fail-closed when unwired: the sole-
        // administrator guard cannot verify a second holder can sign
        // in, so stripping the Administrator role is refused.
        _users = users;
    }

    public async Task<AccessResult<IReadOnlyList<AccessRoleDto>>> GetRolesAsync(Guid userId, CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.AssignmentsRead, ct);
        if (call.IsFailure)
            return call.Error!;
        return await GetRolesInScopeAsync(call.Value.Scope, userId, ct);
    }

    public async Task<AccessResult<IReadOnlyList<AccessRoleDto>>> GetRolesInScopeAsync(
        AccessScope scope, Guid userId, CancellationToken ct = default)
    {
        if (!scope.IsValid || userId == Guid.Empty)
            return AccessErrors.Validation("A user id is required.");
        var member = await _membership.FindAsync(scope, userId, ct);
        if (member is null)
            return AccessErrors.Validation("The user is not a member of this scope.");
        return AccessResult.Success(await LoadRolesAsync(scope, userId, member.MembershipGeneration, ct));
    }

    public async Task<AccessResult<IReadOnlyList<AccessRoleDto>>> SetRolesAsync(
        Guid userId, SetAccessUserRolesRequest request, CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.AssignmentsManage, ct);
        if (call.IsFailure)
            return call.Error!;
        var (scope, actorId, _) = call.Value;
        return await SetRolesCoreAsync(scope, actorId, actorPermissions: null, userId, request, ct);
    }

    public Task<AccessResult<IReadOnlyList<AccessRoleDto>>> SetRolesInScopeAsync(
        AccessScope scope, Guid actorId, IReadOnlySet<string> actorPermissions,
        Guid userId, SetAccessUserRolesRequest request, CancellationToken ct = default)
        => !scope.IsValid || actorId == Guid.Empty
            ? Task.FromResult<AccessResult<IReadOnlyList<AccessRoleDto>>>(
                AccessErrors.Validation("A scope and actor are required."))
            : SetRolesCoreAsync(scope, actorId, actorPermissions, userId, request, ct);

    private async Task<AccessResult<IReadOnlyList<AccessRoleDto>>> SetRolesCoreAsync(
        AccessScope scope, Guid actorId, IReadOnlySet<string>? actorPermissions,
        Guid userId, SetAccessUserRolesRequest request, CancellationToken ct)
    {
        // Service-boundary validation point (FluentValidation Stage 4) after the
        // authorization gate above. The validator is deliberately rule-free (see
        // SetAccessUserRolesRequestValidator): a null list, empty ids and
        // duplicates are tolerated and normalized below, and the per-user cap is
        // an options-based conflict. The userId and membership checks that follow
        // are authorization/state and are retained verbatim.
        var validation = await _setRolesValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return AccessErrors.Validation(validation);
        if (userId == Guid.Empty)
            return AccessErrors.Validation("A user id is required.");
        var member = await _membership.FindAsync(scope, userId, ct);
        if (member is null)
            return AccessErrors.Validation("The user is not a member of this scope.");
        var wanted = (request.RoleIds ?? new List<Guid>()).Where(id => id != Guid.Empty).Distinct().ToList();
        if (wanted.Count > _options.MaxRolesPerUser)
            return AccessErrors.Conflict($"A person can hold at most {_options.MaxRolesPerUser} roles.");
        // REV-R2-01: granting platform roles is provenance-guarded like
        // adding a member, so the fragment PUT cannot complete a
        // takeover the staff-create guard refused. Membership is
        // already established above (active member), so the leg that
        // bites here is the open D-154 activation token: whoever holds
        // that link must not inherit platform roles. Stripping roles
        // (empty wanted) is cleanup and is never blocked.
        if (scope.Type == AccessScope.PlatformType && wanted.Count > 0 && _users is not null
            && !await _users.CanReceivePlatformGrantAsync(userId, isExistingMember: true, ct))
            return AccessErrors.Conflict(
                "This account cannot be given platform access yet. It may be a pending " +
                "employee account, or its email is not verified. Ask the person to finish " +
                "activation or verify their email first, then add them as staff.");

        // J-07 (H-04): the seat limit is resolved INSIDE the per-scope
        // advisory lock below, immediately before the count — the
        // store.max_branches precedent (VER-STORE-001). Resolving it
        // before queueing let every assignment waiting on the lock
        // serialize against a limit captured before a downgrade
        // committed, admitting seats up to the OLD limit. The reader
        // still runs on Subscription's own context and cannot join this
        // transaction, so one in-flight assignment may linearize before
        // a downgrade that commits after its resolution; every queued
        // assignment behind it revalidates. Unwired/throwing port fails
        // closed.
        var adminName = AccessValidation.NormalizeName(AccessPlatformInvariants.AdministratorRoleName);
        var ownerName = AccessValidation.NormalizeName(AccessPlatformInvariants.TenantOwnerRoleName);
        AccessError? earlyError = null;
        IReadOnlyList<AccessRoleDto>? earlyResult = null;
        var lockKey = AccessPlatformInvariants.AssignmentLockKey(scope, userId);
        var outcome = await _unitOfWork.SaveWithAdvisoryLockAsync(lockKey, async innerCt =>
        {
            earlyError = null;
            earlyResult = null;
            var liveMember = await _membership.FindAsync(scope, userId, innerCt);
            if (liveMember is null)
            {
                earlyError = AccessErrors.Validation("The user is no longer a member of this scope.");
                return;
            }
            var wantedRoles = await _roles.FindManyAsync(scope, wanted, innerCt);
            if (wantedRoles.Count != wanted.Count)
            {
                earlyError = AccessErrors.NotFound("One or more roles");
                return;
            }
            var keepsAdministratorRole = wantedRoles.Any(r => r.NormalizedName == adminName);
            var keepsOwnerRole = wantedRoles.Any(r => r.NormalizedName == ownerName);
            var generation = liveMember.MembershipGeneration;
            // D-153: ambient path subsets against fresh scope access; the
            // explicit branch path subsets against the caller's supplied
            // tenant-union-branch effective set (computed fresh by caller).
            var subset = actorPermissions
                ?? (await _access.GetFreshAccessAsync(actorId, scope, innerCt)).Permissions;
            if (scope.Type == AccessScope.PlatformType
                && !keepsAdministratorRole
                && await AccessPlatformInvariants.IsSoleAdministratorAsync(_assignments, userId, _users, innerCt))
            {
                earlyError = AccessErrors.Conflict("The last platform administrator cannot lose the Administrator role.");
                return;
            }
            // Tenant counterpart of the sole-administrator guard above, checked inside the same
            // per-scope advisory lock so two concurrent strippings cannot both pass.
            if (scope.Type == AccessScope.TenantType
                && !keepsOwnerRole
                && await AccessPlatformInvariants.IsSoleTenantOwnerAsync(_assignments, scope, userId,
                        (holderId, holderCt) => _membership.FindAsync(scope, holderId, holderCt), innerCt))
            {
                earlyError = AccessErrors.Conflict("The last owner cannot lose the Owner role.");
                return;
            }
            var current = await _assignments.ListForUserForUpdateAsync(scope, userId, innerCt);
            var currentIds = current.Select(a => a.RoleId).ToHashSet();
            var addedIds = wanted.Where(id => !currentIds.Contains(id)).ToList();
            var removedIds = currentIds.Where(id => !wanted.Contains(id)).ToList();
            var needsGenerationRefresh = current.Any(a =>
                wanted.Contains(a.RoleId) && a.MembershipGeneration != generation);
            if (addedIds.Count == 0 && removedIds.Count == 0 && !needsGenerationRefresh)
            {
                earlyResult = await LoadRolesAsync(scope, userId, generation, innerCt);
                return;
            }
            // D-154 seat check: only a NET-NEW seat in this branch can be
            // blocked. Existing effective holders changing roles and any
            // removal pass even when over limit. Seat = distinct user
            // with an effective (current-generation, still-member)
            // assignment in this branch; pending members count (their
            // membership is current), suspended/removed do not (their
            // membership lookup denies / generation moved).
            if (scope.Type == AccessScope.BranchType && wanted.Count > 0
                && !current.Any(a => a.MembershipGeneration == generation))
            {
                var employeeLimit = BranchEmployeeLimit.None;
                if (_employeeLimits is not null)
                {
                    try { employeeLimit = await _employeeLimits.ResolveAsync(scope.Id, innerCt); }
                    catch (Exception) when (!innerCt.IsCancellationRequested) { employeeLimit = BranchEmployeeLimit.None; }
                }
                var rows = await _assignments.ListAssignmentsInScopeAsync(scope, innerCt);
                var holders = new HashSet<Guid>();
                foreach (var holderRows in rows.GroupBy(r => r.UserId))
                {
                    if (holderRows.Key == userId) continue;
                    var holder = await _membership.FindAsync(scope, holderRows.Key, innerCt);
                    if (holder is not null
                        && holderRows.Any(r => r.MembershipGeneration == holder.MembershipGeneration))
                        holders.Add(holderRows.Key);
                }
                if (!employeeLimit.IsUnlimited && holders.Count >= employeeLimit.Limit)
                {
                    earlyError = employeeLimit.Limit <= 0
                        ? AccessErrors.EmployeesNotEntitled(holders.Count)
                        : AccessErrors.EmployeeLimitReached(holders.Count, employeeLimit.Limit);
                    return;
                }
            }
            var changedRoleIds = addedIds
                .Concat(removedIds)
                .Concat(current.Where(a => wanted.Contains(a.RoleId)
                        && a.MembershipGeneration != generation)
                    .Select(a => a.RoleId))
                .Distinct()
                .ToList();
            var changedRoles = await _roles.FindManyAsync(scope, changedRoleIds, innerCt);
            if (!changedRoles.SelectMany(r => r.Permissions.Select(p => p.Permission)).All(subset.Contains))
            {
                earlyError = AccessErrors.Escalation;
                return;
            }
            var now = _time.GetUtcNow().UtcDateTime;
            foreach (var assignment in current.Where(a => removedIds.Contains(a.RoleId)))
                _assignments.Remove(assignment);
            foreach (var roleId in wanted)
            {
                var existing = current.FirstOrDefault(a => a.RoleId == roleId);
                if (existing is not null)
                {
                    existing.MembershipGeneration = generation;
                    existing.AssignedAt = now;
                    existing.AssignedBy = actorId;
                }
                else
                {
                    _assignments.Add(new AccessAssignment
                    {
                        RoleId = roleId,
                        UserId = userId,
                        ScopeType = scope.Type,
                        ScopeId = scope.Id,
                        MembershipGeneration = generation,
                        AssignedAt = now,
                        AssignedBy = actorId
                    });
                }
            }
            var namesById = changedRoles.ToDictionary(r => r.Id, r => r.Name);
            string NamesOf(IEnumerable<Guid> ids) => string.Join(", ", ids
                .Select(id => namesById.TryGetValue(id, out var name) ? name : id.ToString("N"))
                .Order(StringComparer.Ordinal));
            _audit.Record(scope, AccessAuditActions.RolesAssigned,
                $"user: {userId}; roles: {string.Join(", ", wantedRoles.Select(r => r.Name).Order(StringComparer.Ordinal))}; " +
                $"added: {NamesOf(addedIds)}; removed: {NamesOf(removedIds)}");
            _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, userId);
        }, ct);

        if (earlyError is not null) return earlyError;
        if (outcome.ToError() is { } saveError) return saveError;
        if (earlyResult is not null) return AccessResult.Success(earlyResult);
        _cache.InvalidateUser(scope, userId);
        var finalMember = await _membership.FindAsync(scope, userId, ct);
        return AccessResult.Success(await LoadRolesAsync(scope, userId, finalMember?.MembershipGeneration ?? member.MembershipGeneration, ct));
    }

    private async Task<IReadOnlyList<AccessRoleDto>> LoadRolesAsync(
        AccessScope scope, Guid userId, long membershipGeneration, CancellationToken ct)
    {
        var roles = await _assignments.ListRolesForUserAsync(scope, userId, membershipGeneration, ct);
        var counts = await _assignments.CountByRoleAsync(scope, ct);
        return roles.Select(r => AccessMapper.ToDto(r, counts.GetValueOrDefault(r.Id))).ToList();
    }
}
