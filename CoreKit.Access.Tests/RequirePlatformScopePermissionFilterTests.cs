using CoreKit.Access.Contracts;
using CoreKit.Access.Endpoints;
using CoreKit.Access.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Access.Tests;

/// <summary>
/// Audit F-06 (D-081): the platform-scope filter must establish platform scope only AFTER
/// the platform permission check passes. Before the fix the item was set first, so any
/// Access query the check itself triggered already resolved to the platform branch —
/// privilege asserted before it was proven.
/// </summary>
public sealed class RequirePlatformScopePermissionFilterTests
{
    private const string Permission = "sales.create";

    private static readonly AccessScope Platform = AccessScope.ForPlatform(AccessScope.PlatformId);

    [Fact]
    public async Task WhenTheCheckFails_PlatformScopeIsNeverEstablished_AndTheHandlerNeverRuns()
    {
        using var env = new TestEnv();
        // A signed-in user with no platform-scope membership or role at all.
        env.SignIn(env.AddMember());

        var filter = new RequirePlatformScopePermissionFilter(Permission, env.Guard);
        var http = new DefaultHttpContext();

        var continued = false;
        EndpointFilterDelegate next = _ =>
        {
            continued = true;
            return new ValueTask<object?>(Results.Ok("handler"));
        };

        var result = await filter.InvokeAsync(new TestInvocationContext(http), next);

        Assert.False(continued);
        Assert.NotNull(result);
        Assert.False(http.Items.ContainsKey(AccessScopeContextItemKeys.PlatformScope));
    }

    [Fact]
    public async Task WhenTheCheckFails_A403IsReturned()
    {
        using var env = new TestEnv();
        env.SignIn(env.AddMember());

        var filter = new RequirePlatformScopePermissionFilter(Permission, env.Guard);
        var http = new DefaultHttpContext { RequestServices = EmptyProvider };

        var result = (IResult)(await filter.InvokeAsync(
            new TestInvocationContext(http), _ => new ValueTask<object?>(Results.Ok("handler"))))!;

        http.Response.Body = new MemoryStream();
        await result.ExecuteAsync(http);

        Assert.Equal(StatusCodes.Status403Forbidden, http.Response.StatusCode);
    }

    [Fact]
    public async Task WhenTheCheckPasses_PlatformScopeExistsOnlyForTheHandler_AndIsRemovedAfter()
    {
        using var env = new TestEnv();
        var role = env.AddRole("Platform ops", new[] { Permission }, Platform);
        env.SignIn(env.AddMember(roles: new[] { role }, scope: Platform));

        var filter = new RequirePlatformScopePermissionFilter(Permission, env.Guard);
        var http = new DefaultHttpContext();

        bool? scopeDuringHandler = null;
        EndpointFilterDelegate next = _ =>
        {
            scopeDuringHandler =
                http.Items.TryGetValue(AccessScopeContextItemKeys.PlatformScope, out var value) && value is true;
            return new ValueTask<object?>(Results.Ok("handler"));
        };

        await filter.InvokeAsync(new TestInvocationContext(http), next);

        Assert.True(scopeDuringHandler);
        Assert.False(http.Items.ContainsKey(AccessScopeContextItemKeys.PlatformScope));
    }

    [Fact]
    public async Task WhenTheCheckPasses_APreviousScopeValueIsRestoredAfter()
    {
        using var env = new TestEnv();
        var role = env.AddRole("Platform ops", new[] { Permission }, Platform);
        env.SignIn(env.AddMember(roles: new[] { role }, scope: Platform));

        var filter = new RequirePlatformScopePermissionFilter(Permission, env.Guard);
        var http = new DefaultHttpContext();
        http.Items[AccessScopeContextItemKeys.PlatformScope] = false;

        await filter.InvokeAsync(
            new TestInvocationContext(http), _ => new ValueTask<object?>(Results.Ok("handler")));

        Assert.Equal(false, http.Items[AccessScopeContextItemKeys.PlatformScope]);
    }

