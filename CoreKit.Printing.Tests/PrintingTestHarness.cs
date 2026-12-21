using System.Security.Claims;
using CoreKit.Access.Contracts;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Printing.Contracts;
using CoreKit.Printing.Persistence;
using CoreKit.Printing.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Printing.Tests;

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

/// <summary>Tenant-scope permission fake. Branch-only holders are
/// modelled by NOT granting here and granting in FakeBranchGuard —
/// exactly how the real checker/guard pair splits (D-153).</summary>
internal sealed class FakePermissions : IPrintingPermissionChecker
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

internal sealed class FakeTenantStatus : IPrintingTenantStatusChecker
{
    public bool Active { get; set; } = true;
    public Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(Active);
}

/// <summary>Branch-grant fake: (branch, permission) pairs the caller
/// holds in branch scope, plus tenant-scope permissions for the
/// store.manage write leg. AuthorizedBranchIdsAsync mirrors the real
/// guard: null when tenant-wide, else the granted branches.</summary>
internal sealed class FakeBranchGuard : IBranchAccessGuard
{
    private readonly FakePermissions _tenantPermissions;
    public FakeBranchGuard(FakePermissions tenantPermissions) => _tenantPermissions = tenantPermissions;
    public HashSet<(Guid BranchId, string Permission)> BranchGrants { get; } = new();

    public Task<bool> HasPermissionForBranchAsync(
        Guid branchId, string permission, bool fresh = false, CancellationToken ct = default)
        => Task.FromResult(
            _tenantPermissions.AllowAll || _tenantPermissions.Allowed.Contains(permission)
            || BranchGrants.Contains((branchId, permission)));

    public Task<bool> HasTenantPermissionAsync(
        string permission, bool fresh = false, CancellationToken ct = default)
        => Task.FromResult(_tenantPermissions.AllowAll || _tenantPermissions.Allowed.Contains(permission));

    public Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(
        string permission, CancellationToken ct = default)
    {
        if (_tenantPermissions.AllowAll || _tenantPermissions.Allowed.Contains(permission))
            return Task.FromResult<IReadOnlyList<Guid>?>(null);
        IReadOnlyList<Guid> branches = BranchGrants
            .Where(g => g.Permission == permission).Select(g => g.BranchId).Distinct().ToArray();
        return Task.FromResult<IReadOnlyList<Guid>?>(branches);
    }
}

internal sealed class FakeBranches : IPrintingBranchPort
{
    private readonly Dictionary<(Guid, Guid), PrintingBranchFactsDto> _branches = new();
    public PrintingBranchIdentityDto? Identity { get; set; } = new(
        "https://cdn.example/logo.png", "0300-1111111", "0300-2222222",
        "Main Bazaar, Mirpur", "Asia/Karachi");

    public PrintingBranchFactsDto Add(Guid tenantId, Guid branchId,
        bool storeClosed = false, bool branchClosed = false)
    {
        var facts = new PrintingBranchFactsDto(branchId, "Main Branch", storeClosed, branchClosed);
        _branches[(tenantId, branchId)] = facts;
        return facts;
    }

    public Task<PrintingBranchFactsDto?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => Task.FromResult(_branches.TryGetValue((tenantId, branchId), out var facts) ? facts : null);

    public Task<PrintingBranchIdentityDto?> GetBranchIdentityAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => Task.FromResult(_branches.ContainsKey((tenantId, branchId)) ? Identity : null);
}

internal sealed class FakeOrders : IPrintingOrderPort
{
    private readonly Dictionary<Guid, PrintingOrderSnapshotDto> _orders = new();

    public PrintingOrderSnapshotDto Add(Guid tenantId, Guid branchId, Guid? orderId = null)
    {
        var snapshot = new PrintingOrderSnapshotDto(
            orderId ?? Guid.NewGuid(), tenantId, branchId,
            "DK-MAIN-20261220-0001", "Dastarkhwan Test", "Main Branch",
            "Delivery", "Preparing", "Unpaid", "CashOnDelivery",
            null, null,
            "Ayesha Khan", "+923001234567", "House 1, Street 2, Mirpur",
            "Ring the bell", "Less spicy overall",
            new[]
            {
                new PrintingOrderItemDto("Chicken Karahi", "Half", 2, 900m, 1800m,
                    "Medium spicy", "Extra ginger, no green chilli",
                    new[] { new ReceiptPrintModifierDto("Extra cheese", 100m) },
                    false, Array.Empty<PrintDealComponentDto>()),
                new PrintingOrderItemDto("Family Deal", null, 1, 2500m, 2500m,
                    null, null, Array.Empty<ReceiptPrintModifierDto>(),
                    true,
                    new[]
                    {
                        new PrintDealComponentDto("Chicken Karahi", 1),
                        new PrintDealComponentDto("Naan", 4),
                    },
                    OriginalUnitPrice: 2800m, SavingsAmount: 300m),
            },
            4300m, 200m, 5m, 205m, 0m, 0m, 150m, 4455m, "PKR",
            0m, 0m, 4455m, new DateTime(2026, 12, 20, 8, 30, 0, DateTimeKind.Utc));
        _orders[snapshot.OrderId] = snapshot;
        return snapshot;
    }

