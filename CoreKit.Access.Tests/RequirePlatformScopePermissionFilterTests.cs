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
