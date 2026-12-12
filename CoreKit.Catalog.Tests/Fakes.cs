using System.Security.Claims;
using CoreKit.Catalog.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Harness accessor carrying the test actor's context as a plain instance
/// property — deliberately NOT the real <see cref="HttpContextAccessor"/>.
/// The real accessor is backed by a static AsyncLocal: a context installed
/// inside one async method (the seed, a setup helper) is scoped to that
/// method's continuation chain and does NOT flow back to the caller awaiting
/// it, so a service built by a helper and used after the helper returns reads
/// a null context and silently loses its actor; and since every accessor
/// instance shares the one static holder, an interleaved construction in the
/// flow can replace the very context a held service reads through
/// it (the D-092/D-093 traps).
/// While the Catalog guard treated a missing actor as "no guard applies" the
/// loss was invisible; the B-02 fail-closed hardening (0ffae26) made it a
/// catalog.forbidden on every later call through the stale service and an
/// empty page on guarded list calls (D-094: the five CI #212 failures).
/// Production never hits this — DI supplies ONE accessor and the pipeline
/// sets it once per request. This fake models exactly that contract: the
/// context it was given, read through the instance, stable in every flow.
/// The parameterless construction models an actorless caller (null context).
/// </summary>
public sealed class TestHttpContextAccessor : IHttpContextAccessor
{
    public TestHttpContextAccessor() { }

    public TestHttpContextAccessor(Guid actorId)
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("sub", actorId.ToString()) }, "test"))
        };
    }

    public HttpContext? HttpContext { get; set; }
}

/// <summary>
/// Test double for the Catalog permission port (D-076). Either allows everything
/// (the privileged-operator harness) or allows only the named permissions. The
/// standard, fresh and platform variants answer INDEPENDENTLY and every check is
/// recorded, so a test can prove a write path used the fresh (cache-bypassing)
/// check rather than the standard one. Mirrors FakeStorePermissionChecker.
/// </summary>
public sealed class FakeCatalogPermissionChecker : ICatalogPermissionChecker
{
    private readonly bool _allowAll;
    private readonly HashSet<string> _allowed;

    public FakeCatalogPermissionChecker(bool allowAll = false, params string[] allowed)
    {
        _allowAll = allowAll;
        _allowed = new HashSet<string>(allowed, StringComparer.Ordinal);
        FreshAllowed = new HashSet<string>(_allowed, StringComparer.Ordinal);
        PlatformAllowed = new HashSet<string>(_allowed, StringComparer.Ordinal);
    }

    /// <summary>Permissions the FRESH check grants. Starts as a copy of the standard set.</summary>
    public HashSet<string> FreshAllowed { get; }

    /// <summary>Permissions the PLATFORM check grants. Starts as a copy of the standard set.</summary>
    public HashSet<string> PlatformAllowed { get; }

    /// <summary>Every permission asked through the standard check, in call order.</summary>
    public List<string> StandardChecks { get; } = new();

    /// <summary>Every permission asked through the fresh check, in call order.</summary>
    public List<string> FreshChecks { get; } = new();

    /// <summary>Every permission asked through the platform check, in call order.</summary>
    public List<string> PlatformChecks { get; } = new();

    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
    {
        StandardChecks.Add(permission);
        return Task.FromResult(_allowAll || _allowed.Contains(permission));
    }

    public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
    {
        FreshChecks.Add(permission);
        return Task.FromResult(_allowAll || FreshAllowed.Contains(permission));
    }

    public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
    {
        PlatformChecks.Add(permission);
        return Task.FromResult(_allowAll || PlatformAllowed.Contains(permission));
    }
}

/// <summary>
/// Test double for the T-3 tenant-status port. Every tenant answers Active unless
/// it is placed in <see cref="NonActive"/>, or the checker is made to throw —
/// mirroring how the Integration bridge fails closed when Tenant cannot answer.
/// </summary>
public sealed class FakeCatalogTenantStatusChecker : ICatalogTenantStatusChecker
{
    public HashSet<Guid> NonActive { get; } = new();
    public bool ThrowOnCheck { get; set; }

    public Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
        => ThrowOnCheck
            ? throw new InvalidOperationException("tenant status unavailable")
            : Task.FromResult(!NonActive.Contains(tenantId));
}

/// <summary>
/// Test double for Store's resolver contracts: a tenant's store and its branches,
/// registered explicitly by the test. Unregistered tenants/branches answer null,
/// exactly like the real resolvers.
/// </summary>
public sealed class FakeStoreGateway : IStoreResolver, IBranchResolver
{
    private readonly Dictionary<Guid, StoreSummary> _stores = new();
    private readonly Dictionary<(Guid TenantId, Guid BranchId), StoreBranchSummary> _branches = new();

    public StoreSummary AddStore(Guid tenantId, StoreStatus status = StoreStatus.Active, bool isPublic = true, string slug = "al-noor")
    {
        // One store per tenant (D-048): registering the same tenant twice returns
        // the SAME store — a second registration must never mint a second StoreId
        // and strand earlier data under a phantom store.
        if (_stores.TryGetValue(tenantId, out var existing)) return existing;
        var summary = new StoreSummary(Guid.NewGuid(), tenantId, slug, status, isPublic);
        _stores[tenantId] = summary;
        return summary;
    }

