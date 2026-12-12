namespace CoreKit.Access.Persistence;

public interface IAccessAssignmentRepository
{
    /// <summary>Read-only. The roles a user holds in a scope, with their permissions.</summary>
    Task<IReadOnlyList<AccessRole>> ListRolesForUserAsync(AccessScope scope, Guid userId, long membershipGeneration, CancellationToken ct = default);

    /// <summary>Tracked. The user's assignments in a scope.</summary>
    Task<IReadOnlyList<AccessAssignment>> ListForUserForUpdateAsync(AccessScope scope, Guid userId, CancellationToken ct = default);

    /// <summary>How many people hold each role of the scope.</summary>
    Task<IReadOnlyDictionary<Guid, int>> CountByRoleAsync(AccessScope scope, CancellationToken ct = default);

    /// <summary>Read-only. User ids holding a role by normalized name in a scope. When a generation is given,
    /// only assignments at that generation are counted (otherwise every generation).</summary>
    Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(
        AccessScope scope, string normalizedRoleName, long? membershipGeneration, CancellationToken ct = default);

    /// <summary>Read-only. Whether one user holds a role by normalized name in a scope. Same
    /// membership-generation rules as <see cref="ListUserIdsWithRoleAsync"/>, as an existence
    /// query for callers that need a boolean for a single user (D-031).</summary>
    /// <summary>Read-only. Every holder of a role by normalized name with the
    /// generation their assignment was stamped at (audit A-10: the sole-owner
    /// guard matches each holder against their OWN current generation).</summary>
    Task<IReadOnlyList<(Guid UserId, long MembershipGeneration)>> ListHoldersWithRoleAsync(
        AccessScope scope, string normalizedRoleName, CancellationToken ct = default);

    Task<bool> UserHasRoleAsync(
        AccessScope scope, Guid userId, string normalizedRoleName, long? membershipGeneration, CancellationToken ct = default);

    Task<int> CountForRoleAsync(Guid roleId, CancellationToken ct = default);

    void Add(AccessAssignment assignment);

    void Remove(AccessAssignment assignment);

