using CoreKit.Access.Tests.Support;

namespace CoreKit.Access.Tests;

/// <summary>Audit remediation 2026-12-12: A-09 stale system-role revoke
/// never strips the sole Owner; A-10 sole-owner counting ignores
/// membership generation.</summary>
public sealed class AuditRemediationAccessTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Revoking_one_of_two_owners_at_different_generations_succeeds()
    {
        var ownerRole = _env.AddRole("Owner", new[] { "sales.create" });
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _env.Assign(first, ownerRole, membershipGeneration: 1);
        _env.Assign(second, ownerRole, membershipGeneration: 7);
        _env.Membership.Set(_env.Scope, first, isOwner: true, membershipGeneration: 1);
        _env.Membership.Set(_env.Scope, second, isOwner: true, membershipGeneration: 7);

        // A-10: the second owner (generation 7) counts even though the
        // target is generation 1 — no false sole-owner refusal.
        await _env.CreateMaintenance().SetSystemRoleAsync(_env.Scope, first, "Owner", shouldHaveRole: false);

        var remaining = _env.Read(db => db.Assignments.ToList());
        Assert.Equal(second, Assert.Single(remaining).UserId);
    }

    [Fact]
    public async Task Revoking_the_sole_owner_is_refused_silently()
    {
        var ownerRole = _env.AddRole("Owner", new[] { "sales.create" });
        var sole = Guid.NewGuid();
        _env.Assign(sole, ownerRole, membershipGeneration: 3);
        _env.Membership.Set(_env.Scope, sole, isOwner: true, membershipGeneration: 3);
        // A stale assignment from a removed owner must not count.
        _env.Assign(Guid.NewGuid(), ownerRole, membershipGeneration: 1);

        // A-09: a stale/replayed sync event must not leave the scope
        // ownerless; refusal is silent (no outbox retry loop).
        await _env.CreateMaintenance().SetSystemRoleAsync(_env.Scope, sole, "Owner", shouldHaveRole: false);

        var remaining = _env.Read(db => db.Assignments.ToList());
        Assert.Contains(remaining, a => a.UserId == sole);
    }
}
