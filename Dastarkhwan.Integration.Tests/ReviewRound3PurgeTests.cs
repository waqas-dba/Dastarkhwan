using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Membership;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>Review R3 (M-5): purge attempts every module, aggregates
/// failures, and is resumable by re-firing (idempotent steps).</summary>
public sealed class ReviewRound3PurgeTests
{
    private sealed class FakeOrdersPurge : CoreKit.Orders.Contracts.ITenantDataPurge
    {
        public int Calls;
        public bool Fail;
        public Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
        {
            Calls++;
            return Fail
                ? Task.FromException(new InvalidOperationException("orders purge down"))
                : Task.CompletedTask;
        }
    }

    private sealed class FakeStorePurge : CoreKit.Store.Contracts.ITenantDataPurge
    {
        public int Calls;
        public Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Purge_AttemptsAllModules_AggregatesFailure_ResumeSucceeds()
    {
        var orders = new FakeOrdersPurge { Fail = true };
        var store = new FakeStorePurge();
        var services = new ServiceCollection()
            .AddSingleton<CoreKit.Orders.Contracts.ITenantDataPurge>(orders)
            .AddSingleton<CoreKit.Store.Contracts.ITenantDataPurge>(store)
            .BuildServiceProvider();
        var handler = new TenantDeletedToModulePurge(services);
        var evt = new TenantDeleted(Guid.NewGuid(), DateTime.UtcNow);

        var ex = await Assert.ThrowsAsync<AggregateException>(() => handler.HandleAsync(evt));
        Assert.Single(ex.InnerExceptions);
        Assert.Equal(1, orders.Calls);
        Assert.Equal(1, store.Calls); // later module still attempted

        orders.Fail = false;
        await handler.HandleAsync(evt); // re-fire resumes and completes
        Assert.Equal(2, orders.Calls);
        Assert.Equal(2, store.Calls); // idempotent re-run
    }
}
