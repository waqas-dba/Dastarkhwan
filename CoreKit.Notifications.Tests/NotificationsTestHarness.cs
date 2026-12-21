using System.Security.Claims;
using CoreKit.Access.Contracts;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Persistence;
using CoreKit.Notifications.Push;
using CoreKit.Notifications.Services;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Notifications.Tests;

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
    public DateTimeOffset Now { get; set; } = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

internal sealed class TestHttpContextAccessor : IHttpContextAccessor
{
    public Guid ActorId { get; set; }
    public HttpContext? HttpContext
    {
        get => new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("sub", ActorId.ToString()) }, "test"))
        };
        set { }
    }
}

/// <summary>Access fake: explicit (scope, user) → permissions map.
/// Fresh access answers from the map (manage⇒view expansion is
/// Access's own behaviour, modelled here for subscription.manage so
/// the resolver's reliance on effective permissions is exercised).
/// Assignments are derived from branch/platform entries.</summary>
internal sealed class FakeAccess : IAccessService
{
    public Dictionary<(string ScopeType, Guid ScopeId, Guid UserId), HashSet<string>> Grants { get; } = new();
    public HashSet<(string ScopeType, Guid ScopeId, Guid UserId)> Members { get; } = new();

    /// <summary>Tenants whose status is Suspended: the ordinary fresh
    /// leg answers None for tenant scope (the real membership
    /// provider is Active-only), the allowing-suspended leg still
    /// resolves — modelling the real legs distinctly so a resolver
    /// that calls the wrong one fails here.</summary>
    public HashSet<Guid> SuspendedTenants { get; } = new();

    public void GrantTenant(Guid tenantId, Guid userId, params string[] permissions)
        => Grant(AccessScope.TenantType, tenantId, userId, permissions);
    public void GrantBranch(Guid branchId, Guid userId, params string[] permissions)
        => Grant(AccessScope.BranchType, branchId, userId, permissions);
    public void GrantPlatform(Guid userId, params string[] permissions)
        => Grant(AccessScope.PlatformType, AccessScope.PlatformId, userId, permissions);

