namespace CoreKit.Tenant.Persistence;

public interface ITenantSettingRepository
{
    /// <summary>Read-only, ordered by key.</summary>
    Task<IReadOnlyList<TenantSetting>> ListAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Read-only.</summary>
    Task<TenantSetting?> FindAsync(Guid tenantId, string key, CancellationToken ct = default);

    /// <summary>Tracked.</summary>
    Task<TenantSetting?> FindForUpdateAsync(Guid tenantId, string key, CancellationToken ct = default);

    /// <summary>Tracked. Keys that do not exist are simply missing from the result.</summary>
    Task<IReadOnlyList<TenantSetting>> FindManyForUpdateAsync(
        Guid tenantId, IReadOnlyCollection<string> keys, CancellationToken ct = default);

    Task<int> CountAsync(Guid tenantId, CancellationToken ct = default);

    void Add(TenantSetting setting);

    void Remove(TenantSetting setting);
}

public sealed class TenantSettingRepository : ITenantSettingRepository
{
    private readonly TenantDbContext _db;

    public TenantSettingRepository(TenantDbContext db) => _db = db;

    // Registry primitives (D-081): every query names its tenant explicitly and the caller is
    // authorized by TenantAccessGuard (a platform administrator legitimately acts with no
    // tenant resolved), so the queries bypass the context's fail-closed filter explicitly.
    // The filter remains the backstop for un-parameterized access.

    public async Task<IReadOnlyList<TenantSetting>> ListAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Settings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .OrderBy(s => s.Key)
            .ToListAsync(ct);

    public Task<TenantSetting?> FindAsync(Guid tenantId, string key, CancellationToken ct = default)
        => _db.Settings.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Key == key, ct);

    public Task<TenantSetting?> FindForUpdateAsync(Guid tenantId, string key, CancellationToken ct = default)
        => _db.Settings.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Key == key, ct);

    public async Task<IReadOnlyList<TenantSetting>> FindManyForUpdateAsync(
        Guid tenantId, IReadOnlyCollection<string> keys, CancellationToken ct = default)
        => await _db.Settings.IgnoreQueryFilters()
            .Where(s => s.TenantId == tenantId && keys.Contains(s.Key))
            .ToListAsync(ct);

    public Task<int> CountAsync(Guid tenantId, CancellationToken ct = default)
        => _db.Settings.IgnoreQueryFilters().CountAsync(s => s.TenantId == tenantId, ct);

    public void Add(TenantSetting setting) => _db.Settings.Add(setting);

    public void Remove(TenantSetting setting) => _db.Settings.Remove(setting);
}