using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// A-02 store/branch QR coverage (PRD §2.2, D-134): the issue/rotate/revoke
/// lifecycle for BOTH scopes on the ST-08 discipline (256-bit CSPRNG token,
/// SHA-256 hash-only storage, rotation invalidates immediately, Close
/// revokes in the same save, Suspend revokes nothing, slug changes leave
/// codes resolving), and store-QR resolution through IStoreQrResolver —
/// where EVERY rejection reason must answer the same null (no validity
/// oracle) and the deliberate non-legs (IsPublic, entitlement, hours) must
/// NOT darken a code. Same harness as StoreQrServiceTests (TestDb, D-062).
/// </summary>
public sealed class StoreStoreQrServiceTests : IDisposable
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

    public StoreStoreQrServiceTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;
    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service(IStorePermissionChecker? checker = null) => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    private IStoreQrResolver Resolver() => new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));

    /// <summary>Store + one Draft branch (nothing trading yet).</summary>
    private async Task<(Guid TenantId, StoreDto Store, StoreBranchDto Branch)> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Lahore Kitchen", $"lahore-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        return (tenantId, store.Value!, branch.Value!);
    }

    /// <summary>Store Active + branch Active (the resolution-visible state).</summary>
    private async Task<(Guid TenantId, StoreDto Store, StoreBranchDto Branch)> SetupTradingAsync()
    {
        var (tenantId, store, branch) = await SetupAsync();
        Assert.True((await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Lahore Kitchen", null, null, null, null, null, null, "PKR", "en-PK", true,
            StoreBusinessType.Restaurant))).IsSuccess);
        await CompletenessSeed.OpenShopAsync(Service(), _entitlements, branch.Id);
        return (tenantId, store, branch);
    }

    private async Task<string> IssueStoreAsync()
    {
        var issued = await Service().IssueStoreQrAsync();
        Assert.True(issued.IsSuccess, issued.Failure?.Message);
        return issued.Value!.RawToken;
    }

    private async Task<string> IssueBranchAsync(Guid branchId)
    {
        var issued = await Service().IssueBranchQrAsync(branchId);
        Assert.True(issued.IsSuccess, issued.Failure?.Message);
        return issued.Value!.RawToken;
    }

    private async Task<int> AuditCountAsync(string operation, string? entityType = null)
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.Operation == operation && (entityType == null || x.EntityType == entityType));

    private static string ExpectedHash(string rawToken)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

    // ------------------------------------------------- store-scope lifecycle

    [Fact]
    public async Task Issuing_a_store_qr_returns_the_raw_token_once_and_stores_only_its_hash()
    {
        var (_, store, _) = await SetupAsync(); // Draft store: pre-printing is legitimate

        var issued = await Service().IssueStoreQrAsync();

        Assert.True(issued.IsSuccess, issued.Failure?.Message);
        var raw = issued.Value!.RawToken;
        Assert.Equal(43, raw.Length);
        var row = await _db.StoreQrs.SingleAsync();
        Assert.Equal(ExpectedHash(raw), row.TokenHash);
        Assert.NotEqual(raw, row.TokenHash);
        Assert.Equal(StoreQrScope.Store, row.Scope);
        Assert.Equal(store.Id, row.StoreId);
        Assert.Null(row.BranchId);
        Assert.Equal(StoreQrStatus.Active, row.Status);
        var metadata = await Service().GetStoreQrAsync();
        Assert.True(metadata.IsSuccess);
        Assert.Equal(row.Id, metadata.Value!.Id);
        Assert.Equal(1, await AuditCountAsync("store.qr_issued"));
    }

    [Fact]
    public async Task Metadata_read_is_null_before_any_issue()
    {
        var (_, _, branch) = await SetupAsync();
        Assert.Null((await Service().GetStoreQrAsync()).Value);
        Assert.Null((await Service().GetBranchQrAsync(branch.Id)).Value);
    }

    [Fact]
    public async Task A_second_store_issue_behaves_as_rotation()
    {
        await SetupAsync();
        var first = await IssueStoreAsync();

        var second = await Service().IssueStoreQrAsync();

        Assert.True(second.IsSuccess, second.Failure?.Message);
        Assert.NotEqual(first, second.Value!.RawToken);
        var rows = await _db.StoreQrs.ToListAsync();
        Assert.Equal(2, rows.Count);
        var old = Assert.Single(rows, x => x.Status == StoreQrStatus.Revoked);
        Assert.Equal("rotated", old.RevocationReason);
        Assert.Equal(ExpectedHash(first), old.TokenHash);
        Assert.Single(rows, x => x.Status == StoreQrStatus.Active);
        Assert.Equal(1, await AuditCountAsync("store.qr_issued"));
        Assert.Equal(1, await AuditCountAsync("store.qr_rotated"));
    }

    [Fact]
    public async Task Revoking_a_store_qr_marks_it_revoked_and_a_second_revoke_is_not_found()
    {
        await SetupAsync();
        await IssueStoreAsync();

        var revoked = await Service().RevokeStoreQrAsync(new RevokeStoreQrRequest("Code photographed and shared"));

        Assert.True(revoked.IsSuccess, revoked.Failure?.Message);
        Assert.Equal(StoreQrStatus.Revoked, revoked.Value!.Status);
        Assert.Equal("revoked", revoked.Value.RevocationReason); // closed server value on the row
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .SingleAsync(x => x.Operation == "store.qr_revoked");
        Assert.Equal("Code photographed and shared", audit.Reason); // free text on the audit row only
        Assert.Null((await Service().GetStoreQrAsync()).Value);
        var again = await Service().RevokeStoreQrAsync(new RevokeStoreQrRequest());
        Assert.Equal("store.not_found", again.Failure!.Code);
        Assert.Equal(404, again.Failure.HttpStatus);
    }

    [Fact]
    public async Task Revoking_with_no_live_code_is_not_found()
    {
        await SetupAsync();
        var result = await Service().RevokeStoreQrAsync(new RevokeStoreQrRequest());
        Assert.Equal("store.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Issue_on_a_closed_store_is_frozen()
    {
        await SetupAsync();
        Assert.True((await Service().CloseAsync(new ChangeStoreStatusRequest())).IsSuccess);

        var result = await Service().IssueStoreQrAsync();

        Assert.Equal("store.invalid_transition", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        Assert.Empty(await _db.StoreQrs.ToListAsync());
    }

    [Fact]
    public async Task Issue_requires_the_fresh_manage_permission()
    {
        await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false, StorePermissionNames.Manage, StorePermissionNames.View);
        checker.FreshAllowed.Remove(StorePermissionNames.Manage);

        var result = await Service(checker).IssueStoreQrAsync();

        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
        Assert.Empty(await _db.StoreQrs.ToListAsync());
    }

    [Fact]
    public async Task Issue_is_blocked_for_a_suspended_tenant()
    {
        var (tenantId, _, _) = await SetupAsync();
        _tenantStatus.NonActive.Add(tenantId);
        var result = await Service().IssueStoreQrAsync();
        Assert.Equal("store.tenant_suspended", result.Failure!.Code);
        Assert.Empty(await _db.StoreQrs.ToListAsync());
    }

    [Fact]
    public async Task A_double_issue_leaves_the_second_token_the_sole_survivor()
    {
        var (_, _, _) = await SetupTradingAsync();
        var first = await IssueStoreAsync();
        var second = await IssueStoreAsync();

        // SQLite-level serialization outcome (the advisory lock is
        // PostgreSQL-only per the ST-08 caveat; the partial unique is the
        // structural backstop here).
        Assert.Null(await Resolver().ResolveStoreQrAsync(first));
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(second));
        Assert.Equal(1, await _db.StoreQrs.CountAsync(x => x.Status == StoreQrStatus.Active));
    }

    [Fact]
    public async Task Raw_insert_of_a_second_active_store_scope_qr_is_rejected_by_the_partial_unique()
    {
        var (_, store, _) = await SetupAsync();
        await IssueStoreAsync();
        _db.StoreQrs.Add(new StoreQr
        {
            Id = Guid.NewGuid(), StoreId = store.Id, BranchId = null, Scope = StoreQrScope.Store,
            TokenHash = new string('e', 64), Status = StoreQrStatus.Active, CreatedAtUtc = _time.Now.UtcDateTime
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Raw_insert_of_a_store_scope_qr_carrying_a_branch_is_rejected_by_the_pairing_check()
    {
        var (_, store, branch) = await SetupAsync();
        _db.StoreQrs.Add(new StoreQr
        {
            Id = Guid.NewGuid(), StoreId = store.Id, BranchId = branch.Id, Scope = StoreQrScope.Store,
            TokenHash = new string('f', 64), Status = StoreQrStatus.Active, CreatedAtUtc = _time.Now.UtcDateTime
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();
    }

    // ------------------------------------------------ branch-scope lifecycle

    [Fact]
    public async Task Issuing_a_branch_qr_denormalizes_the_store_and_audits_as_a_branch_child()
    {
        var (_, store, branch) = await SetupAsync(); // Draft branch: pre-printing is legitimate

        var issued = await Service().IssueBranchQrAsync(branch.Id);

        Assert.True(issued.IsSuccess, issued.Failure?.Message);
        var row = await _db.StoreQrs.SingleAsync();
        Assert.Equal(StoreQrScope.Branch, row.Scope);
        Assert.Equal(store.Id, row.StoreId); // denormalized from the branch at issue
        Assert.Equal(branch.Id, row.BranchId);
        Assert.Equal(ExpectedHash(issued.Value!.RawToken), row.TokenHash);
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .SingleAsync(x => x.Operation == "branch.qr_issued");
        Assert.Equal("branch_qr", audit.EntityType);
        Assert.Equal(branch.Id, audit.BranchId);
        var metadata = await Service().GetBranchQrAsync(branch.Id);
        Assert.Equal(row.Id, metadata.Value!.Id);
    }

    [Fact]
    public async Task Branch_issue_rotates_and_branch_revoke_kills()
    {
        var (_, _, branch) = await SetupAsync();
        var first = await IssueBranchAsync(branch.Id);
        var second = await IssueBranchAsync(branch.Id);

        Assert.NotEqual(first, second);
        var rows = await _db.StoreQrs.ToListAsync();
        Assert.Equal("rotated", Assert.Single(rows, x => x.Status == StoreQrStatus.Revoked).RevocationReason);
        Assert.Equal(1, await AuditCountAsync("branch.qr_issued"));
        Assert.Equal(1, await AuditCountAsync("branch.qr_rotated"));

        var revoked = await Service().RevokeBranchQrAsync(branch.Id, new RevokeStoreQrRequest());
        Assert.True(revoked.IsSuccess, revoked.Failure?.Message);
        Assert.Equal("revoked", revoked.Value!.RevocationReason);
        Assert.Equal(1, await AuditCountAsync("branch.qr_revoked"));
        Assert.Null((await Service().GetBranchQrAsync(branch.Id)).Value);
        var again = await Service().RevokeBranchQrAsync(branch.Id, new RevokeStoreQrRequest());
        Assert.Equal("store.not_found", again.Failure!.Code);
    }

    [Fact]
    public async Task Issue_on_a_closed_branch_is_invalid_transition()
    {
        var (_, _, branch) = await SetupAsync();
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var result = await Service().IssueBranchQrAsync(branch.Id);

        Assert.Equal("store.invalid_transition", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Issue_on_a_foreign_or_missing_branch_is_not_found()
    {
        await SetupAsync();
        var result = await Service().IssueBranchQrAsync(Guid.NewGuid());
        Assert.Equal("store.not_found", result.Failure!.Code);
        Assert.Empty(await _db.StoreQrs.ToListAsync());
    }

    [Fact]
    public async Task Raw_insert_of_a_second_active_branch_scope_qr_is_rejected_by_the_partial_unique()
    {
        var (_, store, branch) = await SetupAsync();
        await IssueBranchAsync(branch.Id);
        _db.StoreQrs.Add(new StoreQr
        {
            Id = Guid.NewGuid(), StoreId = store.Id, BranchId = branch.Id, Scope = StoreQrScope.Branch,
            TokenHash = new string('1', 64), Status = StoreQrStatus.Active, CreatedAtUtc = _time.Now.UtcDateTime
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();
    }

    // ------------------------------------------------------ lifecycle hooks

    [Fact]
    public async Task Closing_the_store_revokes_both_scopes_in_the_same_save()
    {
        var (_, _, branch) = await SetupTradingAsync();
        var storeRaw = await IssueStoreAsync();
        var branchRaw = await IssueBranchAsync(branch.Id);
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(storeRaw));
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(branchRaw));

        Assert.True((await Service().CloseAsync(new ChangeStoreStatusRequest())).IsSuccess);

        var rows = await _db.StoreQrs.ToListAsync();
        Assert.All(rows, row =>
        {
            Assert.Equal(StoreQrStatus.Revoked, row.Status);
            Assert.Equal("store_closed", row.RevocationReason);
            Assert.NotNull(row.RevokedAtUtc);
        });
        // One store.closed operation: the store's own audit row plus exactly
        // one staged row per QR, entity types store_qr / branch_qr.
        Assert.Equal(3, await AuditCountAsync("store.closed"));
        Assert.Equal(1, await AuditCountAsync("store.closed", "store_qr"));
        Assert.Equal(1, await AuditCountAsync("store.closed", "branch_qr"));
        Assert.Null(await Resolver().ResolveStoreQrAsync(storeRaw));
        Assert.Null(await Resolver().ResolveStoreQrAsync(branchRaw));
    }

    [Fact]
    public async Task Closing_a_branch_revokes_its_qr_only()
    {
        var (_, _, branch) = await SetupTradingAsync();
        var storeRaw = await IssueStoreAsync();
        var branchRaw = await IssueBranchAsync(branch.Id);

        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var branchRow = await _db.StoreQrs.SingleAsync(x => x.Scope == StoreQrScope.Branch);
        Assert.Equal(StoreQrStatus.Revoked, branchRow.Status);
        Assert.Equal("branch_closed", branchRow.RevocationReason);
        Assert.Equal(1, await AuditCountAsync("branch.closed", "branch_qr"));
        // The store's own code is untouched by a branch closing.
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(storeRaw));
        Assert.Null(await Resolver().ResolveStoreQrAsync(branchRaw));
    }

    [Fact]
    public async Task Suspending_the_store_revokes_nothing_and_reactivation_keeps_the_same_token()
    {
        var (_, _, branch) = await SetupTradingAsync();
        var storeRaw = await IssueStoreAsync();
        var branchRaw = await IssueBranchAsync(branch.Id);

        Assert.True((await Service().SuspendAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.All(await _db.StoreQrs.ToListAsync(), row => Assert.Equal(StoreQrStatus.Active, row.Status));
        // Dark while suspended (the resolver gate), alive again on reactivate
        // — the SAME printed codes, no reprint.
        Assert.Null(await Resolver().ResolveStoreQrAsync(storeRaw));
        Assert.True((await Service().ReactivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(storeRaw));
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(branchRaw));
    }

    [Fact]
    public async Task Suspending_a_branch_revokes_nothing()
    {
        var (_, _, branch) = await SetupTradingAsync();
        var branchRaw = await IssueBranchAsync(branch.Id);

        Assert.True((await Service().SuspendBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var row = await _db.StoreQrs.SingleAsync();
        Assert.Equal(StoreQrStatus.Active, row.Status);
        Assert.Null(await Resolver().ResolveStoreQrAsync(branchRaw)); // dark while suspended
        Assert.True((await Service().ReactivateBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(branchRaw));
    }

    [Fact]
    public async Task A_slug_change_leaves_the_token_resolving_to_the_new_slug()
    {
        await SetupTradingAsync();
        var raw = await IssueStoreAsync();

        Assert.True((await Service().ChangeSlugAsync(new ChangeStoreSlugRequest("lahore-kitchen-renamed"))).IsSuccess);

        var context = await Resolver().ResolveStoreQrAsync(raw);
        Assert.NotNull(context);
        Assert.Equal("lahore-kitchen-renamed", context!.StoreSlug); // the CURRENT canonical slug
        var row = await _db.StoreQrs.SingleAsync();
        Assert.Equal(StoreQrStatus.Active, row.Status); // the QR row itself was never touched
    }

    [Fact]
    public async Task Qr_audit_rows_never_contain_the_raw_token_or_its_hash()
    {
        var (_, _, branch) = await SetupAsync();
        var first = await IssueStoreAsync();
        var second = await IssueStoreAsync(); // rotate
        await IssueBranchAsync(branch.Id);
        Assert.True((await Service().RevokeStoreQrAsync(new RevokeStoreQrRequest("reprint"))).IsSuccess);

        var auditRows = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation.Contains("qr_")).ToListAsync();
        Assert.NotEmpty(auditRows);
        foreach (var raw in new[] { first, second })
        {
            var hash = ExpectedHash(raw);
            Assert.All(auditRows, row =>
            {
                var allText = string.Join("|", row.Operation, row.EntityType, row.EntityId, row.Reason);
                Assert.DoesNotContain(raw, allText);
                Assert.DoesNotContain(hash, allText);
            });
        }
    }

    // ------------------------------------------------------------ resolution

    [Fact]
    public async Task A_valid_store_token_resolves_the_store_context()
    {
        var (tenantId, store, _) = await SetupTradingAsync();
        var raw = await IssueStoreAsync();

        var context = await Resolver().ResolveStoreQrAsync(raw);

        Assert.NotNull(context);
        Assert.Equal(tenantId, context!.TenantId);
        Assert.Equal(store.Id, context.StoreId);
        Assert.Equal(store.Slug, context.StoreSlug);
        Assert.Equal(StoreQrScope.Store, context.Scope);
        Assert.Null(context.BranchId);
        Assert.Null(context.BranchCode);
    }

    [Fact]
    public async Task A_valid_branch_token_resolves_the_branch_context()
    {
        var (_, store, branch) = await SetupTradingAsync();
        var raw = await IssueBranchAsync(branch.Id);

        var context = await Resolver().ResolveStoreQrAsync(raw);

        Assert.NotNull(context);
        Assert.Equal(StoreQrScope.Branch, context!.Scope);
        Assert.Equal(store.Id, context.StoreId);
        Assert.Equal(branch.Id, context.BranchId);
        Assert.Equal("main-branch", context.BranchCode);
        Assert.Equal(branch.Name, context.BranchName);
    }

    /// <summary>Counts every DbCommand the intercepted context executes (the
    /// StoreQrServiceTests precedent), so the malformed-token fact observes
    /// database access directly.</summary>
    private sealed class CountingInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Commands;

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<DbDataReader> result)
        {
            Commands++;
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands++;
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Malformed_tokens_execute_no_database_command_at_all()
    {
        await SetupTradingAsync();
        var raw = await IssueStoreAsync();

        var interceptor = new CountingInterceptor();
        var interceptedOptions = _testDb.Builder<StoreDbContext>(_connection).AddInterceptors(interceptor).Options;
        using var interceptedDb = new StoreDbContext(interceptedOptions, _tenant);
        IStoreQrResolver resolver = new StoreResolver(interceptedDb, _tenantStatus, new StoreEntitlementGate(_entitlements));

        Assert.Null(await resolver.ResolveStoreQrAsync("not-a-token"));
        Assert.Null(await resolver.ResolveStoreQrAsync(raw[..42]));
        Assert.Null(await resolver.ResolveStoreQrAsync(null));
        Assert.Equal(0, interceptor.Commands);

        Assert.NotNull(await resolver.ResolveStoreQrAsync(raw)); // control: the gate, not a broken fixture
        Assert.True(interceptor.Commands > 0);
    }

    [Fact]
    public async Task Every_resolution_failure_reason_produces_the_identical_null()
    {
        var (tenantId, _, branch) = await SetupTradingAsync();
        var outcomes = new List<StoreQrContextDto?>();

        outcomes.Add(await Resolver().ResolveStoreQrAsync(new string('b', 43))); // unknown
        outcomes.Add(await Resolver().ResolveStoreQrAsync("not-a-token"));       // malformed

        var revokedRaw = await IssueStoreAsync();
        Assert.True((await Service().RevokeStoreQrAsync(new RevokeStoreQrRequest())).IsSuccess);
        outcomes.Add(await Resolver().ResolveStoreQrAsync(revokedRaw));          // revoked

        var rotatedRaw = await IssueStoreAsync();
        var liveRaw = await IssueStoreAsync();
        outcomes.Add(await Resolver().ResolveStoreQrAsync(rotatedRaw));          // rotated away

        _tenantStatus.NonActive.Add(tenantId);
        outcomes.Add(await Resolver().ResolveStoreQrAsync(liveRaw));             // tenant not Active
        _tenantStatus.NonActive.Remove(tenantId);

        Assert.True((await Service().SuspendBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);
        var branchRaw = await IssueBranchAsync(branch.Id); // issued while suspended: allowed
        outcomes.Add(await Resolver().ResolveStoreQrAsync(branchRaw));           // branch not Active
        Assert.True((await Service().ReactivateBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        Assert.True((await Service().SuspendAsync(new ChangeStoreStatusRequest())).IsSuccess);
        outcomes.Add(await Resolver().ResolveStoreQrAsync(liveRaw));             // store not Active

        Assert.All(outcomes, outcome => Assert.Null(outcome));
        Assert.Equal(7, outcomes.Count);
        Assert.True((await Service().ReactivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(liveRaw));
    }

    [Fact]
    public async Task A_draft_store_or_branch_code_does_not_resolve_until_active()
    {
        var (_, _, branch) = await SetupAsync();
        var storeRaw = await IssueStoreAsync();
        var branchRaw = await IssueBranchAsync(branch.Id);

        Assert.Null(await Resolver().ResolveStoreQrAsync(storeRaw));  // store Draft
        Assert.Null(await Resolver().ResolveStoreQrAsync(branchRaw)); // branch Draft
    }

    [Fact]
    public async Task A_pairing_corrupted_row_fails_closed()
    {
        // A branch-scope row whose BranchId names a branch of ANOTHER store:
        // the branch.StoreId != qr.StoreId cross-check must fail it closed.
        var (_, store, _) = await SetupAsync();
        var other = await SetupAsync();
        var raw = new string('a', 43);
        _db.StoreQrs.Add(new StoreQr
        {
            Id = Guid.NewGuid(), StoreId = store.Id, BranchId = other.Branch.Id, Scope = StoreQrScope.Branch,
            TokenHash = ExpectedHash(raw), Status = StoreQrStatus.Active, CreatedAtUtc = _time.Now.UtcDateTime
        });
        // F-06: the composite (StoreId, BranchId) FK makes the corrupted
        // pairing unrepresentable — the insert itself is refused.
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();
        Assert.Null(await Resolver().ResolveStoreQrAsync(raw));
    }

    [Fact]
    public async Task Resolution_fails_for_a_throwing_or_unwired_tenant_checker()
    {
        var (_, _, _) = await SetupTradingAsync();
        var raw = await IssueStoreAsync();
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(raw));

        _tenantStatus.ThrowOnCheck = true;
        Assert.Null(await Resolver().ResolveStoreQrAsync(raw));
        _tenantStatus.ThrowOnCheck = false;
        Assert.Null(await new StoreResolver(_db, null, new StoreEntitlementGate(_entitlements))
            .ResolveStoreQrAsync(raw)); // unwired checker: fail closed
    }

    [Fact]
    public async Task A_non_public_store_still_resolves_because_visibility_is_the_storefronts_gate()
    {
        await SetupTradingAsync();
        var raw = await IssueStoreAsync();
        // Take the store off the public listing AFTER activation: resolution
        // is NOT the visibility gate (D-134) — the redirect still answers,
        // and the storefront 404s afterwards if it chooses.
        // C-A05: an Active store must keep a contact, so the profile keeps
        // its phone while IsPublic flips off.
        Assert.True((await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Lahore Kitchen", null, null, "+92 300 1234567", null, null, null, "PKR", "en-PK", false,
            StoreBusinessType.Restaurant))).IsSuccess);

        Assert.NotNull(await Resolver().ResolveStoreQrAsync(raw));
    }

    [Fact]
    public async Task Resolution_never_consults_any_entitlement()
    {
        await SetupTradingAsync();
        var raw = await IssueStoreAsync();
        // A gate whose reader throws on every read: if resolution consulted
        // ANY entitlement key it would fail closed here. It must not — there
        // is no entitlement leg (D-134).
        _entitlements.ThrowOnRead = true;
        Assert.NotNull(await Resolver().ResolveStoreQrAsync(raw));
    }

    [Fact]
    public async Task A_valid_token_resolves_even_when_the_branch_is_closed_by_hours()
    {
        var (_, _, branch) = await SetupTradingAsync();
        // Active with no hours rows is unreachable since the completeness
        // gate; stage the legacy state so the ST-06 verdict is CLOSED.
        _db.BranchHours.RemoveRange(_db.BranchHours.Where(x => x.BranchId == branch.Id));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var raw = await IssueBranchAsync(branch.Id);

        Assert.NotNull(await Resolver().ResolveStoreQrAsync(raw));
        var availability = await new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements))
            .GetBranchAvailabilityAsync(branch.TenantId, branch.Id, _time.GetUtcNow().UtcDateTime);
        Assert.NotNull(availability);
        Assert.False(availability!.IsOpen); // hours are not a resolution leg
    }
}