    // FA-DB-01 must-fix: a subscriptions-manage-only staff member (no
    // platform.members.manage, so never a DB-confirmed administrator)
    // passes the specific permission and the handler must then run in
    // RLS system scope — platform services are cross-tenant by design
    // and the platform_scope GUC leg is SELECT-only on Access tables,
    // so without this the authorized work sees/writes zero tenant rows
    // under FORCE RLS. System scope exists only for the handler.
    [Fact]
    public async Task SubscriptionsManageOnlyStaff_EntersSystemScopeOnlyForTheHandler()
    {
        using var env = new TestEnv(catalog: b =>
        {
            TestEnv.DefaultCatalog(b);
            b.Add("platform.subscriptions.manage", "Manage subscriptions",
                AccessPermissionScope.PlatformOnly);
        });
        var role = env.AddRole(
            "Subscriptions only", new[] { "platform.subscriptions.manage" }, Platform);
        env.SignIn(env.AddMember(roles: new[] { role }, scope: Platform));

        var rls = new RecordingSystemScope();
        var filter = new RequirePlatformScopePermissionFilter(
            "platform.subscriptions.manage", env.Guard, rls);
        var http = new DefaultHttpContext();

        bool? systemDuringHandler = null;
        bool? platformScopeDuringHandler = null;
        EndpointFilterDelegate next = _ =>
        {
            systemDuringHandler = rls.IsActive;
            platformScopeDuringHandler =
                http.Items.TryGetValue(AccessScopeContextItemKeys.PlatformScope, out var value)
                && value is true;
            return new ValueTask<object?>(Results.Ok("handler"));
        };

        await filter.InvokeAsync(new TestInvocationContext(http), next);

        Assert.Equal(1, rls.EnterCount);
        Assert.True(systemDuringHandler);
        Assert.True(platformScopeDuringHandler);
        Assert.False(rls.IsActive);
        Assert.False(http.Items.ContainsKey(AccessScopeContextItemKeys.PlatformScope));
    }

    [Fact]
    public async Task WhenTheCheckFails_SystemScopeIsNeverEntered()
    {
        using var env = new TestEnv();
        env.SignIn(env.AddMember());

        var rls = new RecordingSystemScope();
        var filter = new RequirePlatformScopePermissionFilter(
            "platform.subscriptions.manage", env.Guard, rls);
        var http = new DefaultHttpContext();

        var continued = false;
        await filter.InvokeAsync(new TestInvocationContext(http), _ =>
        {
            continued = true;
            return new ValueTask<object?>(Results.Ok("handler"));
        });

        Assert.False(continued);
        Assert.Equal(0, rls.EnterCount);
        Assert.False(rls.IsActive);
    }

    // The endpoint factory builds the filter via ActivatorUtilities
    // against request services; with RLS disabled IRlsSystemScope is
    // unregistered and the optional parameter must resolve to null
    // (no-op), never fail construction.
    [Fact]
    public void Filter_ConstructsViaActivatorUtilities_WhenRlsUnregistered()
    {
        using var env = new TestEnv();
        using var provider = new ServiceCollection().BuildServiceProvider();
        var filter = ActivatorUtilities.CreateInstance<RequirePlatformScopePermissionFilter>(
            provider, Permission, env.Guard);
        Assert.NotNull(filter);
    }