    /// <summary>Stages deletion of every assignment the user holds in the scope, for tracked removal.
    /// The unit of work persists the staged deletions together with the rest of the change.</summary>
    Task RemoveUserAsync(AccessScope scope, Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<AccessScope>> ListScopesForUserAsync(Guid userId, CancellationToken ct = default);
    Task RemoveUserEverywhereAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Stages deletion of every assignment in a scope. Called before role removal so the
    /// Restrict FK on AccessAssignment.Role does not block the cascade.</summary>
    Task RemoveScopeAsync(AccessScope scope, CancellationToken ct = default);

    /// <summary>D-153: every assignment row of a scope with role names (branch staff list).</summary>
    Task<IReadOnlyList<ScopeAssignmentDto>> ListAssignmentsInScopeAsync(AccessScope scope, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ScopeAssignmentDto>>(Array.Empty<ScopeAssignmentDto>());
}

internal sealed class AccessAssignmentRepository : IAccessAssignmentRepository
{
    private readonly AccessDbContext _db;

    public AccessAssignmentRepository(AccessDbContext db) => _db = db;

    public async Task<IReadOnlyList<AccessRole>> ListRolesForUserAsync(
        AccessScope scope, Guid userId, long membershipGeneration, CancellationToken ct = default)
        => await _db.Roles.AsNoTracking()
            .Include(r => r.Permissions)
            .Where(r => r.ScopeType == scope.Type && r.ScopeId == scope.Id)
            .Where(r => _db.Assignments.Any(a =>
                a.RoleId == r.Id && a.ScopeType == scope.Type && a.ScopeId == scope.Id &&
                a.UserId == userId && a.MembershipGeneration == membershipGeneration))
            .OrderBy(r => r.NormalizedName)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<AccessAssignment>> ListForUserForUpdateAsync(
        AccessScope scope, Guid userId, CancellationToken ct = default)
        => await _db.Assignments
            .Where(a => a.ScopeType == scope.Type && a.ScopeId == scope.Id && a.UserId == userId)
            .ToListAsync(ct);

    public async Task<IReadOnlyDictionary<Guid, int>> CountByRoleAsync(AccessScope scope, CancellationToken ct = default)
        => await _db.Assignments.AsNoTracking()
            .Where(a => a.ScopeType == scope.Type && a.ScopeId == scope.Id)
            .GroupBy(a => a.RoleId)
            .Select(g => new { RoleId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.RoleId, x => x.Count, ct);

    public Task<int> CountForRoleAsync(Guid roleId, CancellationToken ct = default)
        => _db.Assignments.CountAsync(a => a.RoleId == roleId, ct);

    public async Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(
        AccessScope scope, string normalizedRoleName, long? membershipGeneration, CancellationToken ct = default)
    {
        var query = _db.Assignments.AsNoTracking()
            .Where(a => a.ScopeType == scope.Type && a.ScopeId == scope.Id)
            .Where(a => _db.Roles.Any(r => r.Id == a.RoleId && r.NormalizedName == normalizedRoleName));

        // For the platform scope, only assignments at the member's current generation count, so a
        // deactivated (revoked) member's stale assignments never resurface as an active role holder.
        if (scope.Type == AccessScope.PlatformType)
        {
            query = query.Where(a => _db.PlatformMembers.Any(m =>
                m.PlatformId == scope.Id && m.UserId == a.UserId && m.RevokedAt == null &&
                m.MembershipGeneration == a.MembershipGeneration));
        }
        else
        {
            // When a generation is supplied, restrict to holders at that generation. When it is
            // null (e.g. the sole-owner guard, which cannot see Tenant's membership flag), count
            // every current holder of the role in the scope — the conservative approximation
            // documented on IsSoleTenantOwnerAsync — rather than reporting none.
            if (membershipGeneration is { } generation)
                query = query.Where(a => a.MembershipGeneration == generation);
        }

        return await query.Select(a => a.UserId).Distinct().ToListAsync(ct);
    }

    public async Task<IReadOnlyList<(Guid UserId, long MembershipGeneration)>> ListHoldersWithRoleAsync(
        AccessScope scope, string normalizedRoleName, CancellationToken ct = default)
    {
        var rows = await _db.Assignments.AsNoTracking()
            .Where(a => a.ScopeType == scope.Type && a.ScopeId == scope.Id)
            .Where(a => _db.Roles.Any(r => r.Id == a.RoleId && r.NormalizedName == normalizedRoleName))
            .Select(a => new { a.UserId, a.MembershipGeneration })
            .ToListAsync(ct);
        return rows.Select(r => (r.UserId, r.MembershipGeneration)).Distinct().ToList();
    }

    public async Task<bool> UserHasRoleAsync(
        AccessScope scope, Guid userId, string normalizedRoleName, long? membershipGeneration, CancellationToken ct = default)
    {
        // The ListUserIdsWithRoleAsync query narrowed to one user and answered as an
        // existence check, so the platform-generation rule (only assignments at a
        // non-revoked member's current generation count) is identical.
        var query = _db.Assignments.AsNoTracking()
            .Where(a => a.ScopeType == scope.Type && a.ScopeId == scope.Id && a.UserId == userId)
            .Where(a => _db.Roles.Any(r => r.Id == a.RoleId && r.NormalizedName == normalizedRoleName));

        if (scope.Type == AccessScope.PlatformType)
        {
            query = query.Where(a => _db.PlatformMembers.Any(m =>
                m.PlatformId == scope.Id && m.UserId == a.UserId && m.RevokedAt == null &&
                m.MembershipGeneration == a.MembershipGeneration));
        }
        else if (membershipGeneration is { } generation)
        {
            query = query.Where(a => a.MembershipGeneration == generation);
        }

        return await query.AnyAsync(ct);
    }

    public void Add(AccessAssignment assignment) => _db.Assignments.Add(assignment);

    public void Remove(AccessAssignment assignment) => _db.Assignments.Remove(assignment);

    public async Task RemoveUserAsync(AccessScope scope, Guid userId, CancellationToken ct = default)
    {
        var assignments = await ListForUserForUpdateAsync(scope, userId, ct);
        if (assignments.Count > 0)
            _db.Assignments.RemoveRange(assignments);
    }

    public async Task<IReadOnlyList<AccessScope>> ListScopesForUserAsync(Guid userId, CancellationToken ct = default)
    {
        var rows = await _db.Assignments.AsNoTracking()
            .Where(a => a.UserId == userId)
            .Select(a => new { a.ScopeType, a.ScopeId })
            .Distinct()
            .ToListAsync(ct);
        return rows.Select(r => new AccessScope(r.ScopeType, r.ScopeId)).ToList();
    }

    public async Task RemoveUserEverywhereAsync(Guid userId, CancellationToken ct = default)
    {
        var assignments = await _db.Assignments.Where(a => a.UserId == userId).ToListAsync(ct);
        if (assignments.Count > 0)
            _db.Assignments.RemoveRange(assignments);
    }

    public async Task<IReadOnlyList<ScopeAssignmentDto>> ListAssignmentsInScopeAsync(
        AccessScope scope, CancellationToken ct = default)
        => await (from a in _db.Assignments.AsNoTracking()
                  join r in _db.Roles.AsNoTracking() on a.RoleId equals r.Id
                  where a.ScopeType == scope.Type && a.ScopeId == scope.Id
                      && r.ScopeType == scope.Type && r.ScopeId == scope.Id
                  orderby a.UserId, r.NormalizedName
                  select new ScopeAssignmentDto(a.UserId, a.RoleId, r.Name, a.MembershipGeneration)).ToListAsync(ct);

    public async Task RemoveScopeAsync(AccessScope scope, CancellationToken ct = default)
    {
        var assignments = await _db.Assignments
            .Where(a => a.ScopeType == scope.Type && a.ScopeId == scope.Id)
            .ToListAsync(ct);
        if (assignments.Count > 0)
            _db.Assignments.RemoveRange(assignments);
    }
}