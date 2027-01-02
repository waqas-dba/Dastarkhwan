using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using Microsoft.AspNetCore.Http;
using CoreKit.Store.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// D-126 (B-14/B-15): the branch session-lifetime setting (dedicated
/// operation, Store settings pattern) and the failed-QR attempt counter
/// incremented in the resolver's failure path — failures still collapse
/// to the identical null, and the count is staff-visible on the table
/// read. Harness mirrors StoreQrServiceTests.
/// </summary>
public sealed class StoreSessionSettingsAndQrAttemptsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;

    public StoreSessionSettingsAndQrAttemptsTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;
    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service() => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus,
        // Stable QR (2027-01-02): test-only derivation key.
        tableQrOptions: Options.Create(new TableQrOptions
        {
            DerivationKey = "test-only-table-qr-derivation-key-0123456789"
        }));

    private ITableContextResolver Resolver(ILogger<StoreResolver>? logger = null)
        => new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements), logger: logger);

    /// <summary>S-03 audit capture: formatted log lines only.</summary>
    private sealed class CapturingLogger : ILogger<StoreResolver>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    private async Task<(Guid TenantId, StoreBranchDto Branch)> SetupTradingAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        Assert.True((await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, null, null, null, null, "PKR", "en-PK", true,
            StoreBusinessType.Restaurant))).IsSuccess);
        await CompletenessSeed.OpenShopAsync(Service(), _entitlements, branch.Value!.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        // OB-07: dine-in on an open branch needs an active table first.
        Assert.True((await Service().CreateTableAsync(branch.Value.Id,
            new CreateBranchTableRequest("T-0"))).IsSuccess);
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Value.Id,
            new UpdateBranchChannelsRequest(true, false, false))).IsSuccess);
        return (tenantId, branch.Value);
    }

    private async Task<BranchTableDto> CreateTableAsync(Guid branchId)
    {
        var table = await Service().CreateTableAsync(branchId, new CreateBranchTableRequest("T-1"));
        Assert.True(table.IsSuccess, table.Failure?.Message);
        return table.Value!;
    }

    // ------------------------------------------------------------- B-14 setting

    [Fact]
    public async Task SessionSettings_DefaultIs12_UpdateChangesIt_AndReaderSeesIt()
    {
        var (tenantId, branch) = await SetupTradingAsync();
        Assert.Equal(12, branch.TableSessionLifetimeHours);

        var updated = await Service().UpdateBranchSessionSettingsAsync(branch.Id,
            new UpdateBranchSessionSettingsRequest(4));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.Equal(4, updated.Value!.TableSessionLifetimeHours);

        // Orders read the value through the ordering-settings port.
        var settings = await ResolverSettingsAsync(tenantId, branch.Id);
        Assert.NotNull(settings);
        Assert.Equal(4, settings!.TableSessionLifetimeHours);

        // No-change: success, and no second audit row.
        var again = await Service().UpdateBranchSessionSettingsAsync(branch.Id,
            new UpdateBranchSessionSettingsRequest(4));
        Assert.True(again.IsSuccess, again.Failure?.Message);
        var audits = await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.BranchId == branch.Id && x.Operation == "branch.session_settings_updated");
        Assert.Equal(1, audits);
    }

    [Fact]
    public async Task SessionSettings_OutOfRange_IsValidation()
    {
        var (_, branch) = await SetupTradingAsync();
        foreach (var bad in new[] { 0, -1, 721 })
        {
            var result = await Service().UpdateBranchSessionSettingsAsync(branch.Id,
                new UpdateBranchSessionSettingsRequest(bad));
            Assert.False(result.IsSuccess);
            Assert.Equal("store.validation", result.Failure!.Code);
        }
    }

    private Task<BranchOrderingSettingsDto?> ResolverSettingsAsync(Guid tenantId, Guid branchId)
        => ((IBranchOrderingSettingsReader)Resolver()).GetBranchOrderingSettingsAsync(tenantId, branchId);

    // ------------------------------------------------------------- B-15 counter

    [Fact]
    public async Task FailedResolution_AgainstARevokedToken_IncrementsTheCounter_AndStillAnswersNull()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var issued = await Service().IssueTableQrAsync(branch.Id, table.Id);
        Assert.True(issued.IsSuccess, issued.Failure?.Message);
        var raw = issued.Value!.RawToken;
        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));

        Assert.True((await Service().RevokeTableQrAsync(branch.Id, table.Id,
            new RevokeBranchTableQrRequest())).IsSuccess);

        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        var row = await _db.BranchTableQrs.AsNoTracking().SingleAsync(x => x.TableId == table.Id);
        Assert.Equal(2, row.FailedAttemptCount);
        Assert.NotNull(row.LastFailedAttemptAtUtc);

        // Staff-visible on the table read, with the last-try time
        // (MVP-04), and clearable after a staff check — the QR itself
        // is untouched by the reset.
        var tables = await Service().ListTablesAsync(branch.Id);
        Assert.True(tables.IsSuccess, tables.Failure?.Message);
        var listed = Assert.Single(tables.Value!, x => x.Id == table.Id); // setup table T-0 also exists (OB-07)
        Assert.Equal(2, listed.FailedQrAttemptCount);
        Assert.Equal(row.LastFailedAttemptAtUtc, listed.LastFailedQrAttemptAtUtc);

        var reset = await Service().ResetFailedQrAttemptsAsync(branch.Id, table.Id);
        Assert.True(reset.IsSuccess, reset.Failure?.Message);
        Assert.Equal(0, reset.Value!.FailedQrAttemptCount);
        Assert.Null(reset.Value.LastFailedQrAttemptAtUtc);
        var after = await _db.BranchTableQrs.AsNoTracking().SingleAsync(x => x.TableId == table.Id);
        Assert.Equal(0, after.FailedAttemptCount);
        Assert.Null(after.LastFailedAttemptAtUtc);
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters()
            .AnyAsync(x => x.Operation == "table.failed_qr_reset"));
    }

    [Fact]
    public async Task UnknownAndMalformedTokens_CountNowhere_AndSuccessfulResolutionDoesNotCount()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var issued = await Service().IssueTableQrAsync(branch.Id, table.Id);
        var raw = issued.Value!.RawToken;

        Assert.Null(await Resolver().ResolveTableContextAsync("not-a-token"));
        Assert.Null(await Resolver().ResolveTableContextAsync(new string('A', 43)));
        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));

        var row = await _db.BranchTableQrs.AsNoTracking().SingleAsync(x => x.TableId == table.Id);
        Assert.Equal(0, row.FailedAttemptCount);
        var tables = await Service().ListTablesAsync(branch.Id);
        Assert.Equal(0, Assert.Single(tables.Value!, x => x.Id == table.Id).FailedQrAttemptCount);
    }

    [Fact]
    public async Task FailedResolutions_AreAuditedByReason_NeverWithTheRawToken()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var issued = await Service().IssueTableQrAsync(branch.Id, table.Id);
        Assert.True(issued.IsSuccess, issued.Failure?.Message);
        var raw = issued.Value!.RawToken;
        var logger = new CapturingLogger();
        var resolver = Resolver(logger);

        // Malformed + unknown: audited by category, counted nowhere.
        Assert.Null(await resolver.ResolveTableContextAsync("not-a-token"));
        Assert.Null(await resolver.ResolveTableContextAsync(new string('A', 43)));
        // Revoked known token: audited AND counted on the row.
        Assert.True((await Service().RevokeTableQrAsync(branch.Id, table.Id,
            new RevokeBranchTableQrRequest())).IsSuccess);
        Assert.Null(await resolver.ResolveTableContextAsync(raw));
        // A live code resolving cleanly logs no failure.
        var reissued = await Service().IssueTableQrAsync(branch.Id, table.Id);
        Assert.True(reissued.IsSuccess, reissued.Failure?.Message);
        Assert.NotNull(await resolver.ResolveTableContextAsync(reissued.Value!.RawToken));

        Assert.Equal(3, logger.Lines.Count);
        Assert.Contains(logger.Lines, l => l.Contains("malformed", StringComparison.Ordinal));
        Assert.Contains(logger.Lines, l => l.Contains("unknown", StringComparison.Ordinal));
        Assert.Contains(logger.Lines, l => l.Contains("revoked_or_rotated", StringComparison.Ordinal));
        // The raw token (and the live successor) never reach a log line.
        Assert.All(logger.Lines, l =>
        {
            Assert.DoesNotContain(raw, l, StringComparison.Ordinal);
            Assert.DoesNotContain(reissued.Value.RawToken, l, StringComparison.Ordinal);
        });
    }
}
