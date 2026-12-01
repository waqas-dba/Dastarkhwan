using CoreKit.Access.Contracts;
using CoreKit.Access.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Access.Services;

/// <summary>
/// Built-in <see cref="IScopeMembershipProvider"/> for the platform scope,
/// backed by Access's own PlatformMembers table.
/// </summary>
internal sealed class PlatformScopeMembershipProvider : IScopeMembershipProvider
{
    private readonly AccessDbContext _db;

    public PlatformScopeMembershipProvider(AccessDbContext db) => _db = db;

    public string ScopeType => AccessScope.PlatformType;

    public async Task<AccessMember?> FindAsync(Guid scopeId, Guid userId, CancellationToken ct = default)
    {
        if (scopeId == Guid.Empty || userId == Guid.Empty)
            return null;

        var member = await _db.PlatformMembers
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.UserId == userId && m.PlatformId == scopeId && m.RevokedAt == null, ct);

        if (member is null)
            return null;

        // Platform members don't have an implicit "owner" bypass; permissions come from assigned roles.
        return new AccessMember(false, member.MembershipGeneration);
    }

    public async Task<IReadOnlyList<AccessScope>> ListScopesForUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return Array.Empty<AccessScope>();

        var platformIds = await _db.PlatformMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId)
            .Select(m => m.PlatformId)
            .Distinct()
            .ToListAsync(ct);

        return platformIds.Select(AccessScope.ForPlatform).ToList();
    }
}
