using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Persistence;

namespace CoreKit.Tenant.Services;

public sealed class TenantSlugLookup : ITenantSlugLookup
{
    private const int PageSize = 200;
    private readonly ITenantRepository _tenants;
    public TenantSlugLookup(ITenantRepository tenants) => _tenants = tenants;

    public async Task<IReadOnlyList<Guid>> ListAllTenantIdsAsync(CancellationToken ct = default)
    {
        var all = new List<Guid>();
        for (int page = 1; ; page++)
        {
            var (ids, total) = await _tenants.ListIdsAsync(page, PageSize, ct);
            all.AddRange(ids);
            if (ids.Count == 0 || (long)page * PageSize >= total) break;
        }
        return all;
    }
}
