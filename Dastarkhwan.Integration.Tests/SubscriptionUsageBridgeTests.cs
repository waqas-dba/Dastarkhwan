using System.Reflection;
using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// P2-3: the subscription usage bridge must fail closed (-1 = unknown)
/// for employee usage when the tenant is not Active or cannot be
/// resolved. Counting a suspended tenant reports 0 staff (the fresh
/// membership read returns nobody), which would let an employee-limit
/// reduction through against seats that still exist.
/// </summary>
public sealed class SubscriptionUsageBridgeTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private sealed class FakeStoreUsageReader : IStoreUsageReader
    {
        public Task<StoreUsageDto?> GetUsageAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<StoreUsageDto?>(new StoreUsageDto(1, false, false, false, false, false));
    }

    private sealed class FakeBranchResolver : IBranchResolver
    {
        public Task<StoreBranchSummary?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult<StoreBranchSummary?>(null);
        public Task<StoreBranchSummary?> GetMainBranchAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<StoreBranchSummary?>(null);
        public Task<IReadOnlyList<StoreBranchSummary>> ListBranchesAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<StoreBranchSummary>>(Array.Empty<StoreBranchSummary>());
    }

    private sealed class FakeMembershipReader : ITenantMembershipReader
    {
        public Task<TenantMemberInfo?> FindAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
            => Task.FromResult<TenantMemberInfo?>(null);
        public Task<TenantMemberInfo?> FindFreshAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
            => Task.FromResult<TenantMemberInfo?>(null);
        public Task<IReadOnlyList<(Guid TenantId, bool IsOwner, long MembershipGeneration)>>
            ListForUserIncludingRemovedAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(Guid, bool, long)>>(
                Array.Empty<(Guid, bool, long)>());
    }

    private sealed class FakeTenantInfoProvider(TenantStatus? status) : ITenantInfoProvider
    {
        public Task<TenantInfo?> GetByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(status is { } s ? new TenantInfo(id, "Shop", s) : null);
        public Task<IReadOnlyDictionary<Guid, TenantInfo>> GetByIdsAsync(
            IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<Guid, TenantInfo>>(
                new Dictionary<Guid, TenantInfo>());
    }

    /// <summary>IAccessService is never reached in these cases (no
    /// branches / short-circuit); a proxy that throws proves it.</summary>
    private class ThrowingAccessProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new InvalidOperationException("Access must not be consulted here.");
    }

    private static async Task<int> MaxEmployeesAsync(TenantStatus? status)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IStoreUsageReader, FakeStoreUsageReader>();
        services.AddSingleton<IBranchResolver, FakeBranchResolver>();
        services.AddSingleton<ITenantMembershipReader, FakeMembershipReader>();
        services.AddSingleton<ITenantInfoProvider>(new FakeTenantInfoProvider(status));
        services.AddSingleton(DispatchProxy.Create<IAccessService, ThrowingAccessProxy>());
        services.AddDastarkhwanIntegration();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<ISubscriptionUsagePort>();
        var usage = await port.GetUsageAsync(TenantId);
        Assert.NotNull(usage);
        return usage!.MaxEmployeesOnBranch;
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Pending)]
    [InlineData(TenantStatus.Archived)]
    public async Task Non_active_tenant_employee_usage_fails_closed(TenantStatus status)
        => Assert.Equal(-1, await MaxEmployeesAsync(status));

    [Fact]
    public async Task Unresolvable_tenant_employee_usage_fails_closed()
        => Assert.Equal(-1, await MaxEmployeesAsync(null));

    [Fact]
    public async Task Active_tenant_with_no_branches_counts_zero()
        => Assert.Equal(0, await MaxEmployeesAsync(TenantStatus.Active));
}