    // FA-DB-01 residual guard: system scope may only be unlocked by one
    // specific named permission. Empty/wildcard/undotted names are
    // refused at construction (and at map time in the extension), so
    // "any platform permission" can never be spelled "" or "*".
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("*")]
    [InlineData("platform.*")]
    [InlineData("platform")]
    [InlineData(".platform.support.read")]
    [InlineData("platform.support.read.")]
    [InlineData("platform support read")]
    public void NonSpecificPermission_IsRefusedBeforeAnyScope(string permission)
    {
        using var env = new TestEnv();
        var rls = new RecordingSystemScope();
        Assert.Throws<ArgumentException>(() =>
            new RequirePlatformScopePermissionFilter(permission, env.Guard, rls));
        Assert.Equal(0, rls.EnterCount);
    }

    // Any-of form: holding only the SECOND named permission passes
    // (the known-entitlement-keys read serves subscription and
    // feature-flag administration); holding neither enters no scope.
    [Fact]
    public async Task AnyOf_SecondPermissionPasses_AndNeitherEntersNoScope()
    {
        using var env = new TestEnv(catalog: b =>
        {
            TestEnv.DefaultCatalog(b);
            b.Add("platform.subscriptions.manage", "Manage subscriptions",
                AccessPermissionScope.PlatformOnly);
            b.Add("platform.feature_flags.manage", "Manage feature flags",
                AccessPermissionScope.PlatformOnly);
        });
        var role = env.AddRole(
            "Flags only", new[] { "platform.feature_flags.manage" }, Platform);
        env.SignIn(env.AddMember(roles: new[] { role }, scope: Platform));

        var rls = new RecordingSystemScope();
        var filter = new RequirePlatformScopePermissionFilter(
            new[] { "platform.subscriptions.manage", "platform.feature_flags.manage" },
            env.Guard, rls);
        var http = new DefaultHttpContext();
        var continued = false;
        await filter.InvokeAsync(new TestInvocationContext(http), _ =>
        {
            continued = true;
            return new ValueTask<object?>(Results.Ok("handler"));
        });
        Assert.True(continued);
        Assert.Equal(1, rls.EnterCount);

        env.SignIn(env.AddMember());
        var deniedRls = new RecordingSystemScope();
        var denied = new RequirePlatformScopePermissionFilter(
            new[] { "platform.subscriptions.manage", "platform.feature_flags.manage" },
            env.Guard, deniedRls);
        var deniedContinued = false;
        await denied.InvokeAsync(new TestInvocationContext(new DefaultHttpContext()), _ =>
        {
            deniedContinued = true;
            return new ValueTask<object?>(Results.Ok("handler"));
        });
        Assert.False(deniedContinued);
        Assert.Equal(0, deniedRls.EnterCount);

        // Every named permission must still be specific; an empty
        // any-of list can never unlock system scope.
        Assert.Throws<ArgumentException>(() =>
            new RequirePlatformScopePermissionFilter(
                new[] { "platform.subscriptions.manage", "*" }, env.Guard));
        Assert.Throws<ArgumentException>(() =>
            new RequirePlatformScopePermissionFilter(Array.Empty<string>(), env.Guard));
    }

    [Theory]
    [InlineData("platform.support.read")]
    [InlineData("platform.subscriptions.manage")]
    [InlineData("access.roles.read")]
    [InlineData("identity.users.delete")]
    [InlineData("tenants.manage_status")]
    public void SpecificPermission_IsAccepted(string permission)
    {
        using var env = new TestEnv();
        Assert.NotNull(new RequirePlatformScopePermissionFilter(permission, env.Guard));
    }

    private sealed class RecordingSystemScope : IRlsSystemScope
    {
        public int EnterCount { get; private set; }
        public bool IsActive { get; private set; }

        public IDisposable EnterSystem()
        {
            EnterCount++;
            IsActive = true;
            return new Scope(this);
        }

        private sealed class Scope(RecordingSystemScope owner) : IDisposable
        {
            public void Dispose() => owner.IsActive = false;
        }
    }

    /// <summary>Enough for Results.Json to execute; the filter itself resolves nothing from it.</summary>
    private static IServiceProvider EmptyProvider { get; } = new ServiceCollection()
        .AddLogging()
        .AddOptions()
        .BuildServiceProvider();

    /// <summary>
    /// The framework's invocation context is abstract, so the test supplies the smallest concrete one.
    /// </summary>
    private sealed class TestInvocationContext : EndpointFilterInvocationContext
    {
        public TestInvocationContext(HttpContext httpContext)
        {
            HttpContext = httpContext;
        }

        public override HttpContext HttpContext { get; }

        public override IList<object?> Arguments { get; } = new List<object?>();

        public override T GetArgument<T>(int index)
            => (T)Arguments[index]!;
    }
}
