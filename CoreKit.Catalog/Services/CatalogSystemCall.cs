namespace CoreKit.Catalog.Services;

/// <summary>
/// Marks the current async flow as a trusted server-side system call into Catalog
/// (mirroring SubscriptionSystemCall, D-030): operations without an authenticated
/// actor fail closed unless wrapped in <see cref="Begin"/>.
/// </summary>
public static class CatalogSystemCall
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
