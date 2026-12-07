using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Services;

/// <summary>
/// Extension methods for EF Core <see cref="IQueryable{T}"/> that make the intent
/// of bypassing tenant query filters explicit and auditable.
///
/// The tenant query filter is the application-level safety net for multi-tenant
/// isolation (complementing PostgreSQL RLS at the engine level). Calling
/// <see cref="EntityFrameworkQueryableExtensions.IgnoreQueryFilters{T}"/>
/// bypasses it — which is sanctioned only for composition-internal, never
/// request-driven, calls that always name their tenant or slug explicitly.
///
/// <see cref="AsPlatformAdmin{T}"/> wraps that bypass so the call site is
/// self-documenting and easy to find in a source scan. It does NOT change
/// behavior — it is purely an auditability wrapper.
/// </summary>
public static class IQueryableExtensions
{
    /// <summary>
    /// Bypasses the tenant query filter with an explicit, auditable intent.
    /// Use only when the caller is composition-internal (not request-driven)
    /// and always predicates on an explicit tenant or key — never on ambient
    /// state. RLS still applies at the database engine level regardless of this
    /// bypass, so a restricted runtime role cannot read rows it is not
    /// permitted to see.
    /// </summary>
    public static IQueryable<T> AsPlatformAdmin<T>(this IQueryable<T> query) where T : class
        => query.IgnoreQueryFilters();
}
