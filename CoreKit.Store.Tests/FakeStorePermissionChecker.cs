using System.Security.Claims;
using CoreKit.Store.Contracts;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;

namespace CoreKit.Store.Tests;

/// <summary>
/// Test double for the Store permission port (D-048). Either allows everything
/// (the privileged-operator harness) or allows only the named permissions.
/// Mirrors FakeSubscriptionPermissionChecker.
///
/// ST-02 upgrade (spec §G/§B.3 — the #1 fake to upgrade before ST-02): the standard,
/// fresh and platform variants now answer INDEPENDENTLY and every check is recorded,
/// so a test can prove a write path used the fresh (cache-bypassing) check rather
/// than the standard one. By default the fresh and platform sets mirror the standard
/// set, which preserves the pre-upgrade behaviour of every existing test; a test
/// diverges them through <see cref="FreshAllowed"/> / <see cref="PlatformAllowed"/>.
/// </summary>
public sealed class FakeStorePermissionChecker : IStorePermissionChecker
{
    private readonly bool _allowAll;
    private readonly HashSet<string> _allowed;

    public FakeStorePermissionChecker(bool allowAll = false, params string[] allowed)
    {
        _allowAll = allowAll;
        _allowed = new HashSet<string>(allowed, StringComparer.Ordinal);
        FreshAllowed = new HashSet<string>(_allowed, StringComparer.Ordinal);
        PlatformAllowed = new HashSet<string>(_allowed, StringComparer.Ordinal);
    }

    /// <summary>Permissions the FRESH check grants. Starts as a copy of the standard
    /// set; remove or add entries to make the fresh answer diverge from the standard one.</summary>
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
/// Test double for the ST-03 tenant-status port (T-3 / STR-SEC-009). Every tenant
/// answers Active unless it is placed in <see cref="NonActive"/>, or the checker is
/// made to throw — mirroring how the Integration bridge fails closed when Tenant
/// cannot answer.
/// </summary>
public sealed class FakeStoreTenantStatusChecker : IStoreTenantStatusChecker
{
    public HashSet<Guid> NonActive { get; } = new();
    public bool ThrowOnCheck { get; set; }

    public Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
        => ThrowOnCheck
            ? throw new InvalidOperationException("tenant status unavailable")
            : Task.FromResult(!NonActive.Contains(tenantId));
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

/// <summary>
/// Harness accessor carrying the test actor's context as a plain instance
/// property — deliberately NOT the real <see cref="HttpContextAccessor"/>.
/// The real accessor stores the context in a STATIC AsyncLocal holder shared
/// by every accessor instance on the async flow, and its setter CLEARS the
/// previous holder's context: a service built before another Service() call
/// then reads back a null context and silently loses its actor (the D-092
/// lesson, first recorded in the Subscription harness). While the service
/// guard treated a missing actor as "no guard applies" the loss was
/// invisible; the B-02 fail-closed hardening (0ffae26) made it a
/// store.forbidden on every later call through the stale service (D-093).
/// Production never hits this — DI supplies ONE accessor and the pipeline
/// sets it once per request. This fake models exactly that contract: the
/// context it was given, stable for the life of the test instance, immune
/// to interleavings between service constructions.
/// </summary>
public sealed class TestHttpContextAccessor : IHttpContextAccessor
{
    /// <summary>Models an actorless caller: no context at all (null), held as
    /// instance state — never the ambient AsyncLocal the real accessor would
    /// read back. Added in D-097 so the actorless shape is expressible in this
    /// suite exactly as in Catalog's fake.</summary>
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
