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
            // F-10: an explicit nested Enter(user, tenant, ...) scope is
            // authoritative — request items must not silently override a
            // tenant the caller deliberately entered (the old trap: nested
            // Enter inside a request was ignored). Request-item live
            // resolution applies only to the EnterRequest scope itself,
            // which is marked by a null tenant + non-system state.
            if (state.IsSystem || request is null || state.TenantId is not null)
                return state;

            var tenantId = request.Items.TryGetValue(AccessScopeContextItemKeys.TenantId, out var value)
                && value is Guid id && id != Guid.Empty
                    ? id
                    : (Guid?)null;

            var platformScope = request.Items.TryGetValue(AccessScopeContextItemKeys.PlatformScope, out var platformValue)
                && platformValue is true;
            // FA-DB-01: the platform_scope item (set by a check-then-scope
            // endpoint filter AFTER its permission/membership check passed)
            // must never become the DB-confirmed admin leg. It maps only to
            // the narrower app.platform_scope GUC; IsPlatformAdmin stays
            // exactly what RlsMiddleware confirmed against the database.
            return state with
            {
                TenantId = tenantId,
                IsPlatformScope = state.IsPlatformScope || platformScope
            };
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

    /// <summary>Explicit scope. Inside a request, a non-null tenantId
    /// here WINS over the request-item tenant (F-10); EnterSystem wins
    /// over everything. app.current_user_id is set for audit/policy
    /// completeness; policies key on tenant/platform/system legs, and the
    /// platform leg (is_platform_admin) is confirmed against the database
    /// by RlsMiddleware, never trusted from the token claim alone.</summary>
    public IDisposable Enter(
        Guid? userId, Guid? tenantId, bool isPlatformAdmin, bool isSystem = false,
        bool isPlatformScope = false)
    {
        var previous = _state.Value;
        _state.Value = new RlsState(userId, tenantId, isPlatformAdmin, isSystem, isPlatformScope);
        return new Scope(() => _state.Value = previous);
    }

    public IDisposable EnterSystem() =>
        Enter(null, null, isPlatformAdmin: false, isSystem: true);

    /// <summary>Q-08 (L4-04): tenant-narrowed scope — policies key
    /// on this tenant only; system/platform legs stay off. Nested
    /// inside EnterSystem it wins until disposed (F-10 explicit
    /// scope), then the outer scope resumes.</summary>
    public IDisposable EnterTenant(Guid tenantId) =>
        Enter(null, tenantId, isPlatformAdmin: false, isSystem: false);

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
