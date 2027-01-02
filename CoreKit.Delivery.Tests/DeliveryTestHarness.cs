using System.Security.Claims;
using CoreKit.Delivery.Contracts;
using CoreKit.Delivery.Persistence;
using CoreKit.Delivery.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CoreKit.Delivery.Tests;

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
    public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class TestHttpContextAccessor : IHttpContextAccessor
{
    public TestHttpContextAccessor(Guid actorId)
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("sub", actorId.ToString()) }, "test"))
        };
    }
    public HttpContext? HttpContext { get; set; }
}

internal sealed class FakePermissions : IDeliveryPermissionChecker
{
    public bool AllowAll { get; set; } = true;
    public HashSet<string> Allowed { get; } = new(StringComparer.Ordinal);
    public List<string> FreshChecks { get; } = new();
    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(AllowAll || Allowed.Contains(permission));
    public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
    {
        FreshChecks.Add(permission);
        return Task.FromResult(AllowAll || Allowed.Contains(permission));
    }
}

internal sealed class FakeTenantStatus : IDeliveryTenantStatusChecker
{
    public bool Active { get; set; } = true;
    public Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(Active);
}

internal sealed class FakeBranches : IDeliveryBranchPort
{
    private readonly Dictionary<(Guid, Guid), DeliveryBranchFactsDto> _branches = new();
    public DeliveryBranchFactsDto Add(Guid tenantId, Guid branchId,
        decimal? lat = 31.5204m, decimal? lng = 74.3587m,
        bool storeClosed = false, bool branchClosed = false,
        bool branchActive = false, bool hasOtherChannel = false,
        bool cashOnDeliveryEnabled = true, bool deliveryPaused = false)
    {
        var facts = new DeliveryBranchFactsDto(branchId, "Main Branch", lat, lng, storeClosed, branchClosed,
            branchActive, hasOtherChannel, cashOnDeliveryEnabled, deliveryPaused);
        _branches[(tenantId, branchId)] = facts;
        return facts;
    }
    public Task<DeliveryBranchFactsDto?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => Task.FromResult(_branches.TryGetValue((tenantId, branchId), out var facts) ? facts : null);
    public int BatchCalls { get; private set; }
    public Task<IReadOnlyList<DeliveryBranchFactsDto>> GetBranchesAsync(Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct = default)
    {
        BatchCalls++;
        return Task.FromResult<IReadOnlyList<DeliveryBranchFactsDto>>(branchIds
            .Where(id => _branches.ContainsKey((tenantId, id)))
            .Select(id => _branches[(tenantId, id)]).ToArray());
    }
}

internal sealed class FakeMembership : IDeliveryMembershipPort
{
    public HashSet<(Guid, Guid)> Members { get; } = new();
    /// <summary>MVP-10: members who do not work at the branch.</summary>
    public HashSet<Guid> IneligibleRiders { get; } = new();
    public bool Throw { get; set; }
    public Task<bool> IsEligibleRiderAsync(Guid tenantId, Guid branchId, Guid userId, CancellationToken ct = default)
        => Throw ? throw new InvalidOperationException("membership unavailable")
                 : Task.FromResult(Members.Contains((tenantId, userId)) && !IneligibleRiders.Contains(userId));
    public Task<bool> IsTenantMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => Throw ? throw new InvalidOperationException("membership unavailable")
                 : Task.FromResult(Members.Contains((tenantId, userId)));
}

internal sealed class FakeEntitlement : IDeliveryEntitlementPort
{
    public bool Entitled { get; set; } = true;
    public DeliveryZoneLimitDto ZoneLimit { get; set; } = new(true, true, 0); // unlimited unless a test sets a limit
    public Task<bool> HasDeliveryEntitlementAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(Entitled);
    public Task<DeliveryZoneLimitDto> GetZoneLimitAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(ZoneLimit);
}

