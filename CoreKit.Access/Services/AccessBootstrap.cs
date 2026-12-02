namespace CoreKit.Access.Services;

public sealed class AccessBootstrap : IAccessBootstrap
{
    private const string AdministratorDescription = "Platform administrator (platform administration and approved support access)";

    private readonly AccessDbContext _db;
    private readonly IAccessRoleRepository _roles;
    private readonly IAccessAssignmentRepository _assignments;
    private readonly IAccessAuditRecorder _audit;
    private readonly IAccessUnitOfWork _unitOfWork;
    private readonly IAccessCache _cache;
    private readonly AccessCatalog _catalog;
    private readonly TimeProvider _time;

    public AccessBootstrap(
        AccessDbContext db,
        IAccessRoleRepository roles,
        IAccessAssignmentRepository assignments,
        IAccessAuditRecorder audit,
        IAccessUnitOfWork unitOfWork,
        IAccessCache cache,
        AccessCatalog catalog,
        TimeProvider time)
    {
        _db = db;
        _roles = roles;
        _assignments = assignments;
        _audit = audit;
        _unitOfWork = unitOfWork;
        _cache = cache;
        _catalog = catalog;
        _time = time;
    }

    public async Task SyncPlatformAdministratorRoleAsync(CancellationToken ct = default)
    {
        await EnsurePlatformRoleAsync(
            AccessPlatformInvariants.AdministratorRoleName,
            AdministratorDescription,
            _catalog.PlatformAdministratorPermissions.ToArray(),
            ct);
    }

    public async Task<bool> IsInitialPlatformAdminBootstrapAvailableAsync(CancellationToken ct = default)
        => !await _db.PlatformMembers.AnyAsync(ct);

    public async Task BootstrapInitialPlatformAdminAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            throw new InvalidOperationException("A user id is required to bootstrap a platform administrator.");

        var scope = AccessScope.ForPlatform(AccessScope.PlatformId);
        var adminRoleId = await EnsurePlatformRoleAsync(
            AccessPlatformInvariants.AdministratorRoleName,
            AdministratorDescription,
            _catalog.PlatformAdministratorPermissions.ToArray(),
            ct);
        var adminRoleName = AccessValidation.NormalizeName(AccessPlatformInvariants.AdministratorRoleName);

        var outcome = await _unitOfWork.SaveWithAdvisoryLockAsync(
            AccessPlatformInvariants.AdministratorsLockKey,
            async innerCt =>
            {
                var activeAdministrators = await _assignments.ListUserIdsWithRoleAsync(scope, adminRoleName, null, innerCt);
                if (activeAdministrators.Count > 0)
                    return;

                var now = _time.GetUtcNow().UtcDateTime;
                var member = await _db.PlatformMembers
                    .FirstOrDefaultAsync(m => m.UserId == userId && m.PlatformId == AccessScope.PlatformId, innerCt);
                if (member is not null)
                    await _db.Entry(member).ReloadAsync(innerCt);

                if (member is null)
                {
                    var generation = await NextGenerationAsync(innerCt);
                    member = new AccessPlatformMember
                    {
                        UserId = userId,
                        PlatformId = AccessScope.PlatformId,
                        MembershipGeneration = generation,
                        JoinedAt = now,
                        RevokedAt = null
                    };
                    _db.PlatformMembers.Add(member);
                }
                else if (member.RevokedAt is not null)
                {
                    member.RevokedAt = null;
                    member.MembershipGeneration++;
                    member.JoinedAt = now;
                }

                var existing = await _db.Assignments
                    .FirstOrDefaultAsync(a => a.RoleId == adminRoleId && a.UserId == userId, innerCt);
                if (existing is not null)
                {
                    existing.MembershipGeneration = member.MembershipGeneration;
                    existing.AssignedAt = now;
                }
                else
                {
                    _assignments.Add(new AccessAssignment
                    {
                        RoleId = adminRoleId,
                        UserId = userId,
                        ScopeType = scope.Type,
                        ScopeId = scope.Id,
                        MembershipGeneration = member.MembershipGeneration,
                        AssignedAt = now
                    });
                }

                _audit.RecordSystem(scope, "platform.admin.bootstrap", "deployment.bootstrap", $"user: {userId}");
                _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, userId);
            },
            ct);

        EnsureSaved(outcome, "platform admin bootstrap");
        _cache.InvalidateUser(scope, userId);
    }

    public async Task<Guid> EnsurePlatformRoleAsync(
        string name, string? description, IReadOnlyCollection<string> permissions, CancellationToken ct = default)
    {
        var scope = AccessScope.ForPlatform(AccessScope.PlatformId);
        var normalized = AccessValidation.NormalizeName(name);
        var existingId = (await _roles.ListAsync(scope, ct))
            .FirstOrDefault(r => r.NormalizedName == normalized)?.Id;
        AccessRole role;
        if (existingId is { } id)
        {
            role = await _roles.FindForUpdateAsync(scope, id, ct)
                ?? throw new InvalidOperationException("Platform role disappeared during seeding.");
            role.Description = description;
        }
        else
        {
            role = new AccessRole
            {
                Id = Guid.NewGuid(),
                ScopeType = scope.Type,
                ScopeId = scope.Id,
                Name = name,
                NormalizedName = normalized,
                Description = description,
                CreatedAt = _time.GetUtcNow().UtcDateTime,
                ConcurrencyStamp = Guid.NewGuid()
            };
            _roles.Add(role);
        }

        var wanted = permissions
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        foreach (var link in role.Permissions.Where(p => !wanted.Contains(p.Permission)).ToList())
            role.Permissions.Remove(link);
        var current = role.Permissions.Select(p => p.Permission).ToHashSet(StringComparer.Ordinal);
        foreach (var permission in wanted.Where(p => !current.Contains(p)))
            role.Permissions.Add(new AccessRolePermission { RoleId = role.Id, Permission = permission });

        _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, null);
        var outcome = await _unitOfWork.SaveAsync(ct);
        if (outcome == SaveOutcome.ConstraintViolation)
        {
            var existing = await _roles.ListAsync(scope, ct);
            var existingIdMatch = existing.FirstOrDefault(r => r.NormalizedName == normalized)?.Id;
            if (existingIdMatch is { } existingRoleId &&
                await _roles.FindForUpdateAsync(scope, existingRoleId, ct) is { } r)
            {
                r.Description = description;
                foreach (var link in r.Permissions.Where(p => !wanted.Contains(p.Permission)).ToList())
                    r.Permissions.Remove(link);
                var currentSet = r.Permissions.Select(p => p.Permission).ToHashSet(StringComparer.Ordinal);
                foreach (var permission in wanted.Where(p => !currentSet.Contains(p)))
                    r.Permissions.Add(new AccessRolePermission { RoleId = r.Id, Permission = permission });
                var retryOutcome = await _unitOfWork.SaveAsync(ct);
                if (retryOutcome != SaveOutcome.Saved)
                    throw new InvalidOperationException(
                        $"Access platform role ensure re-sync was not persisted: the unit of work reported {retryOutcome}.");
                _cache.InvalidateScope(scope);
                return r.Id;
            }
            throw new InvalidOperationException(
                "Access platform role ensure hit a constraint violation but the role does not exist.");
        }
        if (outcome != SaveOutcome.Saved)
            throw new InvalidOperationException(
                $"Access platform role ensure was not persisted: the unit of work reported {outcome}.");
        _cache.InvalidateScope(scope);
        return role.Id;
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
