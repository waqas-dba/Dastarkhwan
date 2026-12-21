using CoreKit.Access.Contracts;

namespace CoreKit.Access.Tests.Support;

public sealed class FixedTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FixedTimeProvider(DateTimeOffset now) => _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class FakeCurrentUser : IAccessCurrentUser
{
    public Guid? UserId { get; set; }

    public bool? IsAuthenticatedOverride { get; set; }

    public bool IsAuthenticated => IsAuthenticatedOverride ?? UserId is not null;
}

public sealed class FakeScopeContext : IAccessScopeContext
{
    public AccessScope? Current { get; set; }
}

/// <summary>Membership the test controls directly. Counts lookups, so tests can see what the cache saved.</summary>
public sealed class FakeMembership : IAccessMembership
{
    private readonly Dictionary<(AccessScope, Guid), AccessMember> _members = new();
    private readonly HashSet<AccessScope> _suspendedScopes = new();

    public int Lookups { get; private set; }

    public void Set(AccessScope scope, Guid userId, bool isOwner = false, long membershipGeneration = 1)
        => _members[(scope, userId)] = new AccessMember(isOwner, membershipGeneration);

    public void Remove(AccessScope scope, Guid userId) => _members.Remove((scope, userId));

    /// <summary>Mark a scope suspended: the ordinary leg answers null
    /// (Active-only provider), the allowing-suspended leg still
    /// answers — modelling the real tenant provider distinctly.</summary>
    public void SuspendScope(AccessScope scope) => _suspendedScopes.Add(scope);

    public Task<AccessMember?> FindAsync(AccessScope scope, Guid userId, CancellationToken ct = default)
    {
        Lookups++;
        if (_suspendedScopes.Contains(scope))
            return Task.FromResult<AccessMember?>(null);
        return Task.FromResult(_members.TryGetValue((scope, userId), out var member) ? member : null);
    }

    public Task<AccessMember?> FindAllowingSuspendedScopeAsync(
        AccessScope scope, Guid userId, CancellationToken ct = default)
    {
        Lookups++;
        return Task.FromResult(_members.TryGetValue((scope, userId), out var member) ? member : null);
    }
}

/// <summary>T4-02/T4-06 host directory fake: everyone is sign-in-capable
/// and MFA-unenrolled unless the test marks them otherwise.</summary>
public sealed class FakeAccessUserDirectory : IAccessUserDirectory
{
    public Dictionary<Guid, string> DisplayNames { get; } = new();

    public Task<IReadOnlyDictionary<Guid, string>> GetDisplayNamesAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<Guid, string>>(
            DisplayNames.Where(kv => userIds.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value));

    public HashSet<Guid> Incapable { get; } = new();
    public HashSet<Guid> MfaEnrolledUsers { get; } = new();
    /// <summary>REV-R2-01: pending D-154 employees (open activation token).</summary>
    public HashSet<Guid> PendingEmployees { get; } = new();
    /// <summary>REV-R2-01: accounts whose email is not confirmed.</summary>
    public HashSet<Guid> UnconfirmedUsers { get; } = new();

    public Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult(!Incapable.Contains(userId));

    public Task<bool> IsSignInCapableUserAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult(!Incapable.Contains(userId));

    public Task<bool> IsMfaEnrolledAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult(MfaEnrolledUsers.Contains(userId));

    public Task<bool> CanReceivePlatformGrantAsync(
        Guid userId, bool isExistingMember, CancellationToken ct = default)
        => Task.FromResult(!PendingEmployees.Contains(userId)
            && (isExistingMember || !UnconfirmedUsers.Contains(userId)));
}

internal static class ResultAssert
{
    public static T Ok<T>(AccessResult<T> result)
    {
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    public static void Ok(AccessResult result) => Assert.True(result.IsSuccess, result.Error?.Message);

    public static void Fails(AccessResult result, AccessErrorKind kind, string? code = null)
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
