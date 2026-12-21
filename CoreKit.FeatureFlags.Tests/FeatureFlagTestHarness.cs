using System.Security.Claims;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.FeatureFlags.Services;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreKit.FeatureFlags.Tests;

internal sealed class TestTenant : ICurrentTenant
{
    public Guid? Id { get; set; }
    public bool IsResolved => Id.HasValue;
    public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
    public IDisposable Change(Guid? tenantId)
    {
        var previous = Id; Id = tenantId;
        return new Restore(this, previous);
    }
    private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
    {
        public void Dispose() => tenant.Id = previous;
    }
}

internal sealed class TestTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    // Every read advances the clock 100 ms: audit rows written by
    // successive operations get strictly increasing OccurredAtUtc, so
    // ListAuditAsync ordering (newest first) is deterministic. A
    // frozen clock tied every row and left the order to the random
    // Guid tie-break — the kill-switch audit assertion flaked on
    // which row landed first (final testing D3). 100 ms keeps the
    // 30 s snapshot-TTL test's margins intact.
    public override DateTimeOffset GetUtcNow()
    {
        var now = Now;
        Now += TimeSpan.FromMilliseconds(100);
        return now;
    }
}

internal sealed class FakePlatformPermissions : IFeatureFlagPermissionChecker
{
    public bool Allow { get; set; } = true;
    public List<string> Checks { get; } = new();
    public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
    {
        Checks.Add(permission);
        return Task.FromResult(Allow && permission == FeatureFlagPermissionNames.Manage);
    }
}

internal sealed class FakeTenantIdLookup : ITenantIdLookup
{
    public HashSet<Guid> Known { get; } = new();
    public bool Throw { get; set; }
    public Task<IReadOnlyList<Guid>> ListAllTenantIdsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Guid>>(Known.ToArray());
    public Task<bool> ExistsAsync(Guid tenantId, CancellationToken ct = default)
        => Throw
            ? throw new InvalidOperationException("tenant lookup down")
            : Task.FromResult(Known.Contains(tenantId));
}

internal sealed class TestFeatureFlagRegistry : IFeatureFlagRegistry
{
    public IReadOnlyList<RegisteredFeatureFlag> All { get; } = new[]
    {
        new RegisteredFeatureFlag("test.sample_feature", "Sample feature", null, "Orders",
            null, new[] { "Production", "Staging" }, "2026.12.20.1", "2027.06.01.1"),
        new RegisteredFeatureFlag("catalog.deals_preview", "Deals preview", null, "Catalog",
            "store.digital_menu", new[] { "Production", "Staging" }, "test"),
    };

    public bool TryGet(string? key, out RegisteredFeatureFlag definition)
    {
        definition = null!;
        return key is not null && All.FirstOrDefault(x =>
            string.Equals(x.Key, key.Trim(), StringComparison.OrdinalIgnoreCase)) is { } found
            && Return(found, out definition);
    }

    private static bool Return(RegisteredFeatureFlag found, out RegisteredFeatureFlag definition)
    {
        definition = found;
        return true;
    }
}

internal sealed class TestEntitlementReader(bool entitled) : ISubscriptionEntitlementReader
{
    public Task<EffectiveEntitlementDto> GetEntitlementAsync(Guid tenantId, string featureKey,
        CancellationToken ct = default)
        => Task.FromResult(new EffectiveEntitlementDto(featureKey, EntitlementType.Boolean,
            true, false, entitled, null));

    public Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult(entitled);

    public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult<decimal?>(null);

    public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage,
        CancellationToken ct = default) => Task.FromResult(false);

    public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<SubscriptionStatus?>(entitled ? SubscriptionStatus.Active : SubscriptionStatus.Expired);
}

/// <summary>SQLite-backed harness: one in-memory database, services
/// rebuilt per "request" over the same connection and the SAME
/// singleton cache/options, exactly like the host composition.</summary>
internal sealed class FeatureFlagHarness : IDisposable
{
    private readonly SqliteConnection _connection;

    public Guid ActorId { get; } = Guid.NewGuid();
    public Guid TenantId { get; } = Guid.NewGuid();
    public Guid OtherTenantId { get; } = Guid.NewGuid();
    public Guid InternalTenantId { get; } = Guid.NewGuid();
    public TestTenant Tenant { get; } = new();
    public TestTime Time { get; } = new();
    public FakePlatformPermissions Permissions { get; } = new();
    public FakeTenantIdLookup TenantLookup { get; } = new();
    /// <summary>Optional EF interceptor for database-failure tests.</summary>
    public DbCommandInterceptor? Interceptor { get; set; }
    public TestFeatureFlagRegistry Registry { get; } = new();
    public FeatureFlagSnapshotCache Cache { get; } = new();
    public FeatureFlagOptions Options { get; }

    public FeatureFlagHarness(string environment = "Production")
    {
        Options = new FeatureFlagOptions
        {
            EnvironmentName = environment,
            InternalTenantIds = new[] { InternalTenantId },
        };
        Tenant.Id = TenantId;
        TenantLookup.Known.UnionWith(new[] { TenantId, OtherTenantId, InternalTenantId });
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        using var db = NewDb();
        db.Database.EnsureCreated();
    }

    private FeatureFlagsDbContext NewDb()
    {
        var builder = new DbContextOptionsBuilder<FeatureFlagsDbContext>()
            .UseSqlite(_connection);
        if (Interceptor is not null) builder.AddInterceptors(Interceptor);
        return new FeatureFlagsDbContext(builder.Options);
    }

    /// <summary>Current stored stamp, for update calls in tests that
    /// do not thread DTOs through.</summary>
    public async Task<Guid> StampAsync(string key = "test.sample_feature")
    {
        await using var db = NewDb();
        return await db.Features.AsNoTracking()
            .Where(x => x.Key == key).Select(x => x.ConcurrencyStamp).SingleAsync();
    }

