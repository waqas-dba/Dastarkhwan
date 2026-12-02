namespace CoreKit.Tenant.Persistence;

public interface ITenantRepository
{
    /// <summary>Read-only.</summary>
    Task<TenantEntity?> FindByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>Read-only batch lookup.</summary>
    Task<IReadOnlyList<TenantEntity>> FindByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>Read-only. The slug must already be normalized.</summary>
    Task<TenantEntity?> FindBySlugAsync(string slug, CancellationToken ct = default);

    /// <summary>Tracked: change it, then save through the unit of work.</summary>
    Task<TenantEntity?> FindForUpdateAsync(Guid id, CancellationToken ct = default);

    Task<bool> SlugExistsAsync(string slug, Guid? excludingTenantId, CancellationToken ct = default);

    Task<(IReadOnlyList<TenantEntity> Items, int TotalCount)> ListAsync(
        string? search, TenantStatus? status, int page, int pageSize, CancellationToken ct = default);

    /// <summary>Read-only Id projection: pages tenant ids without materializing tenant entities.</summary>
    Task<(IReadOnlyList<Guid> Ids, int TotalCount)> ListIdsAsync(
        int page, int pageSize, CancellationToken ct = default);

    void Add(TenantEntity tenant);

    void Remove(TenantEntity tenant);
}

public sealed class TenantRepository : ITenantRepository
{
    private readonly TenantDbContext _db;

    public TenantRepository(TenantDbContext db) => _db = db;

    public Task<TenantEntity?> FindByIdAsync(Guid id, CancellationToken ct = default)
        => _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);

    public async Task<IReadOnlyList<TenantEntity>> FindByIdsAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return Array.Empty<TenantEntity>();

        return await _db.Tenants.AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .ToListAsync(ct);
    }

    public Task<TenantEntity?> FindBySlugAsync(string slug, CancellationToken ct = default)
        => _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Slug == slug, ct);

    public Task<TenantEntity?> FindForUpdateAsync(Guid id, CancellationToken ct = default)
        => _db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<bool> SlugExistsAsync(string slug, Guid? excludingTenantId, CancellationToken ct = default)
        => _db.Tenants.AnyAsync(
            t => t.Slug == slug && (excludingTenantId == null || t.Id != excludingTenantId.Value), ct);

    public async Task<(IReadOnlyList<TenantEntity> Items, int TotalCount)> ListAsync(
        string? search, TenantStatus? status, int page, int pageSize, CancellationToken ct = default)
    {
        var query = _db.Tenants.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(t => t.Slug.Contains(term) || t.Name.ToLower().Contains(term));
        }

        if (status.HasValue)
            query = query.Where(t => t.Status == status.Value);

        var totalCount = await query.CountAsync(ct);

        var skip = (int)Math.Min(
            ((long)page - 1) * pageSize,
            int.MaxValue);

        var items = await query
            .OrderBy(t => t.Slug)
            .Skip(skip)
            .Take(pageSize)
            .ToListAsync(ct);

        return (items, totalCount);
    }

    public async Task<(IReadOnlyList<Guid> Ids, int TotalCount)> ListIdsAsync(
        int page, int pageSize, CancellationToken ct = default)
    {
        var query = _db.Tenants.AsNoTracking();

        var totalCount = await query.CountAsync(ct);

        var skip = (int)Math.Min(
            ((long)page - 1) * pageSize,
            int.MaxValue);

        // Order by Id so paging over the projection is stable; callers of the id list
        // (startup reconciliation) are order-insensitive.
        var ids = await query
            .OrderBy(t => t.Id)
            .Select(t => t.Id)
            .Skip(skip)
            .Take(pageSize)
            .ToListAsync(ct);

        return (ids, totalCount);
    }

    public void Add(TenantEntity tenant) => _db.Tenants.Add(tenant);

    public void Remove(TenantEntity tenant) => _db.Tenants.Remove(tenant);
}