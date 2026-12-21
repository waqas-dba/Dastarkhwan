using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Settings;
using CoreKit.Tenant.Persistence;
using CoreKit.Tenant.Resolution;
using CoreKit.Tenant.Services;
using Dastarkhwan.Integration.Membership;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// P1-2 real-leg bridge proof: the Integration tenant membership
/// provider + Notifications status bridge over the REAL
/// TenantMembershipReader/TenantInfoProvider on SQLite. A Suspended
/// tenant's member resolves only through the allowing-suspended leg;
/// the status bridge reports the status name and fails closed.
/// </summary>
public sealed class NotificationsSuspendedBridgeTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TenantDbContext _db;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();

    public NotificationsSuspendedBridgeTests()
    {
        _connection.Open();
        _db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>()
            .UseSqlite(_connection).Options, new CurrentTenant());
        _db.Database.EnsureCreated();
        var now = new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        _db.Tenants.Add(new TenantEntity
        {
            Id = _tenantId, Name = "Acme Foods",
            NormalizedName = TenantEntity.NormalizeName("Acme Foods"),
            Status = TenantStatus.Suspended,
            CreatedAt = now, StatusChangedAt = now,
            ConcurrencyStamp = Guid.NewGuid(),
        });
        _db.Members.Add(new TenantMember
        {
            TenantId = _tenantId, UserId = _userId,
            IsOwner = true, IsDefault = true, JoinedAt = now,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _cache.Dispose(); }

    private TenantMembershipReader Reader() => new(
        new TenantMemberRepository(_db), new TenantRepository(_db),
        _cache, Options.Create(new TenantOptions()));

    [Fact]
    public async Task Suspended_tenant_member_resolves_only_via_notifications_leg()
    {
        var provider = new TenantScopeMembershipProvider(Reader());
        Assert.Null(await provider.FindAsync(_tenantId, _userId));
        var member = await provider.FindAllowingSuspendedScopeAsync(_tenantId, _userId);
        Assert.NotNull(member);
        Assert.True(member!.IsOwner);
    }

    [Fact]
    public async Task Status_bridge_reports_name_and_fails_closed()
    {
        var bridge = new NotificationsTenantStatusBridge(new TenantInfoProvider(
            new TenantRepository(_db), _cache, Options.Create(new TenantOptions())));
        Assert.Equal("Suspended", await bridge.GetTenantStatusAsync(_tenantId));
        Assert.Null(await bridge.GetTenantStatusAsync(Guid.NewGuid()));
        Assert.Null(await new NotificationsTenantStatusBridge()
            .GetTenantStatusAsync(_tenantId));
    }
}