    public Task<PrintingOrderSnapshotDto?> GetOrderSnapshotAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        => Task.FromResult(
            _orders.TryGetValue(orderId, out var snapshot) && snapshot.TenantId == tenantId
                ? snapshot : null);
}

/// <summary>printing.enabled evaluator fake. Enabled by default so
/// the pre-flag service tests keep exercising the operations; gate
/// tests flip it off, scope it per tenant, or make it throw. Every
/// evaluation is recorded so tests can prove the key and the
/// resolved tenant the service asked about.</summary>
internal sealed class FakeFeatureFlags : IFeatureFlagEvaluator
{
    public bool Enabled { get; set; } = true;
    public Func<Guid, bool>? EnabledFor { get; set; }
    public bool Throw { get; set; }
    public List<(string Key, Guid TenantId)> Evaluations { get; } = new();

    public Task<bool> IsEnabledAsync(string key, Guid tenantId, CancellationToken ct = default)
    {
        Evaluations.Add((key, tenantId));
        if (Throw) throw new InvalidOperationException("flag store down");
        return Task.FromResult(
            key == KnownFeatureFlags.PrintingEnabled
            && (EnabledFor?.Invoke(tenantId) ?? Enabled));
    }

    public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId, "Production", 0,
            new Dictionary<string, bool>
            {
                [KnownFeatureFlags.PrintingEnabled] =
                    EnabledFor?.Invoke(tenantId) ?? Enabled,
            }));
}

/// <summary>One tenant + branch + real PrintingService over SQLite.</summary>
internal sealed class PrintingHarness : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    public PrintingDbContext Db { get; }
    public TestTenant Tenant { get; } = new();
    public TestTime Time { get; } = new();
    public Guid Actor { get; } = Guid.NewGuid();
    public Guid TenantId { get; } = Guid.NewGuid();
    public Guid BranchId { get; } = Guid.NewGuid();
    public Guid OtherBranchId { get; } = Guid.NewGuid();
    public FakePermissions Permissions { get; } = new();
    public FakeTenantStatus TenantStatus { get; } = new();
    public FakeBranches Branches { get; } = new();
    public FakeOrders Orders { get; } = new();
    public FakeBranchGuard BranchGuard { get; }
    public FakeFeatureFlags FeatureFlags { get; } = new();
    public PrintingService Service { get; }

    public PrintingHarness()
    {
        _connection.Open();
        Tenant.Id = TenantId;
        var options = new DbContextOptionsBuilder<PrintingDbContext>()
            .UseSqlite(_connection).Options;
        Db = new PrintingDbContext(options, Tenant);
        Db.Database.EnsureCreated();
        Branches.Add(TenantId, BranchId);
        Branches.Add(TenantId, OtherBranchId);
        BranchGuard = new FakeBranchGuard(Permissions);
        Service = new PrintingService(Db, Tenant, new TestHttpContextAccessor(Actor), Time,
            permissions: Permissions, tenantStatus: TenantStatus,
            branches: Branches, orders: Orders, branchGuard: BranchGuard,
            featureFlags: FeatureFlags);
    }

    /// <summary>The same service with a different (or no) flag
    /// evaluator — the unwired/throwing fail-closed legs.</summary>
    public PrintingService ServiceWithEvaluator(IFeatureFlagEvaluator? evaluator)
        => new(Db, Tenant, new TestHttpContextAccessor(Actor), Time,
            permissions: Permissions, tenantStatus: TenantStatus,
            branches: Branches, orders: Orders, branchGuard: BranchGuard,
            featureFlags: evaluator);

    /// <summary>Restrict the caller to exactly these tenant-scope
    /// permissions (branch grants stay empty unless a test adds them).</summary>
    public void OnlyTenantPermissions(params string[] permissions)
    {
        Permissions.AllowAll = false;
        Permissions.Allowed.Clear();
        foreach (var permission in permissions) Permissions.Allowed.Add(permission);
    }

    public void Dispose() { Db.Dispose(); _connection.Dispose(); }
}
