namespace CoreKit.Access.Contracts;

/// <summary>
/// The contracts-level seam for entering the RLS system scope
/// (<c>app.is_system = 'true'</c>) from background work — and, since
/// FA-DB-01 must-fix, from the platform endpoint filter/service after a
/// specific platform permission passes (cross-tenant platform work) —
/// in modules that may only
/// reference <c>CoreKit.Access.Contracts</c> (Tenant, Subscription, …) and so
/// cannot reference <c>CoreKit.Access</c>'s <c>RlsContext</c> directly.
///
/// Implemented by Access's <c>RlsContext</c> and registered in DI
/// unconditionally: the FORCE RLS policies exist in the database as soon as
/// their migrations are applied, so designed system-scope work must declare
/// its scope whether or not <c>Access:Rls:Enabled</c> (now only the §9
/// activation-probe flag; the request leg is unconditional too) is set —
/// gating registration on that flag made every startup writer fail 42501
/// in flag-off environments (2026-12-21).
/// Consumers still take it as an optional constructor parameter
/// (<c>IRlsSystemScope? rls = null</c>) so partial compositions and unit
/// tests can construct them without Access RLS wiring; null there means
/// "no scope declared", which policied tables fail closed on.
/// </summary>
public interface IRlsSystemScope
{
    /// <summary>Enters the system scope until the returned scope is disposed.</summary>
    IDisposable EnterSystem();

    /// <summary>Q-08 (L4-04): narrows to ONE tenant's scope
    /// (app.current_tenant_id, NOT system) until disposed. Anonymous
    /// public paths enter system only for the pre-tenant resolution
    /// leg (slug/host/token → tenant), then narrow to the resolved
    /// tenant for the remainder, so a missing app predicate cannot
    /// become a cross-tenant read that RLS cannot catch. Default
    /// falls back to system for partial compositions/fakes; the real
    /// RlsContext overrides with the tenant leg.</summary>
    IDisposable EnterTenant(Guid tenantId) => EnterSystem();
}
