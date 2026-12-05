namespace CoreKit.Access.Contracts;

/// <summary>
/// The contracts-level seam for entering the RLS system scope
/// (<c>app.is_system = 'true'</c>) from background work in modules that may only
/// reference <c>CoreKit.Access.Contracts</c> (Tenant, Subscription, …) and so
/// cannot reference <c>CoreKit.Access</c>'s <c>RlsContext</c> directly.
///
/// Implemented by Access's <c>RlsContext</c> and registered in DI **only** when
/// <c>Access:Rls:Enabled</c> is true. Consumers take it as an optional
/// constructor parameter (<c>IRlsSystemScope? rls = null</c>) — the same pattern
/// <c>AccessCacheInvalidationRetentionService</c> uses for <c>RlsContext</c> —
/// so while RLS is disabled the parameter is null, <c>?.EnterSystem()</c> is a
/// no-op, and the consuming service constructs and runs identically.
/// </summary>
public interface IRlsSystemScope
{
    /// <summary>Enters the system scope until the returned scope is disposed.</summary>
    IDisposable EnterSystem();
}
