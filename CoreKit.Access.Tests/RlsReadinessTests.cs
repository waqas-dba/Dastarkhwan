using CoreKit.Access.Rls;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Access.Tests;

/// <summary>
/// Theme K (D-063) readiness pins for the E-8 resolution (RLS plan §2.2) and the
/// contracts-level system-scope seam (§5). These are unit-level pins over the
/// session logic — the PostgreSQL-executed proofs (rollback/pool hygiene over a
/// real connection) stay on the activation checklist (§7 proof 7) because no
/// PostgreSQL server is available to the unit harness.
/// </summary>
public sealed class RlsReadinessTests
{
    [Fact]
    public void SqlFor_TransactionAttached_IsTransactionLocalForAllFiveGucs()
    {
        var sql = RlsSession.SqlFor(transactionLocal: true);

        Assert.Contains("set_config('app.current_user_id', @u, true)", sql);
        Assert.Contains("set_config('app.current_tenant_id', @t, true)", sql);
        Assert.Contains("set_config('app.is_platform_admin', @a, true)", sql);
        Assert.Contains("set_config('app.is_system', @s, true)", sql);
        Assert.Contains("set_config('app.platform_scope', @p, true)", sql);
        Assert.DoesNotContain(", false)", sql);
    }

    [Fact]
    public void SqlFor_BareConnection_StaysSessionLevelForAllFiveGucs()
    {
        var sql = RlsSession.SqlFor(transactionLocal: false);

        Assert.Contains("set_config('app.current_user_id', @u, false)", sql);
        Assert.Contains("set_config('app.current_tenant_id', @t, false)", sql);
        Assert.Contains("set_config('app.is_platform_admin', @a, false)", sql);
        Assert.Contains("set_config('app.is_system', @s, false)", sql);
        Assert.Contains("set_config('app.platform_scope', @p, false)", sql);
        Assert.DoesNotContain(", true)", sql);
    }

    [Fact]
    public void ShouldSkip_SameState_SkipsExceptLocalThenSession()
    {
        var state = new RlsState(Guid.NewGuid(), Guid.NewGuid(), false, false);

        // Nothing applied yet -> never skip.
        Assert.False(RlsSession.ShouldSkip(false, RlsState.Empty, false, state, false));
        // Session-level applied, same state -> skip in or out of a transaction
        // (session values are visible inside a transaction too).
        Assert.True(RlsSession.ShouldSkip(true, state, appliedLocal: false, state, nowLocal: false));
        Assert.True(RlsSession.ShouldSkip(true, state, appliedLocal: false, state, nowLocal: true));
        // Transaction-local applied, same state, still in a transaction -> skip.
        Assert.True(RlsSession.ShouldSkip(true, state, appliedLocal: true, state, nowLocal: true));
        // Transaction-local applied, now outside a transaction -> NEVER skip:
        // the local values died with their transaction (the E-8 window).
        Assert.False(RlsSession.ShouldSkip(true, state, appliedLocal: true, state, nowLocal: false));
        // Different desired state -> never skip.
        var other = state with { TenantId = Guid.NewGuid() };
        Assert.False(RlsSession.ShouldSkip(true, state, appliedLocal: false, other, nowLocal: false));
    }

    [Fact]
    public async Task ExecuteBoundedAsync_RunsOnItsOwnToken_NotTheCallers()
    {
        // Owner console 2026-12-19: a client abort (RequestAborted) cancelled
        // the set_config sync inside ConnectionOpenedAsync and surfaced as an
        // OperationCanceledException stack. The sync must run on its own
        // bounded token so caller cancellation cannot half-apply it; the main
        // command that follows still cancels on the caller's token.
        var callerCancelled = new CancellationToken(canceled: true);
        var executed = false;

        await RlsSession.ExecuteBoundedAsync(async token =>
        {
            Assert.False(token.IsCancellationRequested);
            Assert.True(callerCancelled.IsCancellationRequested);
            await Task.Yield();
            executed = true;
        }, RlsSession.SyncTimeout);

        Assert.True(executed);
    }

