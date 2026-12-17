namespace CoreKit.Tenant.Persistence;

public interface ITenantRepository
{
    /// <summary>Read-only.</summary>
    Task<TenantEntity?> FindByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>Read-only batch lookup.</summary>
    Task<IReadOnlyList<TenantEntity>> FindByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>Tracked: change it, then save through the unit of work.</summary>
    Task<TenantEntity?> FindForUpdateAsync(Guid id, CancellationToken ct = default);

    Task<(IReadOnlyList<TenantEntity> Items, int TotalCount)> ListAsync(
        string? search, TenantStatus? status, int page, int pageSize, CancellationToken ct = default,
        string? sortBy = null, bool sortDescending = false);

    /// <summary>Read-only Id projection: pages tenant ids without materializing tenant entities.</summary>
    Task<(IReadOnlyList<Guid> Ids, int TotalCount)> ListIdsAsync(
        int page, int pageSize, CancellationToken ct = default);

    /// <summary>
    /// Case-insensitive name existence check. When <paramref name="excludeId"/> is supplied that tenant is
    /// ignored, so a rename can be checked against every other tenant.
    /// </summary>
    Task<bool> ExistsByNameAsync(string name, Guid? excludeId = null, CancellationToken ct = default);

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

    public Task<TenantEntity?> FindForUpdateAsync(Guid id, CancellationToken ct = default)
        => _db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);

    public async Task<(IReadOnlyList<TenantEntity> Items, int TotalCount)> ListAsync(
        string? search, TenantStatus? status, int page, int pageSize, CancellationToken ct = default,
        string? sortBy = null, bool sortDescending = false)
    {
        var query = _db.Tenants.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            // B9: an exact tenant id finds that tenant too (support
            // pastes ids from audit rows); name substring otherwise.
            if (Guid.TryParse(search.Trim(), out var exactId))
                query = query.Where(t => t.Id == exactId || t.Name.ToLower().Contains(term));
            else
                query = query.Where(t => t.Name.ToLower().Contains(term));
        }

        if (status.HasValue)
            query = query.Where(t => t.Status == status.Value);

        var totalCount = await query.CountAsync(ct);

        var skip = (int)Math.Min(
            ((long)page - 1) * pageSize,
            int.MaxValue);

        // B9 (UX-048): server sort so paging stays truthful; name is
        // the tie-breaker for a stable order across pages.
        IOrderedQueryable<TenantEntity> ordered = (sortBy?.Trim().ToLowerInvariant(), sortDescending) switch
        {
            ("joined", true) => query.OrderByDescending(t => t.CreatedAt).ThenBy(t => t.Name),
            ("joined", false) => query.OrderBy(t => t.CreatedAt).ThenBy(t => t.Name),
            ("status", true) => query.OrderByDescending(t => t.Status).ThenBy(t => t.Name),
            ("status", false) => query.OrderBy(t => t.Status).ThenBy(t => t.Name),
            (_, true) => query.OrderByDescending(t => t.Name),
            _ => query.OrderBy(t => t.Name),
        };

        var items = await ordered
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

    public async Task<bool> ExistsByNameAsync(string name, Guid? excludeId = null, CancellationToken ct = default)
    {
        var normalized = TenantEntity.NormalizeName(name);
        var query = _db.Tenants.AsNoTracking().Where(t => t.NormalizedName == normalized);

        if (excludeId.HasValue)
            query = query.Where(t => t.Id != excludeId.Value);

        return await query.AnyAsync(ct);
    }
}