using System.Security.Claims;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.FeatureFlags.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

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
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        using var db = NewDb();
        db.Database.EnsureCreated();
    }

    private FeatureFlagsDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<FeatureFlagsDbContext>()
            .UseSqlite(_connection).Options;
        return new FeatureFlagsDbContext(options);
    }

    public FeatureFlagService Service(bool withActor = true, bool withPermissions = true)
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
            withPermissions ? Permissions : null);
    }

    public FeatureFlagsDbContext Db() => NewDb();

    public static CreateFeatureFlagRequest Create(
        string key = "reports.advanced",
        FeatureFlagLifecycle lifecycle = FeatureFlagLifecycle.Released,
        bool defaultEnabled = true,
        string[]? environments = null,
        string owningModule = "Orders",
        string? entitlementDependency = null)
        => new(key, "Advanced reports", null, owningModule, lifecycle, defaultEnabled,
            environments ?? new[] { "Production" },
            EntitlementKeyDependency: entitlementDependency);

    public static UpdateFeatureFlagRequest Update(
        FeatureFlagLifecycle lifecycle = FeatureFlagLifecycle.Released,
        bool defaultEnabled = true,
        bool killSwitch = false,
        string[]? environments = null,
        string? reason = null)
        => new("Advanced reports", null, lifecycle, defaultEnabled,
            environments ?? new[] { "Production" }, killSwitch, Reason: reason);

    public void Dispose() => _connection.Dispose();
}