    [Fact]
    public async Task ExecuteBoundedAsync_HungSync_StillCancelsAtTheBound()
    {
        // Decoupling must not mask a hung database: the sync's own bound
        // cancels it and the failure propagates honestly.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RlsSession.ExecuteBoundedAsync(
                token => Task.Delay(Timeout.InfiniteTimeSpan, token),
                TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public async Task ExecuteBoundedAsync_SyncFailure_Propagates()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RlsSession.ExecuteBoundedAsync(
                _ => throw new InvalidOperationException("db down"),
                RlsSession.SyncTimeout));
    }

    [Fact]
    public void RlsContext_EnterSystem_ViaContractsInterface_SetsAndRestoresSystemFlag()
    {
        var rls = new RlsContext();
        IRlsSystemScope scope = rls;

        Assert.False(rls.Current.IsSystem);
        using (scope.EnterSystem())
        {
            Assert.True(rls.Current.IsSystem);
        }
        Assert.False(rls.Current.IsSystem);
    }

    [Fact]
    public void AddAccessRls_Disabled_StillRegistersContextSystemScopeAndInterceptors()
    {
        // Systemic startup-writer fix (owner live 42501s, 2026-12-21:
        // FeatureFlagRegistrySynchronizer on FLG_AuditLogs, then
        // AccessBootstrap.EnsurePlatformRoleAsync on ACCESS_Roles). The
        // FORCE RLS policies bind the restricted runtime role as soon as
        // their migrations are applied; Access:Rls:Enabled never controlled
        // their existence. Gating registration/interceptors on the flag
        // made EnterSystem() a no-op in flag-off environments, so every
        // startup writer and background worker read zero rows and had
        // inserts rejected. Registration is therefore unconditional; the
        // flag gates only the startup activation probe (the request leg
        // joined the unconditional set in the 2026-12-21 owner
        // regression fix pinned below).
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Access:Rls:Enabled"] = "false",
            })
            .Build();

        services.AddDbContext<CoreKit.Access.Persistence.AccessDbContext>(
            o => o.UseNpgsql("Host=localhost;Database=not-used;Username=not-used;Password=not-used"));
        services.AddAccessRls(configuration, rls => rls
            .On<CoreKit.Access.Persistence.AccessDbContext>());
        using var provider = services.BuildServiceProvider();

        var context = provider.GetService<RlsContext>();
        Assert.NotNull(context);
        Assert.Same(context, provider.GetService<IRlsSystemScope>());

        // The session-sync interceptors are attached even while disabled,
        // so a declared system scope actually reaches the database.
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider
            .GetRequiredService<CoreKit.Access.Persistence.AccessDbContext>();
        var interceptors = db.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>()
            .Extensions
            .OfType<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()
            .SelectMany(e => e.Interceptors ?? Enumerable.Empty<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>())
            .ToList();
        Assert.Contains(interceptors, i => i is RlsConnectionInterceptor);
        Assert.Contains(interceptors, i => i is RlsCommandInterceptor);
        Assert.Contains(interceptors, i => i is RlsTransactionInterceptor);
    }

    [Fact]
    public void AddAccessRls_Enabled_RegistersContextAsSystemScope()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Access:Rls:Enabled"] = "true",
            })
            .Build();

        services.AddAccessRls(configuration);
        using var provider = services.BuildServiceProvider();

        var context = provider.GetService<RlsContext>();
        Assert.NotNull(context);
        Assert.Same(context, provider.GetService<IRlsSystemScope>());
    }

    [Fact]
    public async Task UseRls_Disabled_StillDeclaresRequestScope_TenantAndPlatformItemsReachGucs()
    {
        // Owner regression 2026-12-21 (after the systemic startup fix
        // landed): with Access:Rls:Enabled=false — the shipped default,
        // and the owner's posture once the tracked Development file was
        // removed — the app started and login succeeded, but platform
        // login answered "not a platform member" and the tenant portal
        // "not assigned to any branch". Root: the interceptors were
        // unconditional and published explicit empty/false GUCs, while
        // RlsMiddleware (the only EnterRequest caller, and
        // RlsContext.Current merges the validated tenant item / the
        // check-then-scope platform item only inside EnterRequest)
        // stayed gated on the flag. FORCE policies therefore hid
        // ACCESS_PlatformMembers and every tenant/branch assignment
        // row. The request leg is now unconditional like the system
        // leg; Enabled gates only the §9 activation probe.
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Access:Rls:Enabled"] = "false",
            })
            .Build();
        services.AddAccessRls(configuration);
        services.Configure<AccessOptions>(_ => { });
        services.AddSingleton<IPermissionChecker, DenyAllPermissionChecker>();
        using var provider = services.BuildServiceProvider();
        var rls = provider.GetRequiredService<RlsContext>();

        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        RlsState? seen = null;
        var app = new ApplicationBuilder(provider);
        app.UseRls();
        app.Run(http =>
        {
            // What TenantResolutionMiddleware / the platform
            // check-then-scope filter publish during the request.
            http.Items[AccessScopeContextItemKeys.TenantId] = tenantId;
            http.Items[AccessScopeContextItemKeys.PlatformScope] = true;
            seen = rls.Current;
            return Task.CompletedTask;
        });

        var http = new DefaultHttpContext
        {
            RequestServices = provider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("sub", userId.ToString()) }, "test")),
        };
        await app.Build()(http);

        Assert.NotNull(seen);
        Assert.Equal(userId, seen!.Value.UserId);
        Assert.Equal(tenantId, seen.Value.TenantId);
        Assert.True(seen.Value.IsPlatformScope);
        // FA-DB-01 split preserved: the platform item never becomes
        // the DB-confirmed admin leg, and no system scope leaks in.
        Assert.False(seen.Value.IsPlatformAdmin);
        Assert.False(seen.Value.IsSystem);
        // Scope is restored when the request leg ends.
        Assert.Null(rls.Current.TenantId);
        Assert.False(rls.Current.IsPlatformScope);
    }

    [Fact]
    public async Task UseRls_WithoutAddAccessRls_IsNoOp_PartialComposition()
    {
        // The one remaining no-op: a partial composition that never
        // registered RLS at all must not fail pipeline construction.
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ran = false;
        var app = new ApplicationBuilder(provider);
        app.UseRls();
        app.Run(_ =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        await app.Build()(new DefaultHttpContext { RequestServices = provider });

        Assert.True(ran);
    }

    private sealed class DenyAllPermissionChecker : IPermissionChecker
    {
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    [Fact]
    public void TransactionInterceptor_HasNoContextLessConstructor()
    {
        // Audit F-18: a parameterless RlsTransactionInterceptor would silently
        // skip the transaction-start sync (its _context was null). The type must
        // be constructible only with the RlsContext it syncs from.
        Assert.Null(typeof(RlsTransactionInterceptor).GetConstructor(Type.EmptyTypes));
        Assert.NotNull(typeof(RlsTransactionInterceptor)
            .GetConstructor(new[] { typeof(RlsContext) }));
    }

    [Fact]
    public void TransactionInterceptor_InvalidatesOnSavepointRollback()
    {
        // Audit F-09: ROLLBACK TO SAVEPOINT reverts transaction-local GUCs set
        // after the savepoint, so the interceptor must invalidate the applied
        // state there too (sync + async). The behavioural proof over a real
        // connection is the PostgreSQL suite's scenario 19; this pin keeps the
        // overrides from being dropped in a refactor.
        var sync = typeof(RlsTransactionInterceptor).GetMethod("RolledBackToSavepoint");
        var async = typeof(RlsTransactionInterceptor).GetMethod("RolledBackToSavepointAsync");

        Assert.NotNull(sync);
        Assert.NotNull(async);
        Assert.Equal(typeof(RlsTransactionInterceptor), sync!.DeclaringType);
        Assert.Equal(typeof(RlsTransactionInterceptor), async!.DeclaringType);
    }
}
