using CoreKit.Tenant.Abstractions;
using CoreKit.Access.Contracts;

namespace CoreKit.Tenant.Tests.Support;

public sealed class FixedTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FixedTimeProvider(DateTimeOffset now) => _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class FakeTenantActor : ITenantActor
{
    public Guid? UserId { get; set; }

    public bool IsAuthenticated { get; set; } = false;

    public bool IsPlatformAdmin { get; set; }

    public Task<bool> IsPlatformAdminAsync(CancellationToken ct = default) => Task.FromResult(IsPlatformAdmin);
}

public sealed class FakePermissionChecker : IPermissionChecker
{
    private readonly ISet<string> _permissions = new HashSet<string>(StringComparer.Ordinal);

    public FakePermissionChecker(params string[] permissions)
    {
        foreach (var permission in permissions)
            _permissions.Add(permission);
    }

    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(_permissions.Contains(permission));

    public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(_permissions.Contains(permission));

    public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(_permissions.Contains(permission));
}

public sealed class FakeTenantPermissionChecker : ITenantPermissionChecker
{
    private readonly ISet<string> _permissions = new HashSet<string>(StringComparer.Ordinal);

    public FakeTenantPermissionChecker(params string[] permissions)
    {
        foreach (var permission in permissions)
            _permissions.Add(permission);
    }

    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(_permissions.Contains(permission));

    public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(_permissions.Contains(permission));

    public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(_permissions.Contains(permission));
}

/// <summary>Stands in for the host-provided current user from the shared kernel.</summary>
public sealed class FakeCurrentUserService : ICurrentUser
{
    public Guid? UserId { get; set; }

    public IReadOnlyCollection<string> Permissions { get; set; } = Array.Empty<string>();

    public bool IsAuthenticated => UserId is not null;
}

public sealed class RecordingHandler<TEvent> : ITenantEventHandler<TEvent> where TEvent : ITenantEvent
{
    private readonly List<ITenantEvent> _sink;

    public RecordingHandler(List<ITenantEvent> sink) => _sink = sink;

    public Task HandleAsync(TEvent tenantEvent, CancellationToken ct = default)
    {
        _sink.Add(tenantEvent);
        return Task.CompletedTask;
    }
}

public sealed class ThrowingHandler<TEvent> : ITenantEventHandler<TEvent> where TEvent : ITenantEvent
{
    private readonly Exception _exception;

    public ThrowingHandler(Exception exception) => _exception = exception;

    public Task HandleAsync(TEvent tenantEvent, CancellationToken ct = default) => throw _exception;
}

public static class ResultAssert
{
    public static T Ok<T>(TenantResult<T> result)
    {
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    public static void Ok(TenantResult result) => Assert.True(result.IsSuccess, result.Error?.Message);

    public static void Fails(TenantResult result, TenantErrorKind kind, string? code = null)
    {
        Assert.True(result.IsFailure, "Expected a failure but the call succeeded.");
        Assert.Equal(kind, result.Error!.Kind);

        if (code is not null)
            Assert.Equal(code, result.Error.Code);
    }
}

/// <summary>
/// Harness accessor carrying the test context as a plain instance property —
/// deliberately NOT the real <see cref="HttpContextAccessor"/>. The real
/// accessor is backed by a static AsyncLocal shared by every accessor
/// instance on the async flow, so a context installed by one construction is
/// visible to every other accessor on that flow, and an "empty" accessor is
/// empty only if nothing earlier on the flow set the slot. Instance state
/// removes the shared slot entirely: the context this fake was given is the
/// context every read through it returns. Production never hits the trap —
/// DI supplies ONE accessor and the pipeline sets it once per request. This
/// fake models exactly that contract. The parameterless construction models
/// an actorless caller (null context). Adopted as the suite standard in
/// D-097, in the same shape as the Store/Catalog/Subscription fakes.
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
