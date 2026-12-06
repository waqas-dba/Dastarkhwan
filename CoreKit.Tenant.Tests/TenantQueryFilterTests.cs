using CoreKit.Tenant.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Tenant.Tests;

/// <summary>
/// The D-081 fail-closed query filters on TenantDbContext (audit F-07): the four tenant-owned
/// sets answer only the tenant the context was constructed with — no tenant, no rows — while
/// the registry set stays visible and the guard-authorized repository/outbox primitives keep
/// working across scopes through their explicit IgnoreQueryFilters() bypasses. The outbox
/// dispatcher's cross-tenant operation with unbound contexts is additionally covered by
/// TenantOutboxDispatcherTests, whose provider registers no ICurrentTenant at all.
/// </summary>
public sealed class TenantQueryFilterTests : IDisposable
{
    private readonly TestEnv _env = new();
    private readonly TenantEntity _a;
    private readonly TenantEntity _b;
    private readonly Guid _user = Guid.NewGuid();

    public TenantQueryFilterTests()
    {
        _a = _env.AddTenant("A One", "a-one");
        _b = _env.AddTenant("B One", "b-one");

        _env.AddSetting(_a.Id, "general.timezone", "Asia/Karachi");
        _env.AddSetting(_b.Id, "general.timezone", "UTC");
        _env.AddMember(_a.Id, _user, isOwner: true);
        // Later JoinedAt than _a's membership, so FindPreferredTenantIdAsync is deterministic.
        _env.AddMember(_b.Id, _user, joinedAt: _env.UtcNow.AddMinutes(5));
        _env.Seed(db =>
        {
            db.AuditEntries.Add(new TenantAuditEntry { Id = Guid.NewGuid(), TenantId = _a.Id, Action = "a", OccurredAt = _env.UtcNow });
            db.AuditEntries.Add(new TenantAuditEntry { Id = Guid.NewGuid(), TenantId = _b.Id, Action = "b", OccurredAt = _env.UtcNow });
            db.OutboxMessages.Add(Message(_a.Id, 1));
            db.OutboxMessages.Add(Message(_b.Id, 1));
        });
    }

    public void Dispose() => _env.Dispose();

    private TenantOutboxMessage Message(Guid tenantId, long sequence) => new()
    {
        EventId = Guid.NewGuid(),
        TenantId = tenantId,
        Sequence = sequence,
        EventType = TenantOutboxEventTypes.MemberAdded,
        SchemaVersion = 1,
        PayloadJson = "{}",
        OccurredAt = _env.UtcNow,
        CreatedAt = _env.UtcNow,
        NextAttemptAt = _env.UtcNow
    };

    [Fact]
    public async Task BoundContext_SeesOnlyItsOwnTenantsRows()
    {
        using var db = _env.NewContextFor(_a.Id);

        Assert.Equal(new[] { _a.Id }, (await db.Settings.AsNoTracking().ToListAsync()).Select(s => s.TenantId).Distinct());
        Assert.Equal(new[] { _a.Id }, (await db.Members.AsNoTracking().ToListAsync()).Select(m => m.TenantId).Distinct());
        Assert.Equal(new[] { "a" }, (await db.AuditEntries.AsNoTracking().ToListAsync()).Select(e => e.Action));
        Assert.Equal(new[] { _a.Id }, (await db.OutboxMessages.AsNoTracking().ToListAsync()).Select(m => m.TenantId).Distinct());
    }

