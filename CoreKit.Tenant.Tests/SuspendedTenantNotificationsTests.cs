namespace CoreKit.Tenant.Tests;

/// <summary>
/// P1-2 regression (independent review): a Suspended tenant was dead
/// for Notifications — the membership reader is Active-only, so
/// register/status/recipients all failed despite the contract. The
/// narrow allowing-suspended legs answer for a Suspended tenant's
/// current members (billing/security alerts + device management)
/// while every ordinary read stays Active-only, and the resolution
/// middleware admits a suspended tenant's member to /notifications/*
/// only. Real TenantMembershipReader + real middleware over the
/// TestEnv graph; Pending/Archived and deactivated members deny.
/// </summary>
public sealed class SuspendedTenantNotificationsTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Theory]
    [InlineData(TenantStatus.Active, true, true)]
    [InlineData(TenantStatus.Suspended, false, true)]
    [InlineData(TenantStatus.Pending, false, false)]
    [InlineData(TenantStatus.Archived, false, false)]
    public async Task Membership_legs_by_tenant_status(
        TenantStatus status, bool ordinaryAnswers, bool notificationsAnswers)
    {
        var tenant = _env.AddTenant(status: status);
        var user = Guid.NewGuid();
        _env.AddMember(tenant.Id, user, isOwner: true);
        var reader = _env.MembershipReader;

        Assert.Equal(ordinaryAnswers,
            await reader.FindFreshAsync(tenant.Id, user) is not null);
        Assert.Equal(notificationsAnswers,
            await reader.FindAllowingSuspendedTenantAsync(tenant.Id, user) is not null);
        Assert.Equal(ordinaryAnswers,
            (await reader.ListMembersAsync(tenant.Id)).Any(m => m.UserId == user));
        Assert.Equal(notificationsAnswers,
            (await reader.ListMembersAllowingSuspendedTenantAsync(tenant.Id))
                .Any(m => m.UserId == user));
    }

    [Fact]
    public async Task Deactivated_member_of_suspended_tenant_still_denied()
    {
        var tenant = _env.AddTenant(status: TenantStatus.Suspended);
        var user = Guid.NewGuid();
        _env.AddMember(tenant.Id, user);
        _env.Seed(db =>
        {
            var member = db.Members.IgnoreQueryFilters()
                .Single(m => m.TenantId == tenant.Id && m.UserId == user);
            member.SuspendedAt = _env.UtcNow;
        });

        Assert.Null(await _env.MembershipReader
            .FindAllowingSuspendedTenantAsync(tenant.Id, user));
        Assert.Empty(await _env.MembershipReader
            .ListMembersAllowingSuspendedTenantAsync(tenant.Id));
    }

    // -----------------------------------------------------------------
    // Middleware carve-out
    // -----------------------------------------------------------------

    private async Task<(DefaultHttpContext Context, bool NextCalled, string Body)> RunAsync(
        string path, Guid tenantId, Guid? userId)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        var claims = new List<Claim>
        {
            new(TenantClaimTypes.TenantId, tenantId.ToString()),
        };
        if (userId is { } uid) claims.Add(new Claim("sub", uid.ToString()));
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        context.RequestServices = new ServiceCollection()
            .AddProblemDetails()
            .AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(
                NullLoggerFactory.Instance)
            .BuildServiceProvider();
        context.Response.Body = new MemoryStream();

        var nextCalled = false;
        var middleware = new TenantResolutionMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            Options.Create(new TenantOptions()),
            NullLogger<TenantResolutionMiddleware>.Instance);
        var options = Options.Create(_env.Config);
        await middleware.InvokeAsync(context, _env.MembershipReader,
            new ITenantResolutionStrategy[]
            {
                new HeaderTenantResolutionStrategy(options),
                new ClaimTenantResolutionStrategy(options),
            },
            _env.InfoProvider, _env.CurrentTenant);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context, nextCalled, body);
    }

    [Theory]
    [InlineData("/notifications/devices")]
    [InlineData("/notifications/push/status")]
    [InlineData("/notifications/preferences")]
    [InlineData("/notifications/devices/test")]
    public async Task Suspended_tenant_member_reaches_notifications_routes(string path)
    {
        var tenant = _env.AddTenant(status: TenantStatus.Suspended);
        var user = Guid.NewGuid();
        _env.AddMember(tenant.Id, user, isOwner: true);

        var run = await RunAsync(path, tenant.Id, user);
        Assert.True(run.NextCalled);
        Assert.Equal(tenant.Id, _env.CurrentTenant.Id);
    }

    [Theory]
    [InlineData("/orders")]                 // ordinary route: still blocked
    [InlineData("/notificationsx/devices")] // prefix lookalike: blocked
    public async Task Suspended_tenant_still_blocked_elsewhere(string path)
    {
        var tenant = _env.AddTenant(status: TenantStatus.Suspended);
        var user = Guid.NewGuid();
        _env.AddMember(tenant.Id, user, isOwner: true);

        var run = await RunAsync(path, tenant.Id, user);
        Assert.False(run.NextCalled);
        Assert.Equal(403, run.Context.Response.StatusCode);
        Assert.Contains("tenant.suspended", run.Body);
        Assert.False(_env.CurrentTenant.IsResolved);
    }

    [Fact]
    public async Task Suspended_tenant_notifications_requires_current_member()
    {
        var tenant = _env.AddTenant(status: TenantStatus.Suspended);
        var outsider = Guid.NewGuid();

        var nonMember = await RunAsync("/notifications/devices", tenant.Id, outsider);
        Assert.False(nonMember.NextCalled);
        Assert.Equal(403, nonMember.Context.Response.StatusCode);

        using var fresh = _env.CurrentTenant.Change(null);
        var anonymous = await RunAsync("/notifications/devices", tenant.Id, userId: null);
        Assert.False(anonymous.NextCalled);
        Assert.Equal(403, anonymous.Context.Response.StatusCode);
    }

    [Theory]
    [InlineData(TenantStatus.Pending)]
    [InlineData(TenantStatus.Archived)]
    public async Task Pending_and_archived_tenants_blocked_even_on_notifications(
        TenantStatus status)
    {
        var tenant = _env.AddTenant(status: status);
        var user = Guid.NewGuid();
        _env.AddMember(tenant.Id, user, isOwner: true);

        var run = await RunAsync("/notifications/devices", tenant.Id, user);
        Assert.False(run.NextCalled);
        Assert.Equal(403, run.Context.Response.StatusCode);
        Assert.False(_env.CurrentTenant.IsResolved);
    }
}
