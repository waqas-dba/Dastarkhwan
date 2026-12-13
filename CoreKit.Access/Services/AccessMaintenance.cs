using CoreKit.Access.Persistence;
using Microsoft.Extensions.Options;

namespace CoreKit.Access.Services;

internal sealed class AccessMaintenance : IAccessMaintenance
{
    private readonly AccessDbContext _db;
    private readonly IAccessRoleRepository _roles;
    private readonly IAccessAssignmentRepository _assignments;
    private readonly IAccessAuditRecorder _audit;
    private readonly IAccessUnitOfWork _unitOfWork;
    private readonly IAccessCache _cache;
    private readonly AccessCatalog _catalog;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<IScopeMembershipProvider> _scopeProviders;
    private readonly AccessOptions _accessOptions;
    private readonly IAccessUserDirectory? _users;

    public AccessMaintenance(
        AccessDbContext db,
        IAccessRoleRepository roles,
        IAccessAssignmentRepository assignments,
        IAccessAuditRecorder audit,
        IAccessUnitOfWork unitOfWork,
        IAccessCache cache,
        AccessCatalog catalog,
        TimeProvider time,
        IEnumerable<IScopeMembershipProvider> scopeProviders,
        IOptions<AccessOptions> options,
        IAccessUserDirectory? users = null)
    {
        _db = db;
        _roles = roles;
        _assignments = assignments;
        _audit = audit;
        _unitOfWork = unitOfWork;
        _cache = cache;
        _catalog = catalog;
        _time = time;
        _scopeProviders = scopeProviders.ToList();
        _accessOptions = options.Value;
        // T4-02: same sign-in-capable filter (fail-closed unwired) as
        // the interactive revoke/role-strip legs.
        _users = users;
    }

