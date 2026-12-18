namespace CoreKit.Access.Rls;

/// <summary>Ambient RLS session state (FA-DB-01 split): <paramref name="IsPlatformAdmin"/>
/// is the DB-confirmed administrator leg (<c>app.is_platform_admin</c>, every
/// policied table) and is set ONLY by RlsMiddleware after its database
/// confirmation. <paramref name="IsPlatformScope"/> is the narrower
/// check-then-scope leg (<c>app.platform_scope</c>): a platform endpoint
/// whose permission/membership check already passed; policies admit it
/// only on platform-plane rows (Access scope tables, platform members),
/// SELECT-only, never on tenant rows. Cross-tenant platform work runs
/// in system scope entered after the specific permission passes
/// (FA-DB-01 must-fix), not on this leg.</summary>
public readonly record struct RlsState(
    Guid? UserId, Guid? TenantId, bool IsPlatformAdmin, bool IsSystem,
    bool IsPlatformScope = false)
{
    public static readonly RlsState Empty = new(null, null, false, false);
}