    private void Grant(string type, Guid scopeId, Guid userId, string[] permissions)
    {
        Members.Add((type, scopeId, userId));
        if (!Grants.TryGetValue((type, scopeId, userId), out var set))
            Grants[(type, scopeId, userId)] = set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in permissions) set.Add(p);
    }

    public void Revoke(string type, Guid scopeId, Guid userId)
    {
        Grants.Remove((type, scopeId, userId));
        Members.Remove((type, scopeId, userId));
    }

    public Task<EffectiveAccess> GetFreshAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
    {
        if (scope.Type == AccessScope.TenantType && SuspendedTenants.Contains(scope.Id))
            return Task.FromResult(EffectiveAccess.None);
        return GetFreshAccessAllowingSuspendedScopeAsync(userId, scope, ct);
    }

    public Task<EffectiveAccess> GetFreshAccessAllowingSuspendedScopeAsync(
        Guid userId, AccessScope scope, CancellationToken ct = default)
    {
        if (!Members.Contains((scope.Type, scope.Id, userId)))
            return Task.FromResult(EffectiveAccess.None);
        var permissions = Grants.TryGetValue((scope.Type, scope.Id, userId), out var set)
            ? new HashSet<string>(set, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        // Model Access's manage⇒view expansion.
        foreach (var p in permissions.ToArray())
            if (p.EndsWith(".manage", StringComparison.Ordinal))
                permissions.Add(p[..^".manage".Length] + ".view");
        return Task.FromResult(new EffectiveAccess(
            true, false, permissions, Array.Empty<string>()));
    }

    public Task<EffectiveAccess> GetAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
        => GetFreshAccessAsync(userId, scope, ct);
    public async Task<bool> HasPermissionAsync(Guid userId, AccessScope scope, string permission, CancellationToken ct = default)
        => (await GetFreshAccessAsync(userId, scope, ct)).Has(permission);
    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
        => Task.FromResult(false);
    public Task<AccessResult<EffectiveAccess>> GetMyAccessAsync(CancellationToken ct = default)
        => throw new NotSupportedException();
    public Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(AccessScope scope, string roleName, long? membershipGeneration, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());
    public Task<bool> UserHasRoleAsync(AccessScope scope, Guid userId, string roleName, long? membershipGeneration, CancellationToken ct = default)
        => Task.FromResult(false);
    public Task<IReadOnlyList<AccessRoleDto>> ListRolesAsync(AccessScope scope, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AccessRoleDto>>(Array.Empty<AccessRoleDto>());

    public Task<IReadOnlyList<BranchAccessDto>> GetBranchAccessAsync(Guid userId, CancellationToken ct = default)
    {
        IReadOnlyList<BranchAccessDto> rows = Grants
            .Where(g => g.Key.ScopeType == AccessScope.BranchType && g.Key.UserId == userId)
            .Select(g => new BranchAccessDto(g.Key.ScopeId, Array.Empty<string>(),
                g.Value.Order(StringComparer.Ordinal).ToArray()))
            .ToArray();
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<ScopeAssignmentDto>> ListScopeAssignmentsAsync(AccessScope scope, CancellationToken ct = default)
    {
        IReadOnlyList<ScopeAssignmentDto> rows = Members
            .Where(m => m.ScopeType == scope.Type && m.ScopeId == scope.Id)
            .Select(m => new ScopeAssignmentDto(m.UserId, Guid.Empty, "Role", 1))
            .ToArray();
        return Task.FromResult(rows);
    }
}

internal sealed class FakeMembers : ITenantMembershipReader
{
    public Dictionary<Guid, List<(Guid UserId, bool IsOwner)>> ByTenant { get; } = new();
    public HashSet<(Guid TenantId, Guid UserId)> Suspended { get; } = new();

    /// <summary>Tenant status per tenant (default Active), modelling
    /// the real reader: FindFresh/ListMembers answer only for Active
    /// tenants; the allowing-suspended legs also answer for
    /// Suspended; Pending/Archived answer nobody.</summary>
    public Dictionary<Guid, string> TenantStatuses { get; } = new();
    private string StatusOf(Guid tenantId)
        => TenantStatuses.GetValueOrDefault(tenantId, "Active");

    public void Add(Guid tenantId, Guid userId, bool isOwner = false)
    {
        if (!ByTenant.TryGetValue(tenantId, out var list))
            ByTenant[tenantId] = list = new List<(Guid, bool)>();
        if (!list.Any(m => m.UserId == userId)) list.Add((userId, isOwner));
    }

    public Task<TenantMemberInfo?> FindAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => FindFreshAsync(tenantId, userId, ct);

    public Task<TenantMemberInfo?> FindFreshAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => FindCoreAsync(tenantId, userId, allowSuspended: false);

    public Task<TenantMemberInfo?> FindAllowingSuspendedTenantAsync(
        Guid tenantId, Guid userId, CancellationToken ct = default)
        => FindCoreAsync(tenantId, userId, allowSuspended: true);

    private Task<TenantMemberInfo?> FindCoreAsync(Guid tenantId, Guid userId, bool allowSuspended)
    {
        var status = StatusOf(tenantId);
        if (status != "Active" && !(allowSuspended && status == "Suspended"))
            return Task.FromResult<TenantMemberInfo?>(null);
        if (Suspended.Contains((tenantId, userId))) return Task.FromResult<TenantMemberInfo?>(null);
        var member = ByTenant.GetValueOrDefault(tenantId)?.FirstOrDefault(m => m.UserId == userId);
        return Task.FromResult(member is { UserId: var id } && id != Guid.Empty
            ? new TenantMemberInfo(member.Value.IsOwner, 1)
            : null);
    }

    public Task<IReadOnlyList<(Guid TenantId, bool IsOwner, long MembershipGeneration)>> ListForUserIncludingRemovedAsync(
        Guid userId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<(Guid, bool, long)>>(Array.Empty<(Guid, bool, long)>());

    public Task<IReadOnlyList<(Guid UserId, bool IsOwner)>> ListMembersAsync(
        Guid tenantId, CancellationToken ct = default)
        => ListCoreAsync(tenantId, allowSuspended: false);

    public Task<IReadOnlyList<(Guid UserId, bool IsOwner)>> ListMembersAllowingSuspendedTenantAsync(
        Guid tenantId, CancellationToken ct = default)
        => ListCoreAsync(tenantId, allowSuspended: true);

    private Task<IReadOnlyList<(Guid UserId, bool IsOwner)>> ListCoreAsync(
        Guid tenantId, bool allowSuspended)
    {
        var status = StatusOf(tenantId);
        if (status != "Active" && !(allowSuspended && status == "Suspended"))
            return Task.FromResult<IReadOnlyList<(Guid, bool)>>(Array.Empty<(Guid, bool)>());
        IReadOnlyList<(Guid, bool)> rows = (ByTenant.GetValueOrDefault(tenantId)
            ?? new List<(Guid, bool)>())
            .Where(m => !Suspended.Contains((tenantId, m.UserId)))
            .ToArray();
        return Task.FromResult(rows);
    }
}

internal sealed class FakeBranchValidator : IBranchScopeValidator
{
    public Dictionary<Guid, BranchScopeInfo> Branches { get; } = new();
    public void Add(Guid tenantId, Guid branchId, string status = "Active")
        => Branches[branchId] = new BranchScopeInfo(branchId, tenantId, status);
    public Task<BranchScopeInfo?> ValidateAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => Task.FromResult(Branches.TryGetValue(branchId, out var info) && info.TenantId == tenantId
            ? info : null);
}

internal sealed class FakeFlags : IFeatureFlagEvaluator
{
    public bool Enabled { get; set; } = true;
    public HashSet<Guid> EnabledTenants { get; } = new();
    public bool UseTenantSet { get; set; }

    public Task<bool> IsEnabledAsync(string key, Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(UseTenantSet ? EnabledTenants.Contains(tenantId) : Enabled);

    public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId, "Production", 1,
            new Dictionary<string, bool>()));
}

internal sealed class FakeEntitlements : ISubscriptionEntitlementReader
{
    public bool Entitled { get; set; } = true;
    public HashSet<Guid> EntitledTenants { get; } = new();
    public bool UseTenantSet { get; set; }

    public int NotificationsLegCalls { get; private set; }

    public Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult(UseTenantSet ? EntitledTenants.Contains(tenantId) : Entitled);

    /// <summary>Same scripted verdict, counted: PushEligibility must
    /// use THIS leg (the real reader's lapsed-episode value), never
    /// the general one.</summary>
    public Task<bool> HasFeatureForNotificationsAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        NotificationsLegCalls++;
        return HasFeatureAsync(tenantId, featureKey, ct);
    }
    public Task<EffectiveEntitlementDto> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => throw new NotSupportedException();
    public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult<decimal?>(null);
    public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
        => Task.FromResult(false);
    public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<SubscriptionStatus?>(null);
}

internal sealed class FakeSender : IPushSender
{
    public List<PushSendRequest> Sent { get; } = new();
    public Queue<PushSendResult> Results { get; } = new();
    public PushSendResult Default { get; set; } =
        new(PushSendOutcome.Accepted, ProviderMessageId: "projects/p/messages/1");

    public Task<PushSendResult> SendAsync(PushSendRequest request, CancellationToken ct = default)
    {
        Sent.Add(request);
        return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : Default);
    }
}

