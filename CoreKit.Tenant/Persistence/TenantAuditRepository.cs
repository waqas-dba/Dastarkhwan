namespace CoreKit.Tenant.Persistence;

public interface ITenantAuditRepository
{
    void Add(TenantAuditEntry entry);

    /// <summary>Read-only, newest first.</summary>
    Task<(IReadOnlyList<TenantAuditEntry> Items, int TotalCount)> ListAsync(
        Guid tenantId, int page, int pageSize, CancellationToken ct = default);
}

public sealed class TenantAuditRepository : ITenantAuditRepository
{
    private readonly TenantDbContext _db;

    public TenantAuditRepository(TenantDbContext db) => _db = db;

    public void Add(TenantAuditEntry entry) => _db.AuditEntries.Add(entry);

    public async Task<(IReadOnlyList<TenantAuditEntry> Items, int TotalCount)> ListAsync(
        Guid tenantId, int page, int pageSize, CancellationToken ct = default)
    {
        var skip = (int)Math.Min(
            ((long)page - 1) * pageSize,
            int.MaxValue);

        // Registry primitive (D-081): the tenant is named explicitly and the caller is
        // authorized by TenantAccessGuard, so the query bypasses the context's fail-closed
        // filter explicitly; the filter remains the backstop for un-parameterized access.
        var query = _db.AuditEntries.IgnoreQueryFilters().AsNoTracking().Where(a => a.TenantId == tenantId);

        var totalCount = await query.CountAsync(ct);

        var items = await query
            .OrderByDescending(a => a.OccurredAt).ThenBy(a => a.Id)
            .Skip(skip)
            .Take(pageSize)
            .ToListAsync(ct);

        return (items, totalCount);
    }
}