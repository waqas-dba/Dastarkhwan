namespace CoreKit.Subscription.Services;

/// <summary>
/// Marks the current async flow as a server-side system call into the Subscription service,
/// following the same ambient-scope idiom as ICurrentTenant.Change and Access's RlsContext.
///
/// Why this exists (D-030): the service-layer permission guard treats "an authenticated actor
/// is present" as "a request reached the service", and demands the operation's permission.
/// Server-side composition breaks that equation — onboarding's trial auto-start (D-026) runs
/// inside the signup request, so an actor (the new business owner) is present even though the
/// call is the platform's own provisioning, not a user-driven subscription operation. Such
/// composition code wraps its calls in <see cref="Begin"/> to state its system intent
/// explicitly; the guard then applies the same rule as for actor-less callers (background
/// workers, seeders): the caller is inside the trust boundary.
///
/// Only server code can open this scope — an HTTP request can never set it — so it is not a
/// permission bypass available to callers of the API. Endpoint handlers must never use it.
/// </summary>
public static class SubscriptionSystemCall
{
    private static readonly AsyncLocal<int> Depth = new();

    /// <summary>True while a system-call scope is open on the current async flow.</summary>
    public static bool IsActive => Depth.Value > 0;

    /// <summary>Opens a system-call scope until the returned object is disposed. Scopes nest.</summary>
    public static IDisposable Begin()
    {
        Depth.Value++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Depth.Value--;
        }
    }
}
