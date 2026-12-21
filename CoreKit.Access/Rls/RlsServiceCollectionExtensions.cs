using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Access.Rls;

public sealed class RlsOptions
{
    public const string SectionName = "Access:Rls";

    /// <summary>
    /// Off by default. This flag does NOT create or remove PostgreSQL RLS
    /// policies — the policy migrations do that, unconditionally, and a
    /// restricted runtime role is bound by them whether or not this flag is
    /// set. Nor does it gate scope declaration any more: the ambient
    /// <see cref="RlsContext"/>, the
    /// <see cref="CoreKit.Access.Contracts.IRlsSystemScope"/> seam, the
    /// session-sync interceptors AND the request leg
    /// (<see cref="RlsMiddleware"/>, via
    /// <see cref="RlsServiceCollectionExtensions.UseRls"/>) are all
    /// unconditional, because a policied database with no declared scope
    /// is not "RLS off" — it is every membership/assignment row hidden
    /// (owner regression 2026-12-21: platform login answered "not a
    /// platform member" and the tenant portal "not assigned to any
    /// branch" while the flag was off, because the tenant/platform
    /// request items never reached the app.* GUCs). What the flag still
    /// gates is only the D-033 §9 activation posture: the startup probe
    /// that inventories policied tables and refuses a half-activated
    /// deployment, and the <see cref="RequireInProduction"/> gate. Turn
    /// it on as part of that activation act; leaving it off no longer
    /// changes what any request can see.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Opt-in startup enforcement for post-activation deployments (D-033 §9):
    /// when true outside Development, startup fails if <see cref="Enabled"/> is false.
    /// Leave false until the RLS activation checklist is executed.
    /// </summary>
    public bool RequireInProduction { get; set; } = true;

    /// <summary>
    /// Platform permission checked when confirming the platform_admin JWT claim against the database.
    /// Defaults to Access's own platform-members-manage permission so Access has no dependency on Tenant.
    /// </summary>
    public string PlatformAdminPermission { get; set; } = AccessPermissionNames.PlatformMembersManage;
}

public sealed class RlsBuilder
{
    private readonly IServiceCollection _services;
    private readonly RlsConnectionInterceptor _connection;
    private readonly RlsCommandInterceptor _command;
    private readonly RlsTransactionInterceptor _transaction;

    internal RlsBuilder(IServiceCollection services, RlsContext context)
    {
        _services = services;
        _connection = new RlsConnectionInterceptor(context);
        _command = new RlsCommandInterceptor(context);
        _transaction = new RlsTransactionInterceptor(context);
    }

    /// <summary>
    /// Attaches the RLS session-sync interceptors to a DbContext (requires
    /// EF Core 9+ ConfigureDbContext). Unconditional: the interceptors only
    /// publish the ambient scope as app.* GUCs (inert on non-Npgsql
    /// providers and on unpolicied tables); withholding them while
    /// Access:Rls:Enabled is false is what made every startup writer fail
    /// 42501 against the already-migrated FORCE RLS policies (owner live
    /// failures 2026-12-21: FeatureFlagRegistrySynchronizer on
    /// FLG_AuditLogs, then AccessBootstrap.EnsurePlatformRoleAsync on
    /// ACCESS_Roles).
    /// </summary>
    public RlsBuilder On<TContext>() where TContext : DbContext
    {
        _services.ConfigureDbContext<TContext>(o => o.AddInterceptors(_connection, _command, _transaction));
        return this;
    }
}

public static class RlsServiceCollectionExtensions
{
    public static IServiceCollection AddAccessRls(
        this IServiceCollection services, IConfiguration configuration, Action<RlsBuilder>? configure = null)
    {
        services.AddOptions<RlsOptions>()
            .Bind(configuration.GetSection(RlsOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.PlatformAdminPermission),
                "Access:Rls:PlatformAdminPermission must be set.")
            .ValidateOnStart();
        // Registered UNCONDITIONALLY, not gated on Access:Rls:Enabled.
        // The policies exist in the database as soon as their migrations
        // are applied; the flag never controlled their existence, only
        // whether the application declared a scope. Gating registration on
        // the flag made EnterSystem() a no-op in exactly the environments
        // where the restricted runtime role meets FORCE RLS without the
        // activation act having run (Development on the shipped defaults):
        // startup writers (platform-role sync, tenant role reconciliation,
        // flag synchronization, seed bootstrap) and every background worker
        // then read zero rows and had inserts rejected 42501.
        //
        // Security: registration adds no new way to reach system scope.
        // IsSystem is set only by server code calling EnterSystem() at the
        // pre-existing, permission- or pre-tenant-gated call sites; no
        // header, claim or body value maps to it. The one request-driven
        // scope setter, RlsMiddleware, is likewise unconditional in
        // UseRls (2026-12-21 owner regression): gating it on Enabled
        // while the interceptors published explicit empty/false GUCs
        // meant the validated tenant item and the check-then-scope
        // platform item never reached the database, so platform
        // membership and branch assignments read as absent in exactly
        // the shipped-default (flag-off) posture. The middleware derives
        // scope only from the authenticated principal, the
        // membership-validated tenant item and a DB-confirmed platform
        // permission — declaring it always grants nothing the request
        // did not already prove.
        var context = new RlsContext();
        services.AddSingleton(context);
        // Contracts-level seam for background services in modules that may
        // only reference CoreKit.Access.Contracts (RLS plan §5).
        services.AddSingleton<CoreKit.Access.Contracts.IRlsSystemScope>(context);
        configure?.Invoke(new RlsBuilder(services, context));
        return services;
    }

    /// <summary>
    /// Place after UseAuthentication and UseTenant. Unconditional
    /// whenever <see cref="AddAccessRls"/> was registered — deliberately
    /// NOT gated on Access:Rls:Enabled (owner regression 2026-12-21).
    /// The FORCE policies bind the restricted runtime role as soon as
    /// their migrations are applied, and the interceptors publish the
    /// ambient scope on every command; if the request leg stays off,
    /// that scope is permanently empty/false, the validated tenant
    /// item and the check-then-scope platform item never reach the
    /// app.* GUCs (RlsContext.Current merges request items only inside
    /// EnterRequest), and platform membership, tenant membership and
    /// branch assignments all read as absent — "not a platform
    /// member" / "not assigned to any branch" in the shipped-default
    /// flag-off posture. Enabled now gates only the D-033 §9 startup
    /// activation probe. No-op only in a partial composition that
    /// never called AddAccessRls.
    /// </summary>
    public static IApplicationBuilder UseRls(this IApplicationBuilder app)
        => app.ApplicationServices.GetService<RlsContext>() is not null
            ? app.UseMiddleware<RlsMiddleware>()
            : app;
}