internal sealed class FakeSources : IPushSourceReader
{
    public Dictionary<string, List<PushSourceEventDto>> Rows { get; } = new();

    public void Add(PushSourceEventDto row)
    {
        if (!Rows.TryGetValue(row.Source, out var list))
            Rows[row.Source] = list = new List<PushSourceEventDto>();
        list.Add(row);
    }

    public Task<IReadOnlyList<PushSourceEventDto>> ListSinceAsync(
        string source, DateTime afterCreatedAtUtc, Guid afterId, int batch,
        CancellationToken ct = default)
    {
        // PostgreSQL uuid order = canonical "N" ordinal order,
        // never Guid.CompareTo (same-timestamp clusters differ).
        IReadOnlyList<PushSourceEventDto> rows = (Rows.GetValueOrDefault(source)
            ?? new List<PushSourceEventDto>())
            .Where(r => r.CreatedAtUtc > afterCreatedAtUtc
                || (r.CreatedAtUtc == afterCreatedAtUtc
                    && string.CompareOrdinal(
                        r.SourceEventId.ToString("N"), afterId.ToString("N")) > 0))
            .OrderBy(r => r.CreatedAtUtc)
            .ThenBy(r => r.SourceEventId.ToString("N"), StringComparer.Ordinal)
            .Take(batch)
            .ToArray();
        return Task.FromResult(rows);
    }

    public Task<(DateTime CreatedAtUtc, Guid Id)?> GetLatestCursorAsync(
        string source, CancellationToken ct = default)
    {
        var latest = (Rows.GetValueOrDefault(source) ?? new List<PushSourceEventDto>())
            .OrderByDescending(r => r.CreatedAtUtc)
            .ThenByDescending(r => r.SourceEventId.ToString("N"), StringComparer.Ordinal)
            .FirstOrDefault();
        return Task.FromResult(latest is null
            ? ((DateTime, Guid)?)null
            : (latest.CreatedAtUtc, latest.SourceEventId));
    }
}

