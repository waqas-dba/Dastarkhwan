namespace CoreKit.Access.Rls;

public sealed class RlsContext
{
    private static readonly AsyncLocal<RlsState> _state = new();

    public RlsState Current => _state.Value;

    public IDisposable Enter(
        Guid? userId, Guid? tenantId, bool isPlatformAdmin, bool isSystem = false)
    {
        var previous = _state.Value;
        _state.Value = new RlsState(userId, tenantId, isPlatformAdmin, isSystem);
        return new Scope(() => _state.Value = previous);
    }

    public IDisposable EnterSystem() =>
        Enter(null, null, isPlatformAdmin: false, isSystem: true);

    private sealed class Scope : IDisposable
    {
        private readonly Action _restore;
        private bool _disposed;
        public Scope(Action restore) => _restore = restore;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _restore();
        }
    }
}
