namespace CoreKit.Tenant.Persistence;

public interface ITenantMemberRepository
{
    /// <summary>Read-only.</summary>
    Task<TenantMember?> FindAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>Tracked.</summary>
    Task<TenantMember?> FindForUpdateAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>Tracked, including soft-deleted rows. Used to reactivate a removed member.</summary>
    Task<TenantMember?> FindIncludingRemovedAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>Read-only, oldest member first.</summary>
    Task<IReadOnlyList<TenantMember>> ListAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Read-only, with each member's tenant, oldest membership first.</summary>
    Task<IReadOnlyList<TenantMember>> ListForUserAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Tracked, oldest membership first.</summary>
    Task<IReadOnlyList<TenantMember>> ListForUserForUpdateAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Read-only, including soft-deleted rows, with each member's tenant. Used for cleanup when a user is deleted from Identity.</summary>
    Task<IReadOnlyList<TenantMember>> ListForUserIncludingRemovedAsync(Guid userId, CancellationToken ct = default);

    Task<int> CountOwnersAsync(Guid tenantId, CancellationToken ct = default);

    Task<bool> IsSoleOwnerOfAnyActiveTenantAsync(Guid userId, CancellationToken ct = default);

    Task<bool> HasDefaultAsync(Guid userId, CancellationToken ct = default);

    /// <summary>The user's default tenant, else their oldest one. Archived tenants are skipped.</summary>
    Task<Guid?> FindPreferredTenantIdAsync(Guid userId, CancellationToken ct = default);

    void Add(TenantMember member);

    void Remove(TenantMember member);
}

public sealed class TenantMemberRepository : ITenantMemberRepository
{
    private readonly TenantDbContext _db;

    public TenantMemberRepository(TenantDbContext db) => _db = db;

    // Registry primitives (D-081): membership resolution is the source of truth for every
    // module and runs before a tenant is resolved (middleware), for other tenants (platform
    // scope), and for users with no current tenant at all. Every query below therefore
    // bypasses the context's fail-closed filter explicitly and carries its full predicate —
    // including the RemovedAt leg the filter used to supply — while TenantAccessGuard
    // authorizes the caller. The filter remains the backstop for un-parameterized access.

    public Task<TenantMember?> FindAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => _db.Members.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(m => m.TenantId == tenantId && m.UserId == userId && m.RemovedAt == null, ct);

    public Task<TenantMember?> FindForUpdateAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => _db.Members.IgnoreQueryFilters()
            .FirstOrDefaultAsync(m => m.TenantId == tenantId && m.UserId == userId && m.RemovedAt == null, ct);

    public Task<TenantMember?> FindIncludingRemovedAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => _db.Members.IgnoreQueryFilters().FirstOrDefaultAsync(m => m.TenantId == tenantId && m.UserId == userId, ct);

    public async Task<IReadOnlyList<TenantMember>> ListAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Members.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.RemovedAt == null)
            .OrderBy(m => m.JoinedAt).ThenBy(m => m.UserId)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<TenantMember>> ListForUserAsync(Guid userId, CancellationToken ct = default)
        => await _db.Members.IgnoreQueryFilters().AsNoTracking()
            .Include(m => m.Tenant)
            .Where(m => m.UserId == userId && m.RemovedAt == null && m.SuspendedAt == null)
            .OrderBy(m => m.JoinedAt).ThenBy(m => m.TenantId)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<TenantMember>> ListForUserForUpdateAsync(Guid userId, CancellationToken ct = default)
        => await _db.Members.IgnoreQueryFilters()
            .Where(m => m.UserId == userId && m.RemovedAt == null && m.SuspendedAt == null)
            .OrderBy(m => m.JoinedAt).ThenBy(m => m.TenantId)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<TenantMember>> ListForUserIncludingRemovedAsync(Guid userId, CancellationToken ct = default)
        => await _db.Members.IgnoreQueryFilters()
            .Include(m => m.Tenant)
            .Where(m => m.UserId == userId)
            .OrderBy(m => m.JoinedAt).ThenBy(m => m.TenantId)
            .ToListAsync(ct);

    public Task<int> CountOwnersAsync(Guid tenantId, CancellationToken ct = default)
        => _db.Members.IgnoreQueryFilters()
            .CountAsync(m => m.TenantId == tenantId && m.IsOwner && m.RemovedAt == null && m.SuspendedAt == null, ct);

    public Task<bool> IsSoleOwnerOfAnyActiveTenantAsync(Guid userId, CancellationToken ct = default)
        => _db.Members.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.UserId == userId && m.IsOwner && m.RemovedAt == null && m.SuspendedAt == null && m.Tenant.Status != TenantStatus.Archived)
            .AnyAsync(m => _db.Members.IgnoreQueryFilters().Count(o => o.TenantId == m.TenantId && o.IsOwner && o.RemovedAt == null && o.SuspendedAt == null) <= 1, ct);

    public Task<bool> HasDefaultAsync(Guid userId, CancellationToken ct = default)
        => _db.Members.IgnoreQueryFilters()
            .AnyAsync(m => m.UserId == userId && m.IsDefault && m.RemovedAt == null && m.SuspendedAt == null, ct);

    public Task<Guid?> FindPreferredTenantIdAsync(Guid userId, CancellationToken ct = default)
        => _db.Members.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.UserId == userId && m.RemovedAt == null && m.SuspendedAt == null && m.Tenant.Status == TenantStatus.Active)
            .OrderByDescending(m => m.IsDefault).ThenBy(m => m.JoinedAt).ThenBy(m => m.TenantId)
            .Select(m => (Guid?)m.TenantId)
            .FirstOrDefaultAsync(ct);

    public void Add(TenantMember member) => _db.Members.Add(member);

    public void Remove(TenantMember member) => _db.Members.Remove(member);
}