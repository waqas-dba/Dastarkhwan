using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Services;
using Microsoft.Extensions.Options;

namespace CoreKit.Tenant.Tests;

/// <summary>Audit remediation 2026-12-12 B-16: tenant settings/profile
/// writes re-check authority fresh — a cached-only grant (revoked since
/// the cache filled) must not authorize the write.</summary>
public sealed class AuditRemediationTenantTests : IDisposable
{
    private readonly TestEnv _env = new();
    private readonly TenantEntity _tenant;

    public AuditRemediationTenantTests()
    {
        _tenant = _env.AddTenant("Acme", "acme");
        _env.CurrentTenant.Set(_tenant.Id);
    }

    public void Dispose() => _env.Dispose();

    private sealed class CachedOnlyChecker : ITenantPermissionChecker
    {
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(true); // stale cache says yes
        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(false); // fresh truth: revoked
    }

    [Fact]
    public async Task Settings_write_with_cached_only_permission_is_forbidden()
    {
        var svc = new TenantSettingsService(
            _env.Tenants, _env.Settings, _env.Audit, _env.UnitOfWork,
            _env.Publisher, _env.Guard, new CachedOnlyChecker(),
            Options.Create(_env.Config), _env.Time);

        var set = await svc.SetManyAsync(_tenant.Id, new SetTenantSettingsRequest
        {
            Values = new Dictionary<string, string> { ["general.timezone"] = "Asia/Karachi" }
        });
        Assert.True(set.IsFailure);
        Assert.Equal(TenantErrorKind.Forbidden, set.Error!.Kind);

        var remove = await svc.RemoveAsync(_tenant.Id, "general.timezone");
        Assert.True(remove.IsFailure);
        Assert.Equal(TenantErrorKind.Forbidden, remove.Error!.Kind);
        Assert.Empty(_env.Read(db => db.Settings.ToList()));
    }
}
