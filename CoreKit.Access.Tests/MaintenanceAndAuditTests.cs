using CoreKit.Access.Contracts;
using CoreKit.Access.Tests.Support;
namespace CoreKit.Access.Tests;

public sealed class AccessMaintenanceTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private AccessMaintenance Svc => _env.CreateMaintenance();

    [Fact]
    public async Task RemoveUser_DropsTheirRoles_AndNobodyElses()
    {
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var leaver = _env.AddMember(roles: new[] { cashier });
        var stayer = _env.AddMember(roles: new[] { cashier });
        Assert.True((await _env.Access.GetAccessAsync(leaver, _env.Scope)).Has("sales.create"));

        await Svc.RemoveUserAsync(_env.Scope, leaver);

        Assert.Equal(stayer, Assert.Single(_env.Read(db => db.Assignments.ToList())).UserId);
        Assert.Contains(_env.Read(db => db.AuditEntries.ToList()), a => a.Action == AccessAuditActions.UserRemoved);
        Assert.False((await _env.Access.GetAccessAsync(leaver, _env.Scope)).Has("sales.create"));
    }

    [Fact]
    public async Task RemoveUser_TouchesOnlyThatScope()
    {
        var other = AccessScope.ForTenant(Guid.NewGuid());
        var user = Guid.NewGuid();
        var here = _env.AddRole("Here");
        var there = _env.AddRole("There", scope: other);
        _env.Assign(user, here);
        _env.Assign(user, there);

        await Svc.RemoveUserAsync(_env.Scope, user);

        Assert.Equal(there.Id, Assert.Single(_env.Read(db => db.Assignments.ToList())).RoleId);
    }

    [Fact]
    public async Task RemoveUser_IgnoresEmptyInput()
    {
        await Svc.RemoveUserAsync(_env.Scope, Guid.Empty);
        await Svc.RemoveUserAsync(new AccessScope("", Guid.NewGuid()), Guid.NewGuid());

        Assert.Empty(_env.Read(db => db.AuditEntries.ToList()));
    }

    [Fact]
    public async Task RemoveScope_DeletesEverythingOfThatScope_AndKeepsTheHistory()
    {
        var other = AccessScope.ForTenant(Guid.NewGuid());
        var mine = _env.AddRole("Mine", new[] { "sales.create" });
        var theirs = _env.AddRole("Theirs", new[] { "sales.create" }, other);
        _env.AddMember(roles: new[] { mine });
        _env.Assign(Guid.NewGuid(), theirs);
        _env.Seed(db => db.AuditEntries.Add(new AccessAuditEntry
        {
            Id = Guid.NewGuid(),
            ScopeType = _env.Scope.Type,
            ScopeId = _env.Scope.Id,
            Action = "earlier",
            ActorType = AccessAuditEntry.ActorTypeUnknown,
            OccurredAt = _env.UtcNow
        }));

        await Svc.RemoveScopeAsync(_env.Scope);

        Assert.Equal(theirs.Id, Assert.Single(_env.Read(db => db.Roles.ToList())).Id);
        Assert.Equal(1, _env.Read(db => db.RolePermissions.Count()));
        Assert.Equal(theirs.Id, Assert.Single(_env.Read(db => db.Assignments.ToList())).RoleId);

        var actions = _env.Read(db => db.AuditEntries.Where(a => a.ScopeId == _env.Scope.Id).Select(a => a.Action).ToList());
        Assert.Contains("earlier", actions);
        Assert.Contains(AccessAuditActions.ScopeRemoved, actions);
    }

    [Fact]
    public async Task RemoveScope_ForgetsRememberedPermissions()
    {
        var role = _env.AddRole("Cashier", new[] { "sales.create" });
        var user = _env.AddMember(roles: new[] { role });
        Assert.True((await _env.Access.GetAccessAsync(user, _env.Scope)).Has("sales.create"));

        await Svc.RemoveScopeAsync(_env.Scope);

        Assert.False((await _env.Access.GetAccessAsync(user, _env.Scope)).Has("sales.create"));
    }

    [Fact]
    public async Task Provision_CopiesTheTemplates_WithTheirPermissions()
    {
        await Svc.ProvisionScopeAsync(_env.Scope);

        var roles = _env.Read(db => db.Roles.AsNoTracking().Include(r => r.Permissions).OrderBy(r => r.Name).ToList());

        Assert.Equal(new[] { "Cashier", "Manager" }, roles.Select(r => r.Name));
        Assert.Equal(new[] { "products.view", "sales.create" }, roles[0].Permissions.Select(p => p.Permission).Order());
        Assert.Equal(7, roles[1].Permissions.Count);
        Assert.All(roles, r => Assert.Equal(_env.Scope.Id, r.ScopeId));
        Assert.Contains(_env.Read(db => db.AuditEntries.ToList()), a => a.Action == AccessAuditActions.ScopeProvisioned);
    }

    [Fact]
    public async Task Provision_RunsOnlyOnce_AndNeverOverwritesExistingRoles()
    {
        await Svc.ProvisionScopeAsync(_env.Scope);
        await Svc.ProvisionScopeAsync(_env.Scope);

        Assert.Equal(2, _env.Read(db => db.Roles.Count()));

        using var env = new TestEnv(new AccessOptions { AddMissingTemplateRolesToExistingScopes = false });
        env.AddRole("My own role");
        await env.CreateMaintenance().ProvisionScopeAsync(env.Scope);

        Assert.Equal("My own role", Assert.Single(env.Read(db => db.Roles.ToList())).Name);
    }

    [Fact]
    public async Task Provision_NeedsTemplatesAndAValidScope()
    {
        using var env = new TestEnv(catalog: b => b.Add("sales.create", "x"));

        await env.CreateMaintenance().ProvisionScopeAsync(env.Scope);
        await Svc.ProvisionScopeAsync(new AccessScope("", Guid.NewGuid()));

        Assert.Empty(env.Read(db => db.Roles.ToList()));
        Assert.Empty(_env.Read(db => db.Roles.ToList()));
    }

    [Fact]
    public async Task RemoveUser_FailedSave_ThrowsAndLeavesAssignmentPersisted()
    {
        var failing = new FailingUnitOfWork(SaveOutcome.ConstraintViolation);
        using var env = new TestEnv(unitOfWork: failing);
        var cashier = env.AddRole("Cashier", new[] { "sales.create" });
        var user = env.AddMember(roles: new[] { cashier });

        var svc = env.CreateMaintenance();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RemoveUserAsync(env.Scope, user));
        Assert.Contains("user removal", ex.Message);
        Assert.Contains("ConstraintViolation", ex.Message);

        var remaining = env.Read(db => db.Assignments.ToList());
        Assert.Single(remaining);
        Assert.Equal(user, remaining[0].UserId);

        var auditActions = env.Read(db => db.AuditEntries.ToList()).Select(a => a.Action).ToList();
        Assert.DoesNotContain(AccessAuditActions.UserRemoved, auditActions);
    }

    [Fact]
    public async Task RemoveUser_FailedSave_DoesNotInvalidateCache()
    {
        var failing = new FailingUnitOfWork(SaveOutcome.ConcurrencyConflict);
        using var env = new TestEnv(unitOfWork: failing);
        var cashier = env.AddRole("Cashier", new[] { "sales.create" });
        var user = env.AddMember(roles: new[] { cashier });

        var cached = new EffectiveAccess(
            true, false, new HashSet<string>(StringComparer.Ordinal) { "sales.create" }, new[] { "Cashier" });
        env.Cache.Set(env.Scope, user, cached);
        Assert.True(env.Cache.TryGet(env.Scope, user, out var before));
        Assert.True(before.Has("sales.create"));

        var svc = env.CreateMaintenance();
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RemoveUserAsync(env.Scope, user));

        Assert.True(env.Cache.TryGet(env.Scope, user, out var after));
        Assert.True(after.Has("sales.create"));
    }

    [Fact]
    public async Task RemoveScope_FailedSave_ThrowsAndLeavesEverythingPersisted()
    {
        var failing = new FailingUnitOfWork(SaveOutcome.ConcurrencyConflict);
        using var env = new TestEnv(unitOfWork: failing);
        var mine = env.AddRole("Mine", new[] { "sales.create" });
        env.AddMember(roles: new[] { mine });
        env.Seed(db => db.AuditEntries.Add(new AccessAuditEntry
        {
            Id = Guid.NewGuid(),
            ScopeType = env.Scope.Type,
            ScopeId = env.Scope.Id,
            Action = "earlier",
            ActorType = AccessAuditEntry.ActorTypeUnknown,
            OccurredAt = env.UtcNow
        }));

        var svc = env.CreateMaintenance();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RemoveScopeAsync(env.Scope));
        Assert.Contains("scope removal", ex.Message);
        Assert.Contains("ConcurrencyConflict", ex.Message);

        Assert.Single(env.Read(db => db.Roles.ToList()));
        Assert.Single(env.Read(db => db.RolePermissions.ToList()));
        Assert.Single(env.Read(db => db.Assignments.ToList()));

        var actions = env.Read(db => db.AuditEntries.Where(a => a.ScopeId == env.Scope.Id).Select(a => a.Action).ToList());
        Assert.Contains("earlier", actions);
        Assert.DoesNotContain(AccessAuditActions.ScopeRemoved, actions);
    }

    [Fact]
    public async Task Provision_FailedSave_ThrowsAndLeavesNothingPersisted()
    {
        var failing = new FailingUnitOfWork(SaveOutcome.ConstraintViolation);
        using var env = new TestEnv(unitOfWork: failing);

        var svc = env.CreateMaintenance();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ProvisionScopeAsync(env.Scope));
        Assert.Contains("scope provisioning", ex.Message);
        Assert.Contains("constraint violation", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(env.Read(db => db.Roles.ToList()));
        var auditActions = env.Read(db => db.AuditEntries.ToList()).Select(a => a.Action).ToList();
        Assert.DoesNotContain(AccessAuditActions.ScopeProvisioned, auditActions);
    }

    [Fact]
    public async Task ProvisionMissingScopes_ProvisionsMissingScopes_AndBackfillsMissingTemplates()
    {
        var fullyProvisioned = _env.Scope;
        var partialScope = AccessScope.ForTenant(Guid.NewGuid());
        var emptyScope = AccessScope.ForTenant(Guid.NewGuid());

        await Svc.ProvisionScopeAsync(fullyProvisioned);
        _env.AddRole("Cashier", new[] { "products.view", "sales.create" }, partialScope);

        await Svc.ProvisionMissingScopesAsync(new[] { fullyProvisioned, partialScope, emptyScope, emptyScope });

        Assert.Equal(2, _env.Read(db => db.Roles.Count(r => r.ScopeId == fullyProvisioned.Id)));
        Assert.Equal(2, _env.Read(db => db.Roles.Count(r => r.ScopeId == partialScope.Id)));
        Assert.Equal(2, _env.Read(db => db.Roles.Count(r => r.ScopeId == emptyScope.Id)));
    }
}

/// <summary>Test double that reports a non-successful save outcome, so maintenance tests can force a failed save without touching the database.</summary>
internal sealed class FailingUnitOfWork : IAccessUnitOfWork
{
    private readonly SaveOutcome _outcome;

    public FailingUnitOfWork(SaveOutcome outcome) => _outcome = outcome;

    public Task<SaveOutcome> SaveAsync(CancellationToken ct = default) => Task.FromResult(_outcome);

    public Task<SaveOutcome> SaveWithAdvisoryLockAsync(
        string lockKey, Func<CancellationToken, Task> work, CancellationToken ct = default)
        => Task.FromResult(_outcome);

    public Task<DateTime?> LatestInvalidationSinceAsync(
        string scopeType, Guid scopeId, Guid? userId, DateTime sinceUtc, CancellationToken ct = default)
        => Task.FromResult<DateTime?>(null);

    public void StageCacheInvalidation(string scopeType, Guid scopeId, Guid? userId)
    {
    }
}


