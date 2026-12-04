using CoreKit.Store.Contracts;
using CoreKit.Tenant.Abstractions;

namespace CoreKit.Store.Tests;

/// <summary>
/// Test double for the Store permission port (D-048). Either allows everything
/// (the privileged-operator harness) or allows only the named permissions; the scope
/// and freshness variants all answer the same way — denial tests deny across the board.
/// Mirrors FakeSubscriptionPermissionChecker.
/// </summary>
public sealed class FakeStorePermissionChecker : IStorePermissionChecker
{
    private readonly bool _allowAll;
    private readonly HashSet<string> _allowed;

    public FakeStorePermissionChecker(bool allowAll = false, params string[] allowed)
    {
        _allowAll = allowAll;
        _allowed = new HashSet<string>(allowed, StringComparer.Ordinal);
    }

    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(_allowAll || _allowed.Contains(permission));

    public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(_allowAll || _allowed.Contains(permission));

    public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(_allowAll || _allowed.Contains(permission));
}

/// <summary>Test double for Tenant's existence lookup: only the registered ids exist.</summary>
public sealed class FakeTenantIdLookup : ITenantIdLookup
{
    private readonly HashSet<Guid> _known;

    public FakeTenantIdLookup(HashSet<Guid> known) => _known = known;

    public Task<IReadOnlyList<Guid>> ListAllTenantIdsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Guid>>(_known.ToArray());

    public Task<bool> ExistsAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(_known.Contains(tenantId));
}

public sealed class TestTenant : ICurrentTenant
{
    public Guid? Id { get; set; }
    public bool IsResolved => Id.HasValue;
    public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
    public IDisposable Change(Guid? tenantId) { var previous = Id; Id = tenantId; return new Restore(this, previous); }
    private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable { public void Dispose() => tenant.Id = previous; }
}

public sealed class TestTime : TimeProvider
{
    public DateTimeOffset Now { get; set; }
    public override DateTimeOffset GetUtcNow() => Now;
}
