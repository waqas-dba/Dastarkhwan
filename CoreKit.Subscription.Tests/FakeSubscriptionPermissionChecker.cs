using CoreKit.Subscription.Contracts;

namespace CoreKit.Subscription.Tests;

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