    public FeatureFlagService Service(bool withActor = true, bool withPermissions = true,
        ISubscriptionEntitlementReader? subscriptions = null, bool withTenantLookup = true,
        IFeatureFlagRegistry? registry = null)
    {
        var http = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = withActor
                    ? new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim("sub", ActorId.ToString()) }, "test"))
                    : new ClaimsPrincipal(new ClaimsIdentity()),
            },
        };
        return new FeatureFlagService(NewDb(), Tenant, http, Time, Cache, Options,
            withPermissions ? Permissions : null, subscriptions: subscriptions,
            registry: registry ?? Registry,
            tenantLookup: withTenantLookup ? TenantLookup : null);
    }

    public FeatureFlagsDbContext Db() => NewDb();

    public static CreateFeatureFlagRequest Create(
        string key = "test.sample_feature",
        FeatureFlagLifecycle lifecycle = FeatureFlagLifecycle.Released,
        bool defaultEnabled = true,
        string[]? environments = null,
        string? owningModule = null,
        string? entitlementDependency = null,
        string? name = null,
        string? introducedInRelease = null,
        string? retiredInRelease = null)
    {
        // Registry-matching metadata by default (create refuses
        // mismatches); tests override one field to prove refusal.
        var registered = new TestFeatureFlagRegistry().All
            .FirstOrDefault(x => x.Key == key);
        return new CreateFeatureFlagRequest(key,
            name ?? registered?.Name ?? "Sample feature",
            registered?.Description,
            owningModule ?? registered?.OwningModule ?? "Orders",
            lifecycle, defaultEnabled,
            environments ?? new[] { "Production" },
            EntitlementKeyDependency: entitlementDependency ?? registered?.EntitlementKeyDependency,
            IntroducedInRelease: introducedInRelease ?? registered?.IntroducedInRelease,
            RetiredInRelease: retiredInRelease ?? registered?.RetiredInRelease);
    }

    public static UpdateFeatureFlagRequest Update(
        FeatureFlagLifecycle lifecycle = FeatureFlagLifecycle.Released,
        bool defaultEnabled = true,
        bool killSwitch = false,
        string[]? environments = null,
        string? reason = "test update",
        Guid concurrencyStamp = default,
        string? retiredInRelease = "2027.06.01.1")
        => new(lifecycle, defaultEnabled,
            environments ?? new[] { "Production" }, killSwitch,
            Reason: reason, ConcurrencyStamp: concurrencyStamp,
            Name: "Sample feature", OwningModule: "Orders",
            IntroducedInRelease: "2026.12.20.1", RetiredInRelease: retiredInRelease);

    public static async Task<FeatureFlagResult<FeatureFlagDto>> CreateConfiguredAsync(
        FeatureFlagService service,
        CreateFeatureFlagRequest request)
    {
        var created = await service.CreateAsync(request);
        if (!created.IsSuccess) return created;
        var registered = new TestFeatureFlagRegistry().All.Single(x => x.Key == request.Key);

        var path = request.Lifecycle switch
        {
            FeatureFlagLifecycle.Proposed => Array.Empty<FeatureFlagLifecycle>(),
            FeatureFlagLifecycle.InDevelopment => new[] { FeatureFlagLifecycle.InDevelopment },
            FeatureFlagLifecycle.Preview => new[] { FeatureFlagLifecycle.InDevelopment, FeatureFlagLifecycle.Preview },
            FeatureFlagLifecycle.Released => new[] { FeatureFlagLifecycle.InDevelopment, FeatureFlagLifecycle.Preview, FeatureFlagLifecycle.Released },
            FeatureFlagLifecycle.Deprecated => new[] { FeatureFlagLifecycle.InDevelopment, FeatureFlagLifecycle.Preview, FeatureFlagLifecycle.Released, FeatureFlagLifecycle.Deprecated },
            FeatureFlagLifecycle.Disabled => new[] { FeatureFlagLifecycle.Disabled },
            FeatureFlagLifecycle.Retired => new[] { FeatureFlagLifecycle.Retired },
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };

        FeatureFlagResult<FeatureFlagDto> result = created;
        foreach (var stage in path)
        {
            result = await service.UpdateAsync(request.Key,
                new UpdateFeatureFlagRequest(stage,
                    stage == request.Lifecycle && request.DefaultEnabled,
                    request.Environments, false,
                    Reason: "test configuration",
                    ConcurrencyStamp: result.Value!.ConcurrencyStamp,
                    Name: registered.Name, Description: registered.Description,
                    OwningModule: registered.OwningModule,
                    EntitlementKeyDependency: request.EntitlementKeyDependency,
                    IntroducedInRelease: registered.IntroducedInRelease,
                    RetiredInRelease: registered.RetiredInRelease));
            if (!result.IsSuccess) return result;
        }
        if (path.Length == 0 && (request.DefaultEnabled || request.Environments.Count != 1
                || request.Environments[0] != "Production"))
            result = await service.UpdateAsync(request.Key,
                new UpdateFeatureFlagRequest(request.Lifecycle,
                    request.DefaultEnabled, request.Environments, false,
                    Reason: "test configuration",
                    ConcurrencyStamp: result.Value!.ConcurrencyStamp,
                    Name: registered.Name, Description: registered.Description,
                    OwningModule: registered.OwningModule,
                    EntitlementKeyDependency: request.EntitlementKeyDependency,
                    IntroducedInRelease: registered.IntroducedInRelease,
                    RetiredInRelease: registered.RetiredInRelease));
        return result;
    }

    public void Dispose() => _connection.Dispose();
}
