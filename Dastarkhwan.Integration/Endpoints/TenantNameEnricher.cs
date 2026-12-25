using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// Stamps TenantName onto subscription rows (D-146C). Tenant names are
/// Tenant's fact, so Subscription DTOs arrive with TenantName null and this
/// endpoint layer composes the name from Tenant's contract — the same
/// pattern as DuePaymentShareEnricher's OwnerWhatsAppUrl. Names resolve
/// once per distinct tenant on the page (page-bounded indexed reads, never
/// per row); a tenant that cannot be resolved leaves the name null and the
/// client falls back to the short id.
/// </summary>
public static class TenantNameEnricher
{
    public static async Task<StorePage<PlatformStoreDomainDto>> EnrichAsync(
        StorePage<PlatformStoreDomainDto> page, ITenantService tenants, CancellationToken ct = default)
    {
        if (page.Items.Count == 0) return page;
        var names = await ResolveAsync(page.Items.Select(x => x.TenantId), tenants, ct);
        return page with
        {
            Items = page.Items.Select(row => names.TryGetValue(row.TenantId, out var name)
                ? row with { TenantName = name }
                : row).ToList()
        };
    }

    public static async Task<SubscriptionPage<SubscriptionSummaryDto>> EnrichAsync(
        SubscriptionPage<SubscriptionSummaryDto> page, ITenantService tenants, CancellationToken ct = default)
    {
        if (page.Items.Count == 0) return page;
        var names = await ResolveAsync(page.Items.Select(x => x.TenantId), tenants, ct);
        return page with
        {
            Items = page.Items.Select(row => names.TryGetValue(row.TenantId, out var name)
                ? row with { TenantName = name }
                : row).ToList()
        };
    }

    public static async Task<SubscriptionPage<DuePaymentDto>> EnrichAsync(
        SubscriptionPage<DuePaymentDto> page, ITenantService tenants, CancellationToken ct = default)
    {
        if (page.Items.Count == 0) return page;
        var names = await ResolveAsync(page.Items.Select(x => x.TenantId), tenants, ct);
        return page with
        {
            Items = page.Items.Select(row => names.TryGetValue(row.TenantId, out var name)
                ? row with { TenantName = name }
                : row).ToList()
        };
    }

    public static async Task<SubscriptionPage<ManualPaymentDto>> EnrichAsync(
        SubscriptionPage<ManualPaymentDto> page, ITenantService tenants, CancellationToken ct = default)
    {
        if (page.Items.Count == 0) return page;
        var names = await ResolveAsync(
            page.Items.Where(x => x.TenantId is not null).Select(x => x.TenantId!.Value), tenants, ct);
        return page with
        {
            Items = page.Items.Select(row => row.TenantId is { } tenantId
                    && names.TryGetValue(tenantId, out var name)
                ? row with { TenantName = name }
                : row).ToList()
        };
    }

    /// <summary>BILL-06 statement list (#13): cross-tenant summary
    /// rows carry tenant identity, resolved per distinct tenant.</summary>
    public static async Task<SubscriptionPage<CommissionStatementDto>> EnrichAsync(
        SubscriptionPage<CommissionStatementDto> page, ITenantService tenants,
        CancellationToken ct = default)
    {
        if (page.Items.Count == 0) return page;
        var names = await ResolveAsync(page.Items.Select(x => x.TenantId), tenants, ct);
        return page with
        {
            Items = page.Items.Select(row => names.TryGetValue(row.TenantId, out var name)
                ? row with { TenantName = name }
                : row).ToList()
        };
    }

    /// <summary>BILL-06 statement detail (#14): same tenant
    /// identity composition on the embedded summary.</summary>
    public static async Task<CommissionStatementDetailDto> EnrichAsync(
        CommissionStatementDetailDto detail, ITenantService tenants,
        CancellationToken ct = default)
    {
        var names = await ResolveAsync(new[] { detail.Statement.TenantId }, tenants, ct);
        return names.TryGetValue(detail.Statement.TenantId, out var name)
            ? detail with { Statement = detail.Statement with { TenantName = name } }
            : detail;
    }

    /// <summary>The tenant-plane reads (current/history): every row is the
    /// caller's own tenant, so one GetCurrentAsync resolves the name.</summary>
    public static async Task<SubscriptionResult<SubscriptionSummaryDto>> EnrichCurrentAsync(
        SubscriptionResult<SubscriptionSummaryDto> result, ITenantService tenants, CancellationToken ct = default)
    {
        if (!result.IsSuccess) return result;
        var tenant = await tenants.GetCurrentAsync(ct);
        return tenant.IsSuccess
            ? SubscriptionResult<SubscriptionSummaryDto>.Success(result.Value! with { TenantName = tenant.Value!.Name })
            : result;
    }

    public static async Task<SubscriptionPage<SubscriptionSummaryDto>> EnrichCurrentPageAsync(
        SubscriptionPage<SubscriptionSummaryDto> page, ITenantService tenants, CancellationToken ct = default)
    {
        if (page.Items.Count == 0) return page;
        var tenant = await tenants.GetCurrentAsync(ct);
        if (!tenant.IsSuccess) return page;
        return page with { Items = page.Items.Select(row => row with { TenantName = tenant.Value!.Name }).ToList() };
    }

    private static async Task<Dictionary<Guid, string>> ResolveAsync(
        IEnumerable<Guid> tenantIds, ITenantService tenants, CancellationToken ct)
    {
        var names = new Dictionary<Guid, string>();
        foreach (var tenantId in tenantIds.Distinct())
        {
            var tenant = await tenants.GetAsync(tenantId, ct);
            if (tenant.IsSuccess) names[tenantId] = tenant.Value!.Name;
        }
        return names;
    }
}