internal sealed class FakeOrders : IDeliveryOrderPort
{
    private readonly Dictionary<Guid, DeliveryOrderFactsDto> _orders = new();
    public DeliveryOrderFactsDto Add(Guid tenantId, Guid branchId, string type = "Delivery",
        string status = "Ready", bool terminal = false, Guid? orderId = null,
        string? deliveryZoneName = null)
    {
        var facts = new DeliveryOrderFactsDto(orderId ?? Guid.NewGuid(), tenantId, branchId,
            "DK-MAIN-20261212-0001", type, status, terminal,
            "Customer", "+923001234567", "House 1, Street 2", null,
            31.52m, 74.36m, 700m, "PKR", 150m, new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc),
            deliveryZoneName);
        _orders[facts.OrderId] = facts;
        return facts;
    }
    public void SetStatus(Guid orderId, string status, bool terminal = false)
        => _orders[orderId] = _orders[orderId] with { OrderStatus = status, IsTerminal = terminal };
    public Task<DeliveryOrderFactsDto?> GetOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        => Task.FromResult(_orders.TryGetValue(orderId, out var facts) && facts.TenantId == tenantId ? facts : null);
    public Task<DeliveryBoardFactsDto> ListDeliveryOrdersAsync(Guid tenantId, Guid? branchId, CancellationToken ct = default)
    {
        var items = _orders.Values
            .Where(o => o.TenantId == tenantId && o.OrderType == "Delivery"
                        && (branchId is null || o.BranchId == branchId))
            .OrderByDescending(o => o.CreatedAtUtc).ToArray();
        var totalActive = items.Count(o => o.OrderStatus != "Completed");
        return Task.FromResult(new DeliveryBoardFactsDto(items, totalActive, false));
    }
}

internal sealed class FakeCod : IDeliveryCodPort
{
    public bool Collected { get; set; } = true;
    public Task<bool> IsCodCollectedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        => Task.FromResult(Collected);
}

/// <summary>One tenant + branch + real DeliveryService over SQLite.</summary>
internal sealed class DeliveryHarness : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    public DeliveryDbContext Db { get; }
    public TestTenant Tenant { get; } = new();
    public TestTime Time { get; } = new();
    public Guid Actor { get; } = Guid.NewGuid();
    public Guid TenantId { get; } = Guid.NewGuid();
    public Guid BranchId { get; } = Guid.NewGuid();
    public FakePermissions Permissions { get; } = new();
    public FakeTenantStatus TenantStatus { get; } = new();
    public FakeBranches Branches { get; } = new();
    public FakeMembership Membership { get; } = new();
    public FakeEntitlement Entitlement { get; } = new();
    public FakeOrders Orders { get; } = new();
    public FakeCod Cod { get; } = new();
    public DeliveryService Service { get; }

    public DeliveryHarness(DeliveryOptions? deliveryOptions = null)
    {
        _connection.Open();
        Tenant.Id = TenantId;
        var options = new DbContextOptionsBuilder<DeliveryDbContext>()
            .UseSqlite(_connection).Options;
        Db = new DeliveryDbContext(options, Tenant);
        Db.Database.EnsureCreated();
        Branches.Add(TenantId, BranchId);
        Service = new DeliveryService(Db, Tenant, new TestHttpContextAccessor(Actor), Time,
            permissions: Permissions, tenantStatus: TenantStatus, branches: Branches,
            membership: Membership, entitlements: Entitlement, orders: Orders, cod: Cod,
            options: deliveryOptions is null ? null : Options.Create(deliveryOptions));
    }

    public async Task<BranchDeliverySettingsDto> EnableAsync(
        decimal fee = 150m, decimal? radius = null, string? area = null,
        IReadOnlyList<GeoPointDto>? polygon = null)
    {
        var result = await Service.UpdateSettingsAsync(BranchId,
            new UpdateDeliverySettingsRequest(true, fee, radius, area, polygon));
        if (!result.IsSuccess) throw new InvalidOperationException(result.Failure!.Code);
        return result.Value!;
    }

    public void Dispose() { Db.Dispose(); _connection.Dispose(); }
}