internal sealed class FakeTenantStatus : INotificationsTenantStatusChecker
{
    public string? Status { get; set; } = "Active";
    public Task<string?> GetTenantStatusAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(Status);
}

/// <summary>Full module harness over in-memory SQLite. Configured by
/// default (fake public config + credential path; the fake sender
/// never reads it).</summary>
internal sealed class NotificationsHarness : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public NotificationsDbContext Db { get; }
    public TestTenant Tenant { get; } = new();
    public TestTime Time { get; } = new();
    public TestHttpContextAccessor Http { get; } = new();
    public FakeAccess Access { get; } = new();
    public FakeMembers Members { get; } = new();
    public FakeBranchValidator Branches { get; } = new();
    public FakeFlags Flags { get; } = new();
    public FakeEntitlements Entitlements { get; } = new();
    public FakeSender Sender { get; } = new();
    public FakeSources Sources { get; } = new();
    public FakeTenantStatus TenantStatus { get; } = new();
    public PushOptions Options { get; } = new()
    {
        Enabled = true,
        ApiKey = "test-api-key",
        AuthDomain = "example.firebaseapp.com",
        ProjectId = "example-project",
        MessagingSenderId = "1234567890",
        AppId = "1:1234567890:web:abcdef",
        VapidKey = "test-vapid-public-key",
        ServiceAccountPath = "/nonexistent/service-account.json",
    };

    public Guid TenantId { get; } = Guid.NewGuid();
    public Guid OtherTenantId { get; } = Guid.NewGuid();
    public Guid BranchId { get; } = Guid.NewGuid();
    public Guid OtherBranchId { get; } = Guid.NewGuid();
    public Guid OwnerId { get; } = Guid.NewGuid();
    public Guid CashierId { get; } = Guid.NewGuid();
    public Guid WaiterId { get; } = Guid.NewGuid();
    public Guid KitchenId { get; } = Guid.NewGuid();
    public Guid BranchCashierId { get; } = Guid.NewGuid();
    public Guid OutsiderId { get; } = Guid.NewGuid();
    public Guid PlatformUserId { get; } = Guid.NewGuid();

    public NotificationsHarness()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseSqlite(_connection)
            .Options;
        Db = new NotificationsDbContext(options, Tenant);
        Db.Database.EnsureCreated();
        Tenant.Id = TenantId;
        Http.ActorId = OwnerId;

        Branches.Add(TenantId, BranchId);
        Branches.Add(TenantId, OtherBranchId);
        foreach (var user in new[] { OwnerId, CashierId, WaiterId, KitchenId, BranchCashierId })
            Members.Add(TenantId, user, isOwner: user == OwnerId);
        Access.GrantTenant(TenantId, OwnerId,
            "orders.view", "kitchen.view", "payments.confirm", "subscription.view");
        Access.GrantTenant(TenantId, CashierId, "orders.view", "payments.confirm");
        Access.GrantTenant(TenantId, WaiterId, "orders.view", "payments.confirm");
        Access.GrantTenant(TenantId, KitchenId, "kitchen.view");
        Access.GrantBranch(BranchId, BranchCashierId, "orders.view", "payments.confirm");
        Access.GrantPlatform(PlatformUserId, "platform.subscriptions.manage");
    }

    public NotificationsService Service() => new(
        Db, Tenant, Http, Time, Options,
        new RecipientResolver(Access, Members, Branches, TenantStatus),
        new PushEligibility(Db, Options, Flags, Entitlements),
        Sender, Sources, TenantStatus,
        jitter: () => TimeSpan.Zero);

    /// <summary>Move the harness tenant to a status, keeping every
    /// fake's modelling of the real legs in step.</summary>
    public void SetTenantStatus(string status)
    {
        TenantStatus.Status = status;
        Members.TenantStatuses[TenantId] = status;
        if (status == "Suspended") Access.SuspendedTenants.Add(TenantId);
        else Access.SuspendedTenants.Remove(TenantId);
    }

    /// <summary>Register a device as the given user in the harness
    /// tenant (or platform plane when platform=true).</summary>
    public async Task<Guid> RegisterAsync(Guid userId, string identifier, bool platform = false)
    {
        Http.ActorId = userId;
        var service = Service();
        var result = platform
            ? await service.RegisterPlatformDeviceAsync(new RegisterDeviceRequest(identifier, "fid", "desktop"))
            : await service.RegisterDeviceAsync(new RegisterDeviceRequest(identifier, "fid", "android-chrome"));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return result.Value!.DeviceId;
    }

    public void Dispose()
    {
        Db.Dispose();
        _connection.Dispose();
    }
}