    [Fact]
    public async Task UnboundContext_SeesNoTenantOwnedRows()
    {
        using var db = _env.NewContextFor(null);

        Assert.Empty(await db.Settings.AsNoTracking().ToListAsync());
        Assert.Empty(await db.Members.AsNoTracking().ToListAsync());
        Assert.Empty(await db.AuditEntries.AsNoTracking().ToListAsync());
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task BoundContext_StillHidesRemovedMembers()
    {
        var removedUser = Guid.NewGuid();
        _env.Seed(db => db.Members.Add(new TenantMember
        {
            TenantId = _a.Id,
            UserId = removedUser,
            JoinedAt = _env.UtcNow,
            RemovedAt = _env.UtcNow
        }));

        using var db = _env.NewContextFor(_a.Id);

        // The combined filter keeps the soft-delete leg: the removed row stays invisible
        // even to its own tenant (a second HasQueryFilter would have replaced it).
        Assert.DoesNotContain(await db.Members.AsNoTracking().ToListAsync(), m => m.UserId == removedUser);
        Assert.Contains(await db.Members.AsNoTracking().ToListAsync(), m => m.UserId == _user);
    }

    [Fact]
    public async Task TenantsRegistrySet_IsNotTenantFiltered()
    {
        using var unbound = _env.NewContextFor(null);
        Assert.Equal(2, await unbound.Tenants.AsNoTracking().CountAsync());

        using var bound = _env.NewContextFor(_a.Id);
        Assert.Equal(2, await bound.Tenants.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task RepositoryPrimitives_BypassExplicitly_AndKeepTheirPredicates()
    {
        using var db = _env.NewContextFor(null);
        var members = new TenantMemberRepository(db);
        var settings = new TenantSettingRepository(db);
        var audit = new TenantAuditRepository(db);

        // Resolution runs before any tenant is resolved: it must still find the member,
        // for the tenant it names explicitly — and only that tenant.
        Assert.NotNull(await members.FindAsync(_a.Id, _user));
        Assert.Null(await members.FindAsync(_b.Id, Guid.NewGuid()));
        Assert.Equal(_a.Id, await members.FindPreferredTenantIdAsync(_user));
        Assert.False(await members.HasDefaultAsync(_user));
        Assert.Equal(1, await members.CountOwnersAsync(_a.Id));

        Assert.Single(await settings.ListAsync(_b.Id));
        var (items, total) = await audit.ListAsync(_a.Id, page: 1, pageSize: 10);
        Assert.Equal(1, total);
        Assert.Equal("a", Assert.Single(items).Action);
    }

    [Fact]
    public async Task IsSoleOwner_NestedOwnerCount_BypassesTheFilter()
    {
        // The nested owner count inside IsSoleOwnerOfAnyActiveTenantAsync is a query root
        // of its own: on an unbound context it must still count ALL owners of the tenant
        // (its own IgnoreQueryFilters), or every owner would look "sole" (count 0 <= 1).
        using var db = _env.NewContextFor(null);
        var members = new TenantMemberRepository(db);

        // _user is the only owner of _a (plain member of _b).
        Assert.True(await members.IsSoleOwnerOfAnyActiveTenantAsync(_user));

        _env.AddMember(_a.Id, Guid.NewGuid(), isOwner: true);
        Assert.False(await members.IsSoleOwnerOfAnyActiveTenantAsync(_user));
    }

    [Fact]
    public async Task Dispatcher_EarlierUndeliveredMessage_BlocksLaterSequence()
    {
        // The per-tenant ordering guard is a nested OutboxMessages root inside the claim
        // predicate: it must bypass explicitly too, or on the dispatcher's unbound
        // contexts the guard sees nothing and later sequences claim out of order.
        var (provider, dispatcher) = CreateDispatcherHarness(db =>
        {
            db.OutboxMessages.Add(Message(_a.Id, 1));
            db.OutboxMessages.Add(Message(_a.Id, 2));
        });
        using var _ = provider;

        Assert.Equal(1, await dispatcher.RunOnceAsync(default));

        var stats = await dispatcher.GetStatsAsync(default);
        Assert.Equal(1, stats.Pending);
    }

    private (ServiceProvider Provider, TenantOutboxDispatcher Dispatcher) CreateDispatcherHarness(
        Action<TenantDbContext> seed)
    {
        var connection = new SqliteConnection("DataSource=:memory:;Foreign Keys=True");
        connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TenantDbContext>(o => o.UseSqlite(connection));
        services.AddScoped<ITenantOutboxTransport>(_ => new AcceptTransport());
        var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
            db.Database.EnsureCreated();
            seed(db);
            db.SaveChanges();
        }

        var dispatcher = new TenantOutboxDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TenantOutboxOptions()),
            _env.Time,
            NullLogger<TenantOutboxDispatcher>.Instance);
        return (provider, dispatcher);
    }

    [Fact]
    public async Task Dispatcher_ClaimsAcrossTenants_WithUnboundContexts()
    {
        var connection = new SqliteConnection("DataSource=:memory:;Foreign Keys=True");
        connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        // No ICurrentTenant is registered: every context the dispatcher creates is unbound,
        // so only its explicit bypasses let the claim scan see any rows at all.
        services.AddDbContext<TenantDbContext>(o => o.UseSqlite(connection));
        services.AddScoped<ITenantOutboxTransport>(_ => new AcceptTransport());
        using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
            db.Database.EnsureCreated();
            db.OutboxMessages.Add(Message(_a.Id, 1));
            db.OutboxMessages.Add(Message(_b.Id, 1));
            db.SaveChanges();
        }

        var dispatcher = new TenantOutboxDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TenantOutboxOptions()),
            _env.Time,
            NullLogger<TenantOutboxDispatcher>.Instance);

        Assert.Equal(2, await dispatcher.RunOnceAsync(default));

        var stats = await dispatcher.GetStatsAsync(default);
        Assert.Equal(0, stats.Pending);
    }

    private sealed class AcceptTransport : ITenantOutboxTransport
    {
        public Task<TenantOutboxDeliveryResult> DeliverAsync(TenantOutboxEnvelope envelope, CancellationToken ct)
            => Task.FromResult(TenantOutboxDeliveryResult.Accepted());
    }
}