    public async Task RemoveUserAsync(AccessScope scope, Guid userId, CancellationToken ct = default)
    {
        if (!scope.IsValid || userId == Guid.Empty)
            return;
        await _assignments.RemoveUserAsync(scope, userId, ct);
        _audit.Record(scope, AccessAuditActions.UserRemoved, $"user: {userId}");
        _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, userId);
        EnsureSaved(await _unitOfWork.SaveAsync(ct), "user removal");
        _cache.InvalidateUser(scope, userId);
    }

    public async Task InvalidateUserAccessAsync(AccessScope scope, Guid userId, CancellationToken ct = default)
    {
        if (scope.IsValid && userId != Guid.Empty)
        {
            // The change that triggered this lives in another module's transaction, so the invalidation
            // record is committed on its own here; other nodes still observe it via LatestInvalidationSinceAsync.
            _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, userId);
            EnsureSaved(await _unitOfWork.SaveAsync(ct), "user cache invalidation");
            _cache.InvalidateUser(scope, userId);
        }
    }

    public async Task RemoveScopeAsync(AccessScope scope, CancellationToken ct = default)
    {
        if (!scope.IsValid)
            return;
        await _assignments.RemoveScopeAsync(scope, ct);
        await _roles.RemoveScopeAsync(scope, ct);
        _audit.Record(scope, AccessAuditActions.ScopeRemoved);
        _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, null);
        EnsureSaved(await _unitOfWork.SaveAsync(ct), "scope removal");
        _cache.InvalidateScope(scope);
    }

    public async Task ProvisionScopeAsync(AccessScope scope, CancellationToken ct = default)
    {
        if (!scope.IsValid || _catalog.RoleTemplates.Count == 0)
            return;
        var templates = _catalog.RoleTemplates
            .Where(t => string.Equals(t.ScopeType, scope.Type, StringComparison.Ordinal))
            .ToList();
        if (templates.Count == 0)
            return;

        var existing = await _roles.ListAsync(scope, ct);
        if (existing.Count > 0 && !_accessOptions.AddMissingTemplateRolesToExistingScopes)
            return;

        var existingByName = existing.ToDictionary(r => r.NormalizedName, StringComparer.Ordinal);
        var now = _time.GetUtcNow().UtcDateTime;
        var created = 0;

        foreach (var template in templates)
        {
            var normalized = AccessValidation.NormalizeName(template.Name);
            if (existingByName.ContainsKey(normalized))
            {
                // Provision-once (review R6): an existing role's permission set belongs to the
                // tenant now — the owner may have deliberately removed a template permission
                // (e.g. sales.refund from Manager), and provisioning must never resurrect it.
                // Only template ROLES that are entirely missing are created (below), and only
                // when AddMissingTemplateRolesToExistingScopes allows it for existing scopes.
                continue;
            }

            var role = new AccessRole
            {
                Id = Guid.NewGuid(),
                ScopeType = scope.Type,
                ScopeId = scope.Id,
                Name = template.Name,
                NormalizedName = normalized,
                Description = template.Description,
                CreatedAt = now,
                ConcurrencyStamp = Guid.NewGuid()
            };
            foreach (var permission in template.Permissions)
                role.Permissions.Add(new AccessRolePermission { RoleId = role.Id, Permission = permission });
            _roles.Add(role);
            existingByName.Add(normalized, role);
            created++;
        }

        if (created == 0)
            return;

        _audit.RecordSystem(scope, AccessAuditActions.ScopeProvisioned, "role-template-reconciliation",
            $"roles added: {created}; permissions added: 0");
        var outcome = await _unitOfWork.SaveAsync(ct);
        if (outcome == SaveOutcome.ConstraintViolation)
        {
            var after = await _roles.ListAsync(scope, ct);
            var afterNames = after.Select(r => r.NormalizedName).ToHashSet(StringComparer.Ordinal);
            if (templates.All(t => afterNames.Contains(AccessValidation.NormalizeName(t.Name))))
                return;
            throw new InvalidOperationException(
                "Access scope provisioning hit a constraint violation but the template roles are still missing.");
        }
        if (outcome != SaveOutcome.Saved)
            throw new InvalidOperationException(
                $"Access scope provisioning was not persisted: the unit of work reported {outcome}.");
    }

    public async Task ProvisionMissingScopesAsync(IReadOnlyCollection<AccessScope> scopes, CancellationToken ct = default)
    {
        if (scopes.Count == 0 || _catalog.RoleTemplates.Count == 0)
            return;

        foreach (var group in scopes.Where(s => s.IsValid).Distinct().GroupBy(s => s.Type, StringComparer.Ordinal))
        {
            var templateNames = _catalog.RoleTemplates
                .Where(t => string.Equals(t.ScopeType, group.Key, StringComparison.Ordinal))
                .Select(t => AccessValidation.NormalizeName(t.Name))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (templateNames.Count == 0)
                continue;

            foreach (var chunk in group.Chunk(500))
            {
                var scopeIds = chunk.Select(s => s.Id).ToList();
                var existing = await _db.Roles.AsNoTracking()
                    .Where(r => r.ScopeType == group.Key && scopeIds.Contains(r.ScopeId))
                    .Select(r => new { r.ScopeId, r.NormalizedName })
                    .ToListAsync(ct);

                var byScope = existing
                    .GroupBy(x => x.ScopeId)
                    .ToDictionary(g => g.Key, g => g.Select(x => x.NormalizedName).ToHashSet(StringComparer.Ordinal));

                foreach (var scope in chunk)
                {
                    if (!byScope.TryGetValue(scope.Id, out var existingNames))
                    {
                        await ProvisionScopeAsync(scope, ct);
                        continue;
                    }

                    if (_accessOptions.AddMissingTemplateRolesToExistingScopes
                        && templateNames.Any(name => !existingNames.Contains(name)))
                    {
                        await ProvisionScopeAsync(scope, ct);
                    }
                }
            }
        }
    }

    public async Task SetSystemRoleAsync(
        AccessScope scope, Guid userId, string roleName, bool shouldHaveRole, CancellationToken ct = default)
    {
        if (!scope.IsValid || userId == Guid.Empty || string.IsNullOrWhiteSpace(roleName))
            return;

        // Audit A-09: system-role sync serializes with assignment changes
        // on the same per-scope advisory lock AccessAssignmentService
        // takes, and a revoke never strips the scope's sole Owner (or the
        // platform's sole Administrator) — a stale/replayed sync event
        // must not leave a scope ownerless. The wrapper saves on success.
        var changed = false;
        var outcome = await _unitOfWork.SaveWithAdvisoryLockAsync(
            AccessPlatformInvariants.AssignmentLockKey(scope, userId),
            async innerCt =>
            {
                changed = false;
                var normalizedName = AccessValidation.NormalizeName(roleName);
                var role = (await _roles.ListAsync(scope, innerCt))
                    .FirstOrDefault(candidate => candidate.NormalizedName == normalizedName);
                if (role is null)
                {
                    if (shouldHaveRole)
                        throw new InvalidOperationException($"System role '{roleName}' is not provisioned in scope '{scope}'.");
                    return;
                }

                AccessMember? member = null;
                if (shouldHaveRole)
                {
                    var provider = _scopeProviders.FirstOrDefault(candidate =>
                        string.Equals(candidate.ScopeType, scope.Type, StringComparison.Ordinal));
                    if (provider is null)
                        throw new InvalidOperationException($"No membership provider is registered for scope '{scope.Type}'.");

                    member = await provider.FindAsync(scope.Id, userId, innerCt);
                    if (member is null)
                        return;
                }

                var grant = shouldHaveRole;
                var current = await _assignments.ListForUserForUpdateAsync(scope, userId, innerCt);
                var assignment = current.FirstOrDefault(candidate => candidate.RoleId == role.Id);

                if (grant && assignment is not null && assignment.MembershipGeneration == member!.MembershipGeneration)
                    return;
                if (!grant && assignment is null)
                    return;

                if (!grant && scope.Type == AccessScope.TenantType
                    && normalizedName == AccessValidation.NormalizeName(AccessPlatformInvariants.TenantOwnerRoleName)
                    && await AccessPlatformInvariants.IsSoleTenantOwnerAsync(_assignments, scope, userId,
                        async (holderId, holderCt) =>
                        {
                            var provider = _scopeProviders.FirstOrDefault(candidate =>
                                string.Equals(candidate.ScopeType, scope.Type, StringComparison.Ordinal));
                            return provider is null ? null : await provider.FindAsync(scope.Id, holderId, holderCt);
                        }, innerCt))
                    return;
                if (!grant && scope.Type == AccessScope.PlatformType
                    && normalizedName == AccessValidation.NormalizeName(AccessPlatformInvariants.AdministratorRoleName)
                    && await AccessPlatformInvariants.IsSoleAdministratorAsync(_assignments, userId, _users, innerCt))
                    return;

                if (grant)
                {
                    if (assignment is not null)
                    {
                        assignment.MembershipGeneration = member!.MembershipGeneration;
                        assignment.AssignedAt = _time.GetUtcNow().UtcDateTime;
                        assignment.AssignedBy = null;
                    }
                    else
                    {
                        _assignments.Add(new AccessAssignment
                        {
                            RoleId = role.Id,
                            UserId = userId,
                            ScopeType = scope.Type,
                            ScopeId = scope.Id,
                            MembershipGeneration = member!.MembershipGeneration,
                            AssignedAt = _time.GetUtcNow().UtcDateTime
                        });
                    }
                }
                else if (assignment is not null)
                    _assignments.Remove(assignment);

                _audit.RecordSystem(
                    scope,
                    grant ? AccessAuditActions.RolesAssigned : AccessAuditActions.RolesRevoked,
                    "tenant-membership-sync",
                    $"user: {userId}; role: {role.Name}; assigned: {grant}");
                _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, userId);
                changed = true;
            },
            ct);
        EnsureSaved(outcome, "system role assignment");
        if (changed)
            _cache.InvalidateUser(scope, userId);
    }

    public async Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(
        AccessScope scope, string roleName, CancellationToken ct = default)
    {
        if (!scope.IsValid || string.IsNullOrWhiteSpace(roleName))
            return Array.Empty<Guid>();
        return await _assignments.ListUserIdsWithRoleAsync(
            scope, AccessValidation.NormalizeName(roleName), null, ct);
    }

    public async Task AddPlatformMemberAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return;
        var now = _time.GetUtcNow().UtcDateTime;
        var existing = await _db.PlatformMembers
            .FirstOrDefaultAsync(m => m.UserId == userId && m.PlatformId == AccessScope.PlatformId, ct);
        if (existing is not null)
        {
            if (existing.RevokedAt is null)
                return;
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
        _audit.Record(AccessScope.ForPlatform(AccessScope.PlatformId), AccessAuditActions.MemberAdded, $"user: {userId}");
        _unitOfWork.StageCacheInvalidation(AccessScope.PlatformType, AccessScope.PlatformId, userId);
        var outcome = await _unitOfWork.SaveAsync(ct);
        if (outcome == SaveOutcome.ConstraintViolation)
        {
            var raced = await _db.PlatformMembers
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.UserId == userId && m.PlatformId == AccessScope.PlatformId, ct);
            if (raced is not null && raced.RevokedAt is null)
            {
                _cache.InvalidateUser(AccessScope.ForPlatform(AccessScope.PlatformId), userId);
                return;
            }
        }
        EnsureSaved(outcome, "platform member add");
        _cache.InvalidateUser(AccessScope.ForPlatform(AccessScope.PlatformId), userId);
    }

    public async Task RemovePlatformMemberAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return;
        var platformScope = AccessScope.ForPlatform(AccessScope.PlatformId);
        string? refusal = null;
        var outcome = await _unitOfWork.SaveWithAdvisoryLockAsync(
            AccessPlatformInvariants.AdministratorsLockKey,
            async innerCt =>
            {
                refusal = null;
                var existing = await LoadPlatformMemberAsync(userId, innerCt);
                if (existing is null || existing.RevokedAt is not null)
                    return;
                if (await AccessPlatformInvariants.IsSoleAdministratorAsync(_assignments, userId, _users, innerCt))
                {
                    refusal = "The last platform administrator cannot be removed.";
                    return;
                }
                existing.RevokedAt = _time.GetUtcNow().UtcDateTime;
                existing.MembershipGeneration++;
                _audit.Record(platformScope, AccessAuditActions.MemberRevoked, $"user: {userId}");
                _unitOfWork.StageCacheInvalidation(platformScope.Type, platformScope.Id, userId);
            },
            ct);
        if (refusal is not null)
            throw new InvalidOperationException(refusal);
        EnsureSaved(outcome, "platform member revoke");
        _cache.InvalidateUser(platformScope, userId);
    }

    public async Task SetPlatformUserRolesAsync(
        Guid userId, IReadOnlyCollection<Guid> roleIds, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            throw new InvalidOperationException("A user id is required to set platform roles.");
        var scope = AccessScope.ForPlatform(AccessScope.PlatformId);
        var wanted = roleIds.Where(id => id != Guid.Empty).Distinct().ToList();
        var wantedRoles = await _roles.FindManyAsync(scope, wanted, ct);
        if (wantedRoles.Count != wanted.Count)
            throw new InvalidOperationException("One or more roles are not platform-scope roles.");
        var adminRoleName = AccessValidation.NormalizeName(AccessPlatformInvariants.AdministratorRoleName);
        var keepsAdministratorRole = wantedRoles.Any(r => r.NormalizedName == adminRoleName);
        string? refusal = null;
        var outcome = await _unitOfWork.SaveWithAdvisoryLockAsync(
            AccessPlatformInvariants.AdministratorsLockKey,
            async innerCt =>
            {
                refusal = null;
                var member = await LoadPlatformMemberAsync(userId, innerCt);
                if (member is null || member.RevokedAt is not null)
                {
                    refusal = "The user is not an active platform member.";
                    return;
                }
                if (!keepsAdministratorRole
                    && await AccessPlatformInvariants.IsSoleAdministratorAsync(_assignments, userId, _users, innerCt))
                {
                    refusal = "The last platform administrator cannot lose the Administrator role.";
                    return;
                }
                var current = await _assignments.ListForUserForUpdateAsync(scope, userId, innerCt);
                foreach (var assignment in current)
                    _assignments.Remove(assignment);
                var now = _time.GetUtcNow().UtcDateTime;
                foreach (var roleId in wanted)
                {
                    _assignments.Add(new AccessAssignment
                    {
                        RoleId = roleId,
                        UserId = userId,
                        ScopeType = scope.Type,
                        ScopeId = scope.Id,
                        MembershipGeneration = member.MembershipGeneration,
                        AssignedAt = now
                    });
                }
                _audit.Record(
                    scope,
                    AccessAuditActions.RolesAssigned,
                    $"user: {userId}; roles: {string.Join(", ", wantedRoles.Select(r => r.Name).Order(StringComparer.Ordinal))}");
                _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, userId);
            },
            ct);
        if (refusal is not null)
            throw new InvalidOperationException(refusal);
        EnsureSaved(outcome, "platform role assignment");
        _cache.InvalidateUser(scope, userId);
    }

    public async Task RemoveUserFromAllScopesAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return;
        var platformScope = AccessScope.ForPlatform(AccessScope.PlatformId);
        var scopes = new HashSet<AccessScope>();
        foreach (var provider in _scopeProviders)
        {
            if (string.Equals(provider.ScopeType, AccessScope.PlatformType, StringComparison.Ordinal))
                continue;
            foreach (var discovered in await provider.ListScopesForUserAsync(userId, ct))
                scopes.Add(discovered);
        }

        string? refusal = null;
        var outcome = await _unitOfWork.SaveWithAdvisoryLockAsync(
            AccessPlatformInvariants.AdministratorsLockKey,
            async innerCt =>
            {
                refusal = null;
                foreach (var assigned in await _assignments.ListScopesForUserAsync(userId, innerCt))
                    scopes.Add(assigned);
                scopes.Remove(platformScope);

                var platformMember = await LoadPlatformMemberAsync(userId, innerCt);
                var revokePlatform = platformMember is not null && platformMember.RevokedAt is null;
                if (revokePlatform
                    && await AccessPlatformInvariants.IsSoleAdministratorAsync(_assignments, userId, _users, innerCt))
                {
                    refusal = "The last platform administrator cannot be removed.";
                    return;
                }
                foreach (var scope in scopes)
                    _audit.Record(scope, AccessAuditActions.UserRemoved, $"user: {userId}; account-deleted");
                await _assignments.RemoveUserEverywhereAsync(userId, innerCt);
                if (revokePlatform)
                {
                    platformMember!.RevokedAt = _time.GetUtcNow().UtcDateTime;
                    platformMember.MembershipGeneration++;
                    _audit.Record(platformScope, AccessAuditActions.MemberRevoked, $"user: {userId}; account-deleted");
                }
                foreach (var scope in scopes)
                    _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, userId);
                if (revokePlatform)
                    _unitOfWork.StageCacheInvalidation(platformScope.Type, platformScope.Id, userId);
            },
            ct);
        if (refusal is not null)
            throw new InvalidOperationException(refusal);
        EnsureSaved(outcome, "remove user from all scopes");
        foreach (var scope in scopes)
            _cache.InvalidateUser(scope, userId);
        _cache.InvalidateUser(platformScope, userId);
    }

    private async Task<AccessPlatformMember?> LoadPlatformMemberAsync(Guid userId, CancellationToken ct)
    {
        var member = await _db.PlatformMembers
            .FirstOrDefaultAsync(m => m.UserId == userId && m.PlatformId == AccessScope.PlatformId, ct);
        if (member is not null)
            await _db.Entry(member).ReloadAsync(ct);
        return member;
    }

    private static void EnsureSaved(SaveOutcome outcome, string operation)
    {
        if (outcome != SaveOutcome.Saved)
            throw new InvalidOperationException(
                $"Access {operation} was not persisted: the unit of work reported {outcome}.");
    }

    private async Task<long> NextGenerationAsync(CancellationToken ct)
    {
        var max = await _db.PlatformMembers
            .Where(m => m.PlatformId == AccessScope.PlatformId)
            .MaxAsync(m => (long?)m.MembershipGeneration, ct);
        return (max ?? 0L) + 1L;
    }
}
