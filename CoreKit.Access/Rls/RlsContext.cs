using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using Microsoft.AspNetCore.Http;

namespace CoreKit.Access.Rls;

/// <summary>
/// The ambient RLS session state. Also exposed to other modules as
/// <see cref="IRlsSystemScope"/> (Access.Contracts) so background services that
/// may only reference contracts can enter the system scope (§5 of the RLS plan).
/// </summary>
public sealed class RlsContext : IRlsSystemScope
{
    private static readonly AsyncLocal<RlsState> _state = new();
    private static readonly AsyncLocal<HttpContext?> _request = new();

    /// <summary>
    /// Returns the current policy state. During an HTTP request, tenant scope is read from the live
    /// request items so endpoint filters that resolve a route tenant before database access are seen
    /// even though the RLS middleware began earlier in the pipeline.
    /// </summary>
    public RlsState Current
    {
        get
        {
            var state = _state.Value;
            var request = _request.Value;
            if (state.IsSystem || request is null)
                return state;

            var tenantId = request.Items.TryGetValue(AccessScopeContextItemKeys.TenantId, out var value)
                && value is Guid id && id != Guid.Empty
                    ? id
                    : (Guid?)null;

            var platformScope = request.Items.TryGetValue(AccessScopeContextItemKeys.PlatformScope, out var platformValue)
                && platformValue is true;
            return state with { TenantId = tenantId, IsPlatformAdmin = state.IsPlatformAdmin || platformScope };
        }
    }

    /// <summary>Enters request policy scope while keeping tenant scope live until request completion.</summary>
    public IDisposable EnterRequest(HttpContext request, Guid? userId, bool isPlatformAdmin)
    {
        ArgumentNullException.ThrowIfNull(request);

        var previousState = _state.Value;
        var previousRequest = _request.Value;
        _state.Value = new RlsState(userId, null, isPlatformAdmin, false);
        _request.Value = request;
        return new Scope(() =>
        {
            _state.Value = previousState;
            _request.Value = previousRequest;
        });
    }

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
