using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CoreKit.Access.Rls;

public sealed class RlsOptions
{
    public const string SectionName = "Access:Rls";

    /// <summary>
    /// Off by default. This flag does NOT create or remove PostgreSQL RLS
    /// policies — the policy migrations do that, unconditionally, and a
    /// restricted runtime role is bound by them whether or not this flag is
    /// set. What the flag gates is only the request leg: <see cref="RlsMiddleware"/>
    /// deriving tenant/platform scope from the authenticated request, plus the
    /// startup activation probe. The ambient <see cref="RlsContext"/>, the
    /// <see cref="CoreKit.Access.Contracts.IRlsSystemScope"/> seam and the
    /// session-sync interceptors are registered unconditionally (see
    /// <see cref="RlsServiceCollectionExtensions.AddAccessRls"/>), so designed
    /// system-scope work — startup writers and background workers — declares
    /// its scope to the database in every environment. Turn this on only as
    /// part of the D-033 §9 activation act; while it is off, requests run with
    /// no declared scope and policied tables fail closed for them.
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
        // scope setter, RlsMiddleware, stays gated on Enabled in UseRls,
        // so while the flag is off a request declares no scope at all and
        // the interceptors publish empty/false GUCs — the same fail-closed
        // denial an unset GUC produced, now explicit and pool-hygienic
        // (sync on open, reset on close).
        var context = new RlsContext();
        services.AddSingleton(context);
        // Contracts-level seam for background services in modules that may
        // only reference CoreKit.Access.Contracts (RLS plan §5).
        services.AddSingleton<CoreKit.Access.Contracts.IRlsSystemScope>(context);
        configure?.Invoke(new RlsBuilder(services, context));
        return services;
    }

    /// <summary>
    /// Place after UseAuthentication and UseTenant. No-op while
    /// Access:Rls:Enabled is false: the request leg (tenant/platform scope
    /// derived from the authenticated request) is the activation act's to
    /// switch on, unlike system scope, which is always declared.
    /// </summary>
    public static IApplicationBuilder UseRls(this IApplicationBuilder app)
        => app.ApplicationServices.GetService<IOptions<RlsOptions>>()?.Value.Enabled == true
            ? app.UseMiddleware<RlsMiddleware>()
            : app;
}
