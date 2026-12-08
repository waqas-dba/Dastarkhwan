using System.Security.Claims;
using CoreKit.Subscription.Contracts;
using Microsoft.AspNetCore.Http;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// Harness accessor carrying the test actor's context as a plain instance
/// property — deliberately NOT the real <see cref="HttpContextAccessor"/>.
/// The real accessor is backed by a static AsyncLocal shared by every
/// accessor instance on the async flow: an "actorless" service built over a
/// fresh real accessor still reads back the context an earlier construction
/// on the same flow installed, so it silently inherits an actor (D-092, this
/// suite's own lesson, first fixed there by an explicit clear at the one
/// guarded call site). Instance state removes the shared slot entirely: the
/// context this fake was given is the context every read through it returns,
/// in every flow, whatever any other construction did. Production never hits
/// the trap — DI supplies ONE accessor and the pipeline sets it once per
/// request. This fake models exactly that contract. The parameterless
/// construction models an actorless caller (null context). Adopted as the
/// suite standard in D-097, in the same shape as the Store/Catalog fakes.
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
/// Test double for the Subscription permission port (D-030). Either allows everything
/// (the privileged-operator harness) or allows only the named permissions; the scope and
/// freshness variants all answer the same way — denial tests deny across the board.
/// </summary>
public sealed class FakeSubscriptionPermissionChecker : ISubscriptionPermissionChecker
{
    private readonly bool _allowAll;
    private readonly HashSet<string> _allowed;

    public FakeSubscriptionPermissionChecker(bool allowAll = false, params string[] allowed)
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
