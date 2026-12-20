using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// Branch print settings (printer module MVP, 2026-12-19): the
/// dedicated operation pair for the branch print policy — all-ON
/// defaults preserving pre-printer behaviour, the any-of
/// store.view | orders.view | kitchen.view branch-guarded read (so
/// cashier/kitchen print actions honour the flags), the
/// store.manage | branches.manage own-branch write, the ≤120 footer
/// rule, the no-change shortcut, one audit row per actual change,
/// profile-replace never touching the policy, and the staff-receipt
/// identity resolver's formatted address. Same harness shape as
/// StorePaymentMethodsTests (TestDb, D-062).
/// </summary>
public sealed class StorePrintSettingsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 19, 18, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;

    public StorePrintSettingsTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;

    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service(IStorePermissionChecker? checker = null,
        IBranchAccessGuard? branchGuard = null) => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus,
        branchGuard: branchGuard);

    private async Task<(Guid TenantId, StoreBranchDto Branch)> SetupAsync()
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
        return (tenantId, branch.Value!);
    }

    private async Task<int> AuditCountAsync(Guid branchId)
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.BranchId == branchId && x.Operation == "branch.print_settings_updated");

    /// <summary>Branch-access double: tenant-wide permissions plus
    /// per-branch grants, composing exactly like the real guard
    /// (tenant grant OR that exact branch).</summary>
    private sealed class FakeBranchAccessGuard : IBranchAccessGuard
    {
        public HashSet<string> TenantPermissions { get; } = new(StringComparer.Ordinal);
        public HashSet<(Guid BranchId, string Permission)> BranchGrants { get; } = new();

        public Task<bool> HasPermissionForBranchAsync(
            Guid branchId, string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(TenantPermissions.Contains(permission)
                               || BranchGrants.Contains((branchId, permission)));

        public Task<bool> HasTenantPermissionAsync(
            string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(TenantPermissions.Contains(permission));

        public Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(
            string permission, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>?>(TenantPermissions.Contains(permission)
                ? null
                : BranchGrants.Where(g => g.Permission == permission)
                    .Select(g => g.BranchId).Distinct().ToArray());
    }

    [Fact]
    public async Task An_existing_branch_reads_the_all_on_defaults()
    {
        var (_, branch) = await SetupAsync();

        // On the branch DTO and through the dedicated read alike.
        Assert.True(branch.ReceiptPrintingEnabled);
        Assert.True(branch.KitchenPrintingEnabled);
        Assert.True(branch.ShowLogoOnReceipt);
        Assert.Null(branch.ReceiptFooterText);

        var settings = await Service().GetBranchPrintSettingsAsync(branch.Id);
        Assert.True(settings.IsSuccess, settings.Failure?.Message);
        Assert.Equal(branch.Id, settings.Value!.BranchId);
        Assert.True(settings.Value.ReceiptPrintingEnabled);
        Assert.True(settings.Value.KitchenPrintingEnabled);
        Assert.True(settings.Value.ShowLogoOnReceipt);
        Assert.Null(settings.Value.ReceiptFooterText);
    }

    [Fact]
    public async Task Updating_the_policy_persists_trims_the_footer_and_audits_once()
    {
        var (_, branch) = await SetupAsync();

        var result = await Service().UpdateBranchPrintSettingsAsync(branch.Id,
            new UpdateBranchPrintSettingsRequest(
                ReceiptPrintingEnabled: true, KitchenPrintingEnabled: false,
                ShowLogoOnReceipt: false, ReceiptFooterText: "  Visit again soon!  "));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.True(result.Value!.ReceiptPrintingEnabled);
        Assert.False(result.Value.KitchenPrintingEnabled);
        Assert.False(result.Value.ShowLogoOnReceipt);
        Assert.Equal("Visit again soon!", result.Value.ReceiptFooterText);

        var reread = await Service().GetBranchAsync(branch.Id);
        Assert.True(reread.IsSuccess, reread.Failure?.Message);
        Assert.False(reread.Value!.KitchenPrintingEnabled); // persisted, not just echoed
        Assert.Equal("Visit again soon!", reread.Value.ReceiptFooterText);
        Assert.Equal(1, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task A_no_change_request_succeeds_without_a_save_or_audit_row()
    {
        var (_, branch) = await SetupAsync();
        var request = new UpdateBranchPrintSettingsRequest(true, false, true, "Thank you!");
        Assert.True((await Service().UpdateBranchPrintSettingsAsync(branch.Id, request)).IsSuccess);

        var again = await Service().UpdateBranchPrintSettingsAsync(branch.Id, request);

        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.Equal(1, await AuditCountAsync(branch.Id)); // still exactly one
    }

    [Fact]
    public async Task A_blank_footer_clears_back_to_the_built_in_line()
    {
        var (_, branch) = await SetupAsync();
        Assert.True((await Service().UpdateBranchPrintSettingsAsync(branch.Id,
            new UpdateBranchPrintSettingsRequest(true, true, true, "Custom footer"))).IsSuccess);

        var cleared = await Service().UpdateBranchPrintSettingsAsync(branch.Id,
            new UpdateBranchPrintSettingsRequest(true, true, true, "   "));

        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.Null(cleared.Value!.ReceiptFooterText);
    }

    [Fact]
    public async Task A_footer_over_120_characters_is_refused_and_120_is_accepted()
    {
        var (_, branch) = await SetupAsync();

        var tooLong = await Service().UpdateBranchPrintSettingsAsync(branch.Id,
            new UpdateBranchPrintSettingsRequest(true, true, true, new string('x', 121)));
        Assert.False(tooLong.IsSuccess);
        Assert.Equal("store.validation", tooLong.Failure!.Code);
        Assert.Equal(400, tooLong.Failure.HttpStatus);

        var exact = await Service().UpdateBranchPrintSettingsAsync(branch.Id,
            new UpdateBranchPrintSettingsRequest(true, true, true, new string('x', 120)));
        Assert.True(exact.IsSuccess, exact.Failure?.Message);
        Assert.Equal(120, exact.Value!.ReceiptFooterText!.Length);
    }

    [Theory]
    [InlineData("store.view")]
    [InlineData("orders.view")]
    [InlineData("kitchen.view")]
    public async Task The_read_admits_any_of_the_three_view_permissions(string permission)
    {
        var (_, branch) = await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false, permission);

        var settings = await Service(checker).GetBranchPrintSettingsAsync(branch.Id);

        Assert.True(settings.IsSuccess, settings.Failure?.Message);
    }

    [Fact]
    public async Task The_read_refuses_a_caller_with_none_of_the_three_permissions()
    {
        var (_, branch) = await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false, "catalog.view");

        var settings = await Service(checker).GetBranchPrintSettingsAsync(branch.Id);

        Assert.False(settings.IsSuccess);
        Assert.Equal(403, settings.Failure!.HttpStatus);
    }

    [Fact]
    public async Task The_read_is_branch_guarded_another_branchs_grant_refuses()
    {
        var (_, branch) = await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false);
        var guard = new FakeBranchAccessGuard();
        guard.BranchGrants.Add((Guid.NewGuid(), "orders.view")); // some OTHER branch

        var refused = await Service(checker, guard).GetBranchPrintSettingsAsync(branch.Id);
        Assert.False(refused.IsSuccess);
        Assert.Equal(403, refused.Failure!.HttpStatus);

        guard.BranchGrants.Add((branch.Id, "kitchen.view")); // THIS branch
        var allowed = await Service(checker, guard).GetBranchPrintSettingsAsync(branch.Id);
        Assert.True(allowed.IsSuccess, allowed.Failure?.Message);
    }

    [Fact]
    public async Task A_branch_manager_writes_only_their_own_branch()
    {
        var (_, branch) = await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false, "branches.manage");
        var guard = new FakeBranchAccessGuard();
        guard.BranchGrants.Add((Guid.NewGuid(), "branches.manage")); // some OTHER branch
        var request = new UpdateBranchPrintSettingsRequest(false, true, true);

        var refused = await Service(checker, guard)
            .UpdateBranchPrintSettingsAsync(branch.Id, request);
        Assert.False(refused.IsSuccess);
        Assert.Equal(403, refused.Failure!.HttpStatus);

        guard.BranchGrants.Add((branch.Id, "branches.manage")); // THIS branch
        var allowed = await Service(checker, guard)
            .UpdateBranchPrintSettingsAsync(branch.Id, request);
        Assert.True(allowed.IsSuccess, allowed.Failure?.Message);
        Assert.False(allowed.Value!.ReceiptPrintingEnabled);
    }

    [Fact]
    public async Task The_write_refuses_a_caller_without_a_manage_permission()
    {
        var (_, branch) = await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false, "store.view", "orders.view");

        var result = await Service(checker).UpdateBranchPrintSettingsAsync(branch.Id,
            new UpdateBranchPrintSettingsRequest(false, false, false));

        Assert.False(result.IsSuccess);
        Assert.Equal(403, result.Failure!.HttpStatus);
    }

    [Fact]
    public async Task A_missing_branch_answers_404_on_read_and_write()
    {
        await SetupAsync();
        var missing = Guid.NewGuid();

        var read = await Service().GetBranchPrintSettingsAsync(missing);
        Assert.False(read.IsSuccess);
        Assert.Equal(404, read.Failure!.HttpStatus);

        var write = await Service().UpdateBranchPrintSettingsAsync(missing,
            new UpdateBranchPrintSettingsRequest(true, true, true));
        Assert.False(write.IsSuccess);
        Assert.Equal(404, write.Failure!.HttpStatus);
    }

    [Fact]
    public async Task The_profile_replace_never_touches_the_print_policy()
    {
        var (_, branch) = await SetupAsync();
        Assert.True((await Service().UpdateBranchPrintSettingsAsync(branch.Id,
            new UpdateBranchPrintSettingsRequest(false, false, false, "Footer"))).IsSuccess);

        var renamed = await Service().UpdateBranchAsync(branch.Id,
            new UpdateBranchRequest("Renamed Branch", "03001234567", null, null, null));
        Assert.True(renamed.IsSuccess, renamed.Failure?.Message);

        Assert.False(renamed.Value!.ReceiptPrintingEnabled);
        Assert.False(renamed.Value.KitchenPrintingEnabled);
        Assert.False(renamed.Value.ShowLogoOnReceipt);
        Assert.Equal("Footer", renamed.Value.ReceiptFooterText);
    }

    [Fact]
    public async Task The_receipt_identity_resolver_formats_the_branch_address()
    {
        var (tenantId, branch) = await SetupAsync();
        // Store identity + branch contacts/address through the real
        // operations where they exist; logo/phone are profile fields
        // set on the row directly (no dedicated test operation).
        var storeRow = await _db.Stores.IgnoreQueryFilters().FirstAsync(x => x.TenantId == tenantId);
        storeRow.LogoUrl = "https://example.test/logo.png";
        storeRow.Phone = "02134567890";
        await _db.SaveChangesAsync();
        Assert.True((await Service().UpdateBranchAsync(branch.Id,
            new UpdateBranchRequest("Main Branch", "03009998888", null, null, null))).IsSuccess);
        Assert.True((await Service().UpdateBranchAddressAsync(branch.Id,
            new UpdateBranchAddressRequest(new StoreBranchAddressDto(
                "PK", "Sindh", "Karachi East", "Karachi", "Gulshan-e-Iqbal",
                "Main University Road", "Shop 4", "Near the old bus adda", "75300")))).IsSuccess);

        var resolver = new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));
        var identity = await ((IBranchResolver)resolver)
            .GetBranchReceiptIdentityAsync(tenantId, branch.Id);

        Assert.NotNull(identity);
        Assert.Equal("https://example.test/logo.png", identity!.StoreLogoUrl);
        Assert.Equal("02134567890", identity.StorePhone);
        Assert.Equal("03009998888", identity.BranchPhone);
        Assert.Equal(
            "Shop 4, Main University Road, Gulshan-e-Iqbal, Near the old bus adda, " +
            "Karachi, Karachi East, Sindh, 75300",
            identity.BranchAddress);
        Assert.Equal("Asia/Karachi", identity.BranchTimezone);

        // A foreign tenant answers null, exactly like a missing branch.
        Assert.Null(await ((IBranchResolver)resolver)
            .GetBranchReceiptIdentityAsync(Guid.NewGuid(), branch.Id));
    }
}
