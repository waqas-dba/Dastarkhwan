using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Authorization;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// reports.advanced (owner 2026-12-20): the detailed report
/// routes (five unpaged + three paged reports &amp; customers
/// reads) require the entitlement, fail closed; the basic
/// summary, hourly income, today live summary and orders export
/// are never gated (source pin below).
/// </summary>
public sealed class AdvancedReportsEntitlementGateTests
{
    private sealed class FakeTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id; Id = tenantId;
            return new Restore(this, previous);
        }
        private sealed class Restore(FakeTenant tenant, Guid? previous) : IDisposable
        {
            public void Dispose() => tenant.Id = previous;
        }
    }

    private sealed class FakeReader : ISubscriptionEntitlementReader
    {
        public bool Granted { get; set; }
        public bool Throw { get; set; }
        public string? LastKey { get; private set; }
        /// <summary>Explicit DTO shape override for the strict
        /// Boolean-true matrix; null = derive from Granted.</summary>
        public EffectiveEntitlementDto? Dto { get; set; }

        public Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        {
            LastKey = featureKey;
            if (Throw) throw new InvalidOperationException("reader down");
            return Task.FromResult(Granted);
        }

        public Task<EffectiveEntitlementDto> GetEntitlementAsync(
            Guid tenantId, string featureKey, CancellationToken ct = default)
        {
            LastKey = featureKey;
            if (Throw) throw new InvalidOperationException("reader down");
            return Task.FromResult(Dto ?? new EffectiveEntitlementDto(featureKey,
                EntitlementType.Boolean, Configured: Granted, Unlimited: false,
                BooleanValue: Granted, NumericValue: null));
        }
        public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
            => Task.FromResult<decimal?>(null);
        public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
            => Task.FromResult(Granted);
        public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<SubscriptionStatus?>(null);
    }

    [Fact]
    public async Task Granted_entitlement_passes_and_reads_the_reports_key()
    {
        var reader = new FakeReader { Granted = true };
        var tenant = new FakeTenant { Id = Guid.NewGuid() };
        Assert.True(await AdvancedReportsEntitlementGate.IsEntitledAsync(tenant, reader));
        Assert.Equal("reports.advanced", reader.LastKey);
    }

    [Fact]
    public async Task Every_non_granting_shape_fails_closed()
    {
        var tenant = new FakeTenant { Id = Guid.NewGuid() };
        Assert.False(await AdvancedReportsEntitlementGate.IsEntitledAsync(
            tenant, new FakeReader { Granted = false }));
        Assert.False(await AdvancedReportsEntitlementGate.IsEntitledAsync(
            tenant, new FakeReader { Granted = true, Throw = true }));
        Assert.False(await AdvancedReportsEntitlementGate.IsEntitledAsync(
            tenant, entitlements: null));
        Assert.False(await AdvancedReportsEntitlementGate.IsEntitledAsync(
            new FakeTenant(), new FakeReader { Granted = true }));
        Assert.False(await AdvancedReportsEntitlementGate.IsEntitledAsync(
            tenant: null, new FakeReader { Granted = true }));
    }

    [Fact]
    public async Task Only_configured_boolean_true_grants_like_the_deals_gate()
    {
        // The reader's HasFeatureAsync grants a mis-typed Numeric
        // entitlement (unlimited or > 0); the reports gate must not.
        var tenant = new FakeTenant { Id = Guid.NewGuid() };
        EffectiveEntitlementDto Shape(EntitlementType type, bool configured,
            bool unlimited, bool? boolean, decimal? numeric)
            => new("reports.advanced", type, configured, unlimited, boolean, numeric);
        foreach (var dto in new[]
                 {
                     Shape(EntitlementType.Numeric, true, unlimited: true, null, null),
                     Shape(EntitlementType.Numeric, true, false, null, 5m),
                     Shape(EntitlementType.Boolean, true, false, null, null),
                     Shape(EntitlementType.Boolean, false, false, true, null),
                     Shape(EntitlementType.Boolean, true, false, false, null),
                 })
        {
            Assert.False(await AdvancedReportsEntitlementGate.IsEntitledAsync(
                tenant, new FakeReader { Dto = dto }), dto.ToString());
        }
        Assert.True(await AdvancedReportsEntitlementGate.IsEntitledAsync(
            tenant, new FakeReader
            {
                Dto = Shape(EntitlementType.Boolean, true, false, true, null),
            }));
    }

    [Fact]
    public void Only_the_detailed_reports_carry_the_gate()
    {
        // Source pin: summary + hourly-income + today-live-summary
        // (basic Today reporting, owner 2027-01-01 Basic-visible
        // like the summary it reconciles with) and export.csv (own
        // data) must never gain the reports.advanced leg; each
        // detailed report route must carry it exactly once — the
        // five unpaged reads plus the three paged reports &
        // customers reads (2026-12-31), eight in total. A route's
        // block is its own MapGet statement (up to the terminating
        // ';'), not everything up to the next route — the next
        // route's explanatory comment must not leak into this
        // route's pin.
        var path = Path.Combine(FindSolutionDirectory(),
            "Dastarkhwan.Integration", "Endpoints", "OrdersEndpointExtensions.cs");
        var source = File.ReadAllText(path);
        Assert.Equal(8, source.Split(".RequireAdvancedReportsEntitlement()").Length - 1);
        foreach (var route in new[]
                 {
                     "/reports/daily", "/reports/branches", "/reports/payment-methods",
                     "/reports/top-products", "/reports/staff-activity",
                     "/reports/top-products-page", "/reports/branches-page",
                     "/reports/staff-activity-page",
                 })
        {
            var start = source.IndexOf($"group.MapGet(\"{route}\"", StringComparison.Ordinal);
            Assert.True(start >= 0, route);
            var end = source.IndexOf(";\n", start, StringComparison.Ordinal);
            var block = source[start..(end < 0 ? source.Length : end)];
            Assert.Contains(".RequireAdvancedReportsEntitlement()", block);
        }
        foreach (var route in new[]
                 { "/summary", "/hourly-income", "/today-live-summary", "/export.csv" })
        {
            var start = source.IndexOf($"group.MapGet(\"{route}\"", StringComparison.Ordinal);
            Assert.True(start >= 0, route);
            var end = source.IndexOf(";\n", start, StringComparison.Ordinal);
            var block = source[start..(end < 0 ? source.Length : end)];
            Assert.DoesNotContain("RequireAdvancedReportsEntitlement", block);
        }
    }

    private static string FindSolutionDirectory()
    {
        // Same discovery contract as the architecture suite:
        // COREKIT_SOLUTION_DIR override, then upward from the test
        // output and the working directory (console runners
        // shadow-copy the assembly, so BaseDirectory alone is not
        // enough).
        var envOverride = Environment.GetEnvironmentVariable("COREKIT_SOLUTION_DIR");
        if (!string.IsNullOrEmpty(envOverride)
            && File.Exists(Path.Combine(envOverride, "Dastarkhwan.slnx")))
            return envOverride;
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var found = WalkUp(start);
            if (found is not null) return found;
        }
        throw new DirectoryNotFoundException("Dastarkhwan.slnx not found above the test output.");
    }

    private static string? WalkUp(string start)
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Dastarkhwan.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
