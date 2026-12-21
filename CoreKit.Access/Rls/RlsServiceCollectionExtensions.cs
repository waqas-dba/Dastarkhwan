using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Access.Rls;

public sealed class RlsOptions
{
    public const string SectionName = "Access:Rls";

    /// <summary>
    /// Off by default. This only attaches session-context interceptors; it does not create or enable
    /// PostgreSQL RLS policies. Turn it on only after policy migrations exist and every background worker
    /// that touches protected tables runs inside <see cref="RlsContext.EnterSystem"/>; otherwise workers
    /// may see unfiltered rows or no rows, depending on the database schema and role.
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
    private readonly bool _enabled;
    private readonly RlsConnectionInterceptor _connection;
    private readonly RlsCommandInterceptor _command;
    private readonly RlsTransactionInterceptor _transaction;

    internal RlsBuilder(IServiceCollection services, bool enabled, RlsContext context)
    {
        _services = services;
        _enabled = enabled;
        _connection = new RlsConnectionInterceptor(context);
        _command = new RlsCommandInterceptor(context);
        _transaction = new RlsTransactionInterceptor(context);
    }

    /// <summary>Attaches the RLS interceptors to a DbContext (requires EF Core 9+ ConfigureDbContext).</summary>
    public RlsBuilder On<TContext>() where TContext : DbContext
    {
        if (_enabled)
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
        var options = configuration.GetSection(RlsOptions.SectionName).Get<RlsOptions>() ?? new RlsOptions();
        var context = new RlsContext();
        if (options.Enabled)
        {
            services.AddSingleton(context);
            // Contracts-level seam for background services in modules that may
            // only reference CoreKit.Access.Contracts (RLS plan §5). Registered
            // only when enabled, exactly like the context itself, so optional
            // IRlsSystemScope parameters stay null while the flag is off.
            services.AddSingleton<CoreKit.Access.Contracts.IRlsSystemScope>(context);
        }
        configure?.Invoke(new RlsBuilder(services, options.Enabled, context));
        return services;
    }

    /// <summary>Place after UseAuthentication and UseTenant. No-op when RLS is disabled.</summary>
    public static IApplicationBuilder UseRls(this IApplicationBuilder app)
        => app.ApplicationServices.GetService<RlsContext>() is null ? app : app.UseMiddleware<RlsMiddleware>();
}