    public StoreBranchSummary AddBranch(Guid tenantId, Guid storeId, string code = "main", string name = "Main Branch",
        StoreBranchStatus status = StoreBranchStatus.Active, bool isMain = true)
    {
        var summary = new StoreBranchSummary(Guid.NewGuid(), storeId, tenantId, code, name, status, isMain);
        _branches[(tenantId, summary.BranchId)] = summary;
        return summary;
    }

    /// <summary>Registers a branch under a caller-chosen id, for scenarios that
    /// must share one branch identity across several fakes and a snapshot.</summary>
    public StoreBranchSummary AddBranchWithId(Guid tenantId, Guid storeId, Guid branchId, string code = "main",
        string name = "Main Branch", StoreBranchStatus status = StoreBranchStatus.Active, bool isMain = true)
    {
        var summary = new StoreBranchSummary(branchId, storeId, tenantId, code, name, status, isMain);
        _branches[(tenantId, branchId)] = summary;
        return summary;
    }

    public Task<StoreSummary?> GetStoreByTenantAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(_stores.TryGetValue(tenantId, out var s) ? s : null);

    public Task<StoreStatus?> GetStoreStatusAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(_stores.TryGetValue(tenantId, out var s) ? s.Status : (StoreStatus?)null);

    public Task<StoreBranchSummary?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => Task.FromResult(_branches.TryGetValue((tenantId, branchId), out var b) ? b : null);

    public Task<StoreBranchSummary?> GetMainBranchAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<StoreBranchSummary?>(_branches.Values.FirstOrDefault(b => b.TenantId == tenantId && b.IsMain));

    public Task<IReadOnlyList<StoreBranchSummary>> ListBranchesAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StoreBranchSummary>>(
            _branches.Values.Where(b => b.TenantId == tenantId).ToArray());
}

/// <summary>
/// Test double for Subscription's entitlement reader: answers the configured DTO
/// per (tenant, key), or an unconfigured DTO by default — the fail-closed input.
/// </summary>
public sealed class FakeSubscriptionEntitlementReader : ISubscriptionEntitlementReader
{
    private readonly Dictionary<(Guid TenantId, string Key), EffectiveEntitlementDto> _answers = new();

    public void GrantBoolean(Guid tenantId, string key)
        => _answers[(tenantId, key)] = new EffectiveEntitlementDto(key, EntitlementType.Boolean,
            Configured: true, Unlimited: false, BooleanValue: true, NumericValue: null);

    public Task<EffectiveEntitlementDto> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult(_answers.TryGetValue((tenantId, featureKey), out var dto)
            ? dto
            : new EffectiveEntitlementDto(featureKey, EntitlementType.Boolean,
                Configured: false, Unlimited: false, BooleanValue: null, NumericValue: null));

    public async Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var dto = await GetEntitlementAsync(tenantId, featureKey, ct);
        return dto.Configured && dto.Type == EntitlementType.Boolean && dto.BooleanValue == true;
    }

    public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult<decimal?>(null);

    public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
        => Task.FromResult(false);

    public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<SubscriptionStatus?>(null);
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

/// <summary>
/// Test double for Store's public lookup (IStorePublicLookup, Catalog Phase 4):
/// only explicitly registered slugs/codes resolve — everything else answers the
/// generic null, exactly like the real visibility-gated lookup.
/// </summary>
public sealed class FakeStorePublicLookup : IStorePublicLookup
{
    private readonly Dictionary<string, StorePublicIdentity> _stores = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Slug, string Code), StorePublicBranchIdentity> _branches = new();

    public StorePublicIdentity AddStore(Guid tenantId, Guid storeId, string slug = "al-noor", string name = "Al Noor")
    {
        var identity = new StorePublicIdentity(storeId, tenantId, slug, name, DigitalMenuEnabled: true);
        _stores[slug] = identity;
        return identity;
    }

    public StorePublicBranchIdentity AddBranch(string slug, Guid branchId, string code = "main",
        string name = "Main Branch", bool isMain = true)
    {
        var identity = new StorePublicBranchIdentity(branchId, code, name, isMain, "Asia/Karachi");
        _branches[(slug, code)] = identity;
        return identity;
    }

    public Task<StorePublicIdentity?> GetPublicStoreAsync(string? slug, CancellationToken ct = default)
        => Task.FromResult(slug is not null && _stores.TryGetValue(slug, out var s) ? s : null);

    public Task<StorePublicBranchIdentity?> GetPublicBranchIdentityAsync(
        string? slug, string? branchCode, CancellationToken ct = default)
        => Task.FromResult(slug is not null && branchCode is not null
            && _branches.TryGetValue((slug, branchCode), out var b) ? b : null);

    public Task<StorePublicBranchIdentity?> GetPublicMainBranchIdentityAsync(
        string? slug, CancellationToken ct = default)
        => Task.FromResult(slug is not null && _stores.ContainsKey(slug)
            ? _branches.Values.FirstOrDefault(b => b.IsMain)
            : null);
}
