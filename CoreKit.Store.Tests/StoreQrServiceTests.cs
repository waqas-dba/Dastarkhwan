using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-08 table-QR coverage (STR-FR-022, STR-SEC-003/007, §C.8 G-group) under
/// the stable-QR contract (2027-01-02): print-same/issue never rotates,
/// owner-only Replace/Revoke, legacy cards validate but cannot reprint,
/// deactivation keeps the card, pause stops new guest ordering only —
/// SHA-256 hash-only storage throughout, and
/// table-context resolution through ITableContextResolver — where EVERY
/// rejection reason must answer the same null, so no validity oracle exists.
/// The aggregate pin at the end runs every failure reason and asserts the
/// outcomes are indistinguishable. Same provider-selectable harness per test (TestDb, D-062), mirroring
/// StoreChannelServiceTests; the resolver is constructed per call so each
/// resolution gets a fresh entitlement gate (request-scoped memoisation).
/// </summary>
public sealed class StoreQrServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;

    public StoreQrServiceTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;

    /// <summary>One accessor per test instance, shared by every Service() built
    /// here — see TestHttpContextAccessor for why a fresh real accessor per
    /// call silently loses the actor (D-093).</summary>
    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    /// <summary>Test-only derivation key (32+ bytes; never a real secret).</summary>
    private const string TestQrKey = "test-only-table-qr-derivation-key-0123456789";
    private const string OtherQrKey = "test-only-other-table-qr-key-9876543210abcd";

    private StoreService Service(IStorePermissionChecker? checker = null, string? qrKey = TestQrKey) => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus,
        tableQrOptions: Options.Create(new TableQrOptions { DerivationKey = qrKey }));

    private ITableContextResolver Resolver() => new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));

    /// <summary>Store + one Draft branch (nothing trading yet).</summary>
    private async Task<(Guid TenantId, StoreBranchDto Branch)> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        return (tenantId, branch.Value!);
    }

    /// <summary>The full trading chain validation requires: store Active,
    /// branch Active, dine-in CONFIGURED on the branch and ENTITLED on the plan.</summary>
    private async Task<(Guid TenantId, StoreBranchDto Branch)> SetupTradingAsync()
    {
        var (tenantId, branch) = await SetupAsync();
        Assert.True((await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, null, null, null, null, "PKR", "en-PK", true,
            StoreBusinessType.Restaurant))).IsSuccess);
        await CompletenessSeed.OpenShopAsync(Service(), _entitlements, branch.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        // OB-07: dine-in on an open branch needs an active table first.
        Assert.True((await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("T-0"))).IsSuccess);
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(true, false, false))).IsSuccess);
        return (tenantId, branch);
    }

    private async Task<BranchTableDto> CreateTableAsync(Guid branchId, string name = "T-1", Guid? sectionId = null)
    {
        var table = await Service().CreateTableAsync(branchId, new CreateBranchTableRequest(name, SectionId: sectionId));
        Assert.True(table.IsSuccess, table.Failure?.Message);
        return table.Value!;
    }

    private async Task<string> IssueAsync(Guid branchId, Guid tableId)
    {
        var issued = await Service().IssueTableQrAsync(branchId, tableId);
        Assert.True(issued.IsSuccess, issued.Failure?.Message);
        return issued.Value!.RawToken;
    }

    private async Task<int> AuditCountAsync(Guid branchId, string operation)
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.BranchId == branchId && x.Operation == operation);

    private static string ExpectedHash(string rawToken)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

    // ------------------------------------------------------------- lifecycle

    [Fact]
    public async Task Issuing_a_qr_returns_the_raw_token_once_and_stores_only_its_hash()
    {
        var (_, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);

        var issued = await Service().IssueTableQrAsync(branch.Id, table.Id);

        Assert.True(issued.IsSuccess, issued.Failure?.Message);
        var raw = issued.Value!.RawToken;
        var row = await _db.BranchTableQrs.SingleAsync(x => x.TableId == table.Id);
        Assert.Equal(ExpectedHash(raw), row.TokenHash); // the stored value IS the hash
        Assert.NotEqual(raw, row.TokenHash);            // ...and never the token itself
        Assert.Equal(64, row.TokenHash.Length);
        Assert.Equal(BranchTableQrStatus.Active, row.Status);
        Assert.Equal(branch.Id, row.BranchId);
        // The metadata read-back carries no token material, only lifecycle facts.
        var metadata = await Service().GetTableQrAsync(branch.Id, table.Id);
        Assert.True(metadata.IsSuccess);
        Assert.Equal(row.Id, metadata.Value!.Id);
        Assert.Equal(BranchTableQrStatus.Active, metadata.Value.Status);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.qr_issued"));
    }

    [Fact]
    public async Task Issued_tokens_are_43_char_base64url_decoding_to_32_bytes()
    {
        var (_, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);

        var raw = await IssueAsync(branch.Id, table.Id);

        Assert.Equal(43, raw.Length);
        Assert.All(raw, ch => Assert.True(
            ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_'));
        var padded = raw.Replace('-', '+').Replace('_', '/') + "=";
        Assert.Equal(32, Convert.FromBase64String(padded).Length); // 256 bits of entropy
    }

    [Fact]
    public async Task Two_issued_tokens_are_never_equal()
    {
        var (_, branch) = await SetupAsync();
        var t1 = await CreateTableAsync(branch.Id, "T-1");
        var t2 = await CreateTableAsync(branch.Id, "T-2");

        var first = await IssueAsync(branch.Id, t1.Id);
        var second = await IssueAsync(branch.Id, t2.Id);
        // Reprint is byte-identical (never rotates); owner Replace is
        // the one operation that mints a different token.
        var reprinted = await IssueAsync(branch.Id, t1.Id);
        var replaced = (await Service().ReplaceTableQrAsync(branch.Id, t1.Id)).Value!.RawToken;

        Assert.NotEqual(first, second);
        Assert.Equal(first, reprinted);
        Assert.NotEqual(first, replaced);
        Assert.NotEqual(second, replaced);
        var hashes = await _db.BranchTableQrs.Select(x => x.TokenHash).ToListAsync();
        Assert.Equal(hashes.Count, hashes.Distinct().Count());
    }

    [Fact]
    public async Task A_second_print_while_one_is_active_returns_the_same_card_without_rotating()
    {
        var (_, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);
        var first = await IssueAsync(branch.Id, table.Id);

        var second = await Service().IssueTableQrAsync(branch.Id, table.Id);

        Assert.True(second.IsSuccess, second.Failure?.Message);
        Assert.Equal(first, second.Value!.RawToken); // byte-identical reprint
        Assert.Equal(1, second.Value.Qr.QrVersion);
        var rows = await _db.BranchTableQrs.Where(x => x.TableId == table.Id).ToListAsync();
        var row = Assert.Single(rows); // no rotation, no successor row
        Assert.Equal(BranchTableQrStatus.Active, row.Status);
        Assert.Equal(1, row.QrVersion);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.qr_issued"));
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.qr_printed"));
        Assert.Equal(0, await AuditCountAsync(branch.Id, "table.qr_rotated"));
        // List/Get populate the stable version + pause flag.
        var listed = Assert.Single((await Service().ListTablesAsync(branch.Id)).Value!,
            x => x.Id == table.Id);
        Assert.True(listed.HasActiveQr);
        Assert.Equal(1, listed.QrVersion);
        Assert.False(listed.OrderingPaused);
        Assert.Equal(1, (await Service().GetTableQrAsync(branch.Id, table.Id)).Value!.QrVersion);
    }

    [Fact]
    public async Task The_stable_token_is_the_contracted_hmac_derivation()
    {
        var (tenantId, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);

        var raw = await IssueAsync(branch.Id, table.Id);

        // Independent recomputation of the contract formula:
        // base64url(HMACSHA256(key, "dastarkhwan:table-qr:v1:{tenant:N}:
        // {store:N}:{branch:N}:{table:N}:{version}")).
        var message = Encoding.UTF8.GetBytes(
            $"dastarkhwan:table-qr:v1:{tenantId:N}:{branch.StoreId:N}:{branch.Id:N}:{table.Id:N}:1");
        var expected = Convert.ToBase64String(
                HMACSHA256.HashData(Encoding.UTF8.GetBytes(TestQrKey), message))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expected, raw);
    }

    [Fact]
    public async Task Revoking_a_qr_marks_it_revoked_with_timestamp_and_reason()
    {
        var (_, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);
        await IssueAsync(branch.Id, table.Id);

        var revoked = await Service().RevokeTableQrAsync(branch.Id, table.Id,
            new RevokeBranchTableQrRequest("Code photographed and shared"));

        Assert.True(revoked.IsSuccess, revoked.Failure?.Message);
        Assert.Equal(BranchTableQrStatus.Revoked, revoked.Value!.Status);
        Assert.Equal("revoked", revoked.Value.RevocationReason); // closed server value on the row
        Assert.NotNull(revoked.Value.RevokedAtUtc);
        // The operator's free text lives on the AUDIT row, never on the QR row.
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .SingleAsync(x => x.BranchId == branch.Id && x.Operation == "table.qr_revoked");
        Assert.Equal("Code photographed and shared", audit.Reason);
        // No live code remains: the metadata read answers null, and a second
        // revoke answers not_found — success must mean a live code died.
        Assert.Null((await Service().GetTableQrAsync(branch.Id, table.Id)).Value);
        var again = await Service().RevokeTableQrAsync(branch.Id, table.Id, new RevokeBranchTableQrRequest());
        Assert.Equal("store.not_found", again.Failure!.Code);
        Assert.Equal(404, again.Failure.HttpStatus);
    }

    [Fact]
    public async Task Deactivating_a_table_keeps_its_qr_and_reactivation_restores_it()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));

        var deactivated = await Service().DeactivateTableAsync(branch.Id, table.Id);

        Assert.True(deactivated.IsSuccess, deactivated.Failure?.Message);
        Assert.True(deactivated.Value!.HasActiveQr); // card kept, reported honestly
        Assert.Equal(1, deactivated.Value.QrVersion);
        var row = await _db.BranchTableQrs.SingleAsync(x => x.TableId == table.Id);
        Assert.Equal(BranchTableQrStatus.Active, row.Status); // NOT revoked
        Assert.Null(row.RevocationReason);
        Assert.Null(row.RevokedAtUtc);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.deactivated"));
        Assert.Equal(0, await AuditCountAsync(branch.Id, "table.qr_revoked"));
        // While inactive the card does not resolve (table-active leg)…
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        // …and reactivation restores the SAME card — no reprint needed,
        // and a reprint still returns the identical token.
        var activated = await Service().ActivateTableAsync(branch.Id, table.Id);
        Assert.True(activated.IsSuccess, activated.Failure?.Message);
        Assert.True(activated.Value!.HasActiveQr);
        Assert.Equal(1, activated.Value.QrVersion);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));
        Assert.Equal(raw, await IssueAsync(branch.Id, table.Id));
    }

    [Fact]
    public async Task Issue_on_a_foreign_table_is_not_found_and_creates_nothing()
    {
        var (_, branch) = await SetupAsync();
        var otherBranch = (await Service().CreateBranchAsync(new CreateBranchRequest("Second Branch"))).Value!;
        var foreignTable = await CreateTableAsync(otherBranch.Id);

        var foreign = await Service().IssueTableQrAsync(branch.Id, foreignTable.Id);
        var missing = await Service().IssueTableQrAsync(branch.Id, Guid.NewGuid());

        Assert.Equal("store.not_found", foreign.Failure!.Code);
        Assert.Equal("store.not_found", missing.Failure!.Code);
        Assert.Empty(await _db.BranchTableQrs.ToListAsync());
    }

    [Fact]
    public async Task Issue_requires_the_fresh_manage_permission()
    {
        var (_, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);
        var checker = new FakeStorePermissionChecker(allowAll: false, StorePermissionNames.Manage, StorePermissionNames.View);
        checker.FreshAllowed.Remove(StorePermissionNames.Manage);

        var result = await Service(checker).IssueTableQrAsync(branch.Id, table.Id);

        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
        Assert.Empty(await _db.BranchTableQrs.ToListAsync());
    }

    [Fact]
    public async Task Issue_is_blocked_for_a_suspended_tenant_and_a_throwing_checker()
    {
        var (tenantId, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);
        _tenantStatus.NonActive.Add(tenantId);
        var suspended = await Service().IssueTableQrAsync(branch.Id, table.Id);
        Assert.Equal("store.tenant_suspended", suspended.Failure!.Code);

        _tenantStatus.NonActive.Remove(tenantId);
        _tenantStatus.ThrowOnCheck = true;
        var throwing = await Service().IssueTableQrAsync(branch.Id, table.Id);
        Assert.Equal("store.tenant_suspended", throwing.Failure!.Code);
        Assert.Empty(await _db.BranchTableQrs.ToListAsync());
    }

    [Fact]
    public async Task Issue_on_an_inactive_table_is_invalid_transition()
    {
        var (_, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);
        Assert.True((await Service().DeactivateTableAsync(branch.Id, table.Id)).IsSuccess);

        var result = await Service().IssueTableQrAsync(branch.Id, table.Id);

        Assert.Equal("store.invalid_transition", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        Assert.Empty(await _db.BranchTableQrs.ToListAsync());
    }

    [Fact]
    public async Task Issue_on_a_closed_branch_is_invalid_transition()
    {
        var (_, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var result = await Service().IssueTableQrAsync(branch.Id, table.Id);

        Assert.Equal("store.invalid_transition", result.Failure!.Code);
    }

    [Fact]
    public async Task Qr_audit_rows_never_contain_the_raw_token_or_its_hash()
    {
        var (_, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);
        var first = await IssueAsync(branch.Id, table.Id);
        var second = await IssueAsync(branch.Id, table.Id); // reprint (same token)
        Assert.Equal(first, second);
        Assert.True((await Service().RevokeTableQrAsync(branch.Id, table.Id,
            new RevokeBranchTableQrRequest("reprint"))).IsSuccess);

        var auditRows = await _db.AuditLogs.IgnoreQueryFilters().Where(x => x.BranchId == branch.Id).ToListAsync();
        Assert.NotEmpty(auditRows);
        foreach (var raw in new[] { first, second })
        {
            var hash = ExpectedHash(raw);
            Assert.All(auditRows, row =>
            {
                // EVERY text field of the row, not just the reason: a future
                // leak into any audit column fails this test (ST-08 P3-4).
                var allText = string.Join("|", row.Operation, row.EntityType, row.EntityId, row.Reason);
                Assert.DoesNotContain(raw, allText);
                Assert.DoesNotContain(hash, allText);
                Assert.DoesNotContain(raw[..8], allText);
            });
        }
    }

    /// <summary>Counts every DbCommand the intercepted context executes, so the
    /// malformed-token test can observe database access directly instead of
    /// inferring it from the entitlement fake (ST-08 P3-4).</summary>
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
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);

        var interceptor = new CountingInterceptor();
        var interceptedOptions = _testDb.Builder<StoreDbContext>(_connection).AddInterceptors(interceptor).Options;
        using var interceptedDb = new StoreDbContext(interceptedOptions, _tenant);
        ITableContextResolver resolver = new StoreResolver(
            interceptedDb, _tenantStatus, new StoreEntitlementGate(_entitlements));

        Assert.Null(await resolver.ResolveTableContextAsync("not-a-token"));
        Assert.Null(await resolver.ResolveTableContextAsync(raw[..42]));
        Assert.Null(await resolver.ResolveTableContextAsync(null));
        Assert.Equal(0, interceptor.Commands); // the syntactic gate fired first, every time

        // Control: a well-formed token DOES reach the database through the
        // same resolver — the zero above is the gate, not a broken fixture.
        Assert.NotNull(await resolver.ResolveTableContextAsync(raw));
        Assert.True(interceptor.Commands > 0);
    }

    // ------------------------------------------------------------- resolution

    [Fact]
    public async Task A_valid_token_resolves_the_verified_table_context()
    {
        var (tenantId, branch) = await SetupTradingAsync();
        var section = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).Value!;
        var table = await CreateTableAsync(branch.Id, "T-7", section.Id);
        var raw = await IssueAsync(branch.Id, table.Id);

        var auditBefore = await _db.AuditLogs.IgnoreQueryFilters().CountAsync();
        var context = await Resolver().ResolveTableContextAsync(raw);

        Assert.NotNull(context);
        Assert.Equal(tenantId, context!.TenantId);
        Assert.Equal(branch.StoreId, context.StoreId);
        Assert.Equal(branch.Id, context.BranchId);
        Assert.Equal("main-branch", context.BranchCode);
        Assert.Equal(table.Id, context.TableId);
        Assert.Equal("T-7", context.TableName);
        Assert.Equal(section.Id, context.SectionId);
        Assert.Equal("Rooftop", context.SectionName);
        Assert.StartsWith("karachi-kitchen-", context.StoreSlug);
        // Resolution is a read: it writes no audit rows (denials included —
        // the STR-SEC-016 platform security-event log is a separate surface).
        Assert.Equal(auditBefore, await _db.AuditLogs.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task A_valid_token_resolves_even_when_the_branch_is_closed_by_hours()
    {
        var (_, branch) = await SetupTradingAsync(); // no hours rows: the ST-06 verdict is CLOSED
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);

        // Context answers "where am I", never "may I order now": hours are the
        // eligibility leg (ST-07), not a resolution failure.
        var context = await Resolver().ResolveTableContextAsync(raw);
        Assert.NotNull(context);
        var availability = await new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements))
            .GetBranchAvailabilityAsync(branch.TenantId, branch.Id, _time.GetUtcNow().UtcDateTime);
        Assert.NotNull(availability);
        Assert.False(availability!.IsOpen); // the legs stay separate, by design
    }

    [Fact]
    public async Task Validation_succeeds_when_the_tables_section_is_inactive()
    {
        var (_, branch) = await SetupTradingAsync();
        var section = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).Value!;
        var table = await CreateTableAsync(branch.Id, "T-1", section.Id);
        var raw = await IssueAsync(branch.Id, table.Id);
        Assert.True((await Service().DeactivateSectionAsync(branch.Id, section.Id)).IsSuccess);

        // Sections are dumb labels: deactivating one must not kill live codes.
        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));
    }

    [Fact]
    public async Task A_token_always_resolves_its_own_branch_never_a_foreign_one()
    {
        var (_, branch) = await SetupTradingAsync();
        var otherBranch = (await Service().CreateBranchAsync(new CreateBranchRequest("Second Branch"))).Value!;
        var sameNamedInOther = await CreateTableAsync(otherBranch.Id, "T-1");
        var table = await CreateTableAsync(branch.Id, "T-1");
        var raw = await IssueAsync(branch.Id, table.Id);

        var context = await Resolver().ResolveTableContextAsync(raw);

        Assert.NotNull(context);
        Assert.Equal(branch.Id, context!.BranchId); // the chain is verified, never steered
        Assert.Equal(table.Id, context.TableId);
        Assert.NotEqual(sameNamedInOther.Id, context.TableId);
    }

    [Fact]
    public async Task Malformed_tokens_fail_without_touching_the_database()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);
        var callsBefore = _entitlements.GetEntitlementCallCount;

        Assert.Null(await Resolver().ResolveTableContextAsync(null));
        Assert.Null(await Resolver().ResolveTableContextAsync(string.Empty));
        Assert.Null(await Resolver().ResolveTableContextAsync(raw[..42]));            // too short
        Assert.Null(await Resolver().ResolveTableContextAsync(raw + "A"));            // too long
        Assert.Null(await Resolver().ResolveTableContextAsync(" " + raw[1..]));       // whitespace is not trimmed away
        Assert.Null(await Resolver().ResolveTableContextAsync(new string('A', 42) + "+")); // standard-base64 spelling is not a token
        Assert.Null(await Resolver().ResolveTableContextAsync(new string('A', 10_000))); // oversized: one length comparison
        Assert.Equal(callsBefore, _entitlements.GetEntitlementCallCount); // no leg was ever reached
    }

    [Fact]
    public async Task An_unknown_well_formed_token_fails()
    {
        await SetupTradingAsync();
        var unknown = new string('a', 43); // well-formed, never issued
        Assert.Null(await Resolver().ResolveTableContextAsync(unknown));
    }

    [Fact]
    public async Task A_revoked_token_fails()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);
        Assert.True((await Service().RevokeTableQrAsync(branch.Id, table.Id, new RevokeBranchTableQrRequest())).IsSuccess);

        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
    }

    [Fact]
    public async Task A_replaced_away_token_fails_and_the_new_token_resolves()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var oldRaw = await IssueAsync(branch.Id, table.Id);
        var newRaw = (await Service().ReplaceTableQrAsync(branch.Id, table.Id)).Value!.RawToken;

        Assert.Null(await Resolver().ResolveTableContextAsync(oldRaw));
        Assert.NotNull(await Resolver().ResolveTableContextAsync(newRaw));
    }

    [Fact]
    public async Task Validation_fails_for_a_draft_or_suspended_branch_and_a_suspended_store()
    {
        var (_, branch) = await SetupAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id); // issued while Draft: printing ahead is legitimate
        Assert.Null(await Resolver().ResolveTableContextAsync(raw)); // branch not Active yet

        var (_, trading) = await SetupTradingAsync();
        var tradingTable = await CreateTableAsync(trading.Id);
        var tradingRaw = await IssueAsync(trading.Id, tradingTable.Id);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(tradingRaw));
        Assert.True((await Service().SuspendBranchAsync(trading.Id, new ChangeBranchStatusRequest())).IsSuccess);
        Assert.Null(await Resolver().ResolveTableContextAsync(tradingRaw));
        Assert.True((await Service().ReactivateBranchAsync(trading.Id, new ChangeBranchStatusRequest())).IsSuccess);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(tradingRaw));
        Assert.True((await Service().SuspendAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.Null(await Resolver().ResolveTableContextAsync(tradingRaw));
    }

    [Fact]
    public async Task Validation_fails_when_dine_in_is_not_configured_or_not_entitled()
    {
        var (tenantId, branch) = await SetupAsync();
        Assert.True((await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, null, null, null, null, "PKR", "en-PK", true,
            StoreBusinessType.Restaurant))).IsSuccess);
        await CompletenessSeed.OpenShopAsync(Service(), _entitlements, branch.Id);
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);

        // Neither configured nor entitled.
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        // Entitled but NOT configured on the branch.
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        // Configured — now it resolves.
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(true, false, false))).IsSuccess);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));
        // Downgrade: entitlement withdrawn — configuration survives, function stops.
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, false);
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        // Mis-typed entitlement (numeric on a boolean key) also fails closed.
        _entitlements.ScriptNumeric(StoreFeatureKeys.DineIn, 1);
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        // Subscription down: the gate fails closed, never open.
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        _entitlements.ThrowOnRead = true;
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        Assert.Equal(tenantId, branch.TenantId); // (fixture sanity)
    }

    [Fact]
    public async Task Validation_fails_for_a_suspended_tenant_a_throwing_checker_and_unwired_dependencies()
    {
        var (tenantId, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));

        _tenantStatus.NonActive.Add(tenantId);
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        _tenantStatus.NonActive.Remove(tenantId);
        _tenantStatus.ThrowOnCheck = true;
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        _tenantStatus.ThrowOnCheck = false;
        // Unwired tenant checker or unwired entitlement gate: fail closed.
        Assert.Null(await new StoreResolver(_db, null, new StoreEntitlementGate(_entitlements))
            .ResolveTableContextAsync(raw));
        Assert.Null(await new StoreResolver(_db, _tenantStatus, null)
            .ResolveTableContextAsync(raw));
    }

    [Fact]
    public async Task Validation_consults_dine_in_gate_and_digital_menu_flag()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);
        var callsBefore = _entitlements.Calls.Count;

        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));

        var validationCalls = _entitlements.Calls.Skip(callsBefore).ToList();
        Assert.Equal(
            new[] { StoreFeatureKeys.DineIn, StoreFeatureKeys.DigitalMenu },
            validationCalls.Select(c => c.FeatureKey).ToArray());
    }

    [Fact]
    public async Task Every_validation_failure_reason_produces_the_identical_outcome()
    {
        // The oracle-freedom pin this round is judged by: unknown, malformed,
        // revoked, replaced-away, inactive-table, non-Active-branch,
        // suspended-store, unconfigured, unentitled and suspended-tenant all
        // answer the SAME null — there is no shape left to distinguish them by.
        var (tenantId, branch) = await SetupTradingAsync();
        var outcomes = new List<TableContextDto?>();

        outcomes.Add(await Resolver().ResolveTableContextAsync(new string('b', 43))); // unknown
        outcomes.Add(await Resolver().ResolveTableContextAsync("not-a-token"));       // malformed

        var revokedTable = await CreateTableAsync(branch.Id, "T-R");
        var revokedRaw = await IssueAsync(branch.Id, revokedTable.Id);
        Assert.True((await Service().RevokeTableQrAsync(branch.Id, revokedTable.Id, new RevokeBranchTableQrRequest())).IsSuccess);
        outcomes.Add(await Resolver().ResolveTableContextAsync(revokedRaw));          // revoked

        var rotatedTable = await CreateTableAsync(branch.Id, "T-O");
        var rotatedRaw = await IssueAsync(branch.Id, rotatedTable.Id);
        Assert.True((await Service().ReplaceTableQrAsync(branch.Id, rotatedTable.Id)).IsSuccess);
        outcomes.Add(await Resolver().ResolveTableContextAsync(rotatedRaw));         // replaced away

        var inactiveTable = await CreateTableAsync(branch.Id, "T-I");
        var inactiveRaw = await IssueAsync(branch.Id, inactiveTable.Id);
        Assert.True((await Service().DeactivateTableAsync(branch.Id, inactiveTable.Id)).IsSuccess);
        outcomes.Add(await Resolver().ResolveTableContextAsync(inactiveRaw));         // inactive table

        var liveTable = await CreateTableAsync(branch.Id, "T-L");
        var liveRaw = await IssueAsync(branch.Id, liveTable.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, false);
        outcomes.Add(await Resolver().ResolveTableContextAsync(liveRaw));             // unentitled
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        _tenantStatus.NonActive.Add(tenantId);
        outcomes.Add(await Resolver().ResolveTableContextAsync(liveRaw));             // suspended tenant
        _tenantStatus.NonActive.Remove(tenantId);
        Assert.True((await Service().SuspendBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);
        outcomes.Add(await Resolver().ResolveTableContextAsync(liveRaw));             // branch suspended

        Assert.True((await Service().ReactivateBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);
        // C-A05: an Active branch keeps >=1 channel; takeaway stays on while
        // dine-in is unconfigured, isolating the dine-in leg.
        _entitlements.ScriptBoolean(StoreFeatureKeys.Takeaway, true);
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(false, true, false))).IsSuccess);
        outcomes.Add(await Resolver().ResolveTableContextAsync(liveRaw));             // dine-in not configured
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(true, false, false))).IsSuccess);
        Assert.True((await Service().SuspendAsync(new ChangeStoreStatusRequest())).IsSuccess);
        outcomes.Add(await Resolver().ResolveTableContextAsync(liveRaw));             // store suspended

        Assert.All(outcomes, outcome => Assert.Null(outcome));
        Assert.Equal(10, outcomes.Count);
        // And the live token still resolves once the store trades again —
        // the failures above were state, not token damage.
        Assert.True((await Service().ReactivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(liveRaw));
    }

    // ------------------------------------------------- stable QR + pause

    /// <summary>Seeds a pre-stable legacy card directly: random token,
    /// hash stored, QrVersion null — exactly the rows production holds.</summary>
    private async Task<string> SeedLegacyQrAsync(Guid branchId, Guid tableId)
    {
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        _db.BranchTableQrs.Add(new BranchTableQr
        {
            Id = Guid.NewGuid(), TableId = tableId, BranchId = branchId,
            TokenHash = ExpectedHash(raw), QrVersion = null,
            Status = BranchTableQrStatus.Active,
            CreatedAtUtc = _time.GetUtcNow().UtcDateTime, CreatedBy = _actor
        });
        await _db.SaveChangesAsync();
        return raw;
    }

    [Fact]
    public async Task A_legacy_card_validates_but_cannot_be_reprinted_until_the_owner_replaces_it()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var legacyRaw = await SeedLegacyQrAsync(branch.Id, table.Id);

        // Legacy validation is unaffected by the stable contract.
        Assert.NotNull(await Resolver().ResolveTableContextAsync(legacyRaw));
        var listed = Assert.Single((await Service().ListTablesAsync(branch.Id)).Value!,
            x => x.Id == table.Id);
        Assert.True(listed.HasActiveQr);
        Assert.Null(listed.QrVersion); // live + null version = legacy

        // Reprint refuses plainly and rotates nothing.
        var reprint = await Service().IssueTableQrAsync(branch.Id, table.Id);
        Assert.False(reprint.IsSuccess);
        Assert.Equal("store.qr_legacy_reprint_unavailable", reprint.Failure!.Code);
        Assert.Equal(409, reprint.Failure.HttpStatus);
        Assert.Contains("still works", reprint.Failure.Message);
        Assert.Contains("Change QR", reprint.Failure.Message);
        var row = await _db.BranchTableQrs.SingleAsync(x => x.TableId == table.Id);
        Assert.Equal(BranchTableQrStatus.Active, row.Status);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(legacyRaw));

        // Owner Replace works for legacy too: old card dies, new stable
        // card (version 1) resolves and reprints byte-identical.
        var replaced = await Service().ReplaceTableQrAsync(branch.Id, table.Id);
        Assert.True(replaced.IsSuccess, replaced.Failure?.Message);
        Assert.Equal(1, replaced.Value!.Qr.QrVersion);
        Assert.NotEqual(legacyRaw, replaced.Value.RawToken);
        Assert.Null(await Resolver().ResolveTableContextAsync(legacyRaw));
        Assert.NotNull(await Resolver().ResolveTableContextAsync(replaced.Value.RawToken));
        Assert.Equal(replaced.Value.RawToken, await IssueAsync(branch.Id, table.Id));
        var rows = await _db.BranchTableQrs.Where(x => x.TableId == table.Id).ToListAsync();
        Assert.Equal("replaced",
            Assert.Single(rows, x => x.Status == BranchTableQrStatus.Revoked).RevocationReason);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.qr_replaced"));
    }

    [Fact]
    public async Task Replace_and_revoke_are_owner_only_while_print_and_pause_allow_a_manager()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);
        // A Manager: tables.manage (+ view), NO store.manage.
        var manager = new FakeStorePermissionChecker(allowAll: false,
            StorePermissionNames.TablesManage, StorePermissionNames.TablesView);

        // Print-same and pause are manager work.
        var printed = await Service(manager).IssueTableQrAsync(branch.Id, table.Id);
        Assert.True(printed.IsSuccess, printed.Failure?.Message);
        Assert.Equal(raw, printed.Value!.RawToken);
        Assert.True((await Service(manager)
            .SetTableOrderingPausedAsync(branch.Id, table.Id, paused: true)).IsSuccess);
        Assert.True((await Service(manager)
            .SetTableOrderingPausedAsync(branch.Id, table.Id, paused: false)).IsSuccess);

        // Replace and Revoke refuse the manager and touch nothing.
        var replace = await Service(manager).ReplaceTableQrAsync(branch.Id, table.Id);
        Assert.False(replace.IsSuccess);
        Assert.Equal("store.forbidden", replace.Failure!.Code);
        Assert.Equal(403, replace.Failure.HttpStatus);
        var revoke = await Service(manager).RevokeTableQrAsync(
            branch.Id, table.Id, new RevokeBranchTableQrRequest());
        Assert.False(revoke.IsSuccess);
        Assert.Equal("store.forbidden", revoke.Failure!.Code);
        Assert.Equal(403, revoke.Failure.HttpStatus);
        var row = await _db.BranchTableQrs.SingleAsync(x => x.TableId == table.Id);
        Assert.Equal(BranchTableQrStatus.Active, row.Status);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));
        Assert.Equal(0, await AuditCountAsync(branch.Id, "table.qr_replaced"));
        Assert.Equal(0, await AuditCountAsync(branch.Id, "table.qr_revoked"));

        // The owner (store.manage) can do both.
        Assert.True((await Service().ReplaceTableQrAsync(branch.Id, table.Id)).IsSuccess);
        Assert.True((await Service().RevokeTableQrAsync(
            branch.Id, table.Id, new RevokeBranchTableQrRequest())).IsSuccess);
    }

    [Fact]
    public async Task Pausing_a_table_keeps_it_resolving_with_the_pause_flag_and_no_failed_attempt()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);
        var manager = new FakeStorePermissionChecker(allowAll: false,
            StorePermissionNames.TablesManage, StorePermissionNames.TablesView);

        var paused = await Service(manager)
            .SetTableOrderingPausedAsync(branch.Id, table.Id, paused: true);
        Assert.True(paused.IsSuccess, paused.Failure?.Message);
        Assert.True(paused.Value!.OrderingPaused);
        Assert.True(paused.Value.HasActiveQr);
        Assert.Equal(1, paused.Value.QrVersion);

        // Idempotent: pausing again succeeds, no second audit row.
        Assert.True((await Service(manager)
            .SetTableOrderingPausedAsync(branch.Id, table.Id, paused: true)).IsSuccess);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.ordering_paused"));

        // The card still resolves (menu visible), carrying the flag,
        // and resolution is NOT a failed attempt.
        var context = await Resolver().ResolveTableContextAsync(raw);
        Assert.NotNull(context);
        Assert.True(context!.OrderingPaused);
        var qrRow = await _db.BranchTableQrs.SingleAsync(x => x.TableId == table.Id);
        Assert.Equal(0, qrRow.FailedAttemptCount);
        Assert.Null(qrRow.LastFailedAttemptAtUtc);
        var listed = Assert.Single((await Service().ListTablesAsync(branch.Id)).Value!,
            x => x.Id == table.Id);
        Assert.True(listed.OrderingPaused);

        // Resume is equally idempotent and audited once.
        var resumed = await Service(manager)
            .SetTableOrderingPausedAsync(branch.Id, table.Id, paused: false);
        Assert.True(resumed.IsSuccess, resumed.Failure?.Message);
        Assert.False(resumed.Value!.OrderingPaused);
        Assert.True((await Service(manager)
            .SetTableOrderingPausedAsync(branch.Id, table.Id, paused: false)).IsSuccess);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.ordering_resumed"));
        Assert.False((await Resolver().ResolveTableContextAsync(raw))!.OrderingPaused);
    }

    [Fact]
    public async Task A_missing_or_short_derivation_key_fails_closed_503_and_legacy_validation_is_unaffected()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var legacyTable = await CreateTableAsync(branch.Id, "T-L");
        var legacyRaw = await SeedLegacyQrAsync(branch.Id, legacyTable.Id);

        foreach (var badKey in new string?[] { null, "", "too-short" })
        {
            var issue = await Service(qrKey: badKey).IssueTableQrAsync(branch.Id, table.Id);
            Assert.False(issue.IsSuccess);
            Assert.Equal("store.qr_key_not_configured", issue.Failure!.Code);
            Assert.Equal(503, issue.Failure.HttpStatus);
            var replace = await Service(qrKey: badKey).ReplaceTableQrAsync(branch.Id, legacyTable.Id);
            Assert.False(replace.IsSuccess);
            Assert.Equal("store.qr_key_not_configured", replace.Failure!.Code);
            Assert.Equal(503, replace.Failure.HttpStatus);
        }
        // Nothing was issued, and the failed Replace did not kill the
        // legacy card: it still validates (validation needs no key).
        Assert.Empty(await _db.BranchTableQrs.Where(x => x.TableId == table.Id).ToListAsync());
        var legacyRow = await _db.BranchTableQrs.SingleAsync(x => x.TableId == legacyTable.Id);
        Assert.Equal(BranchTableQrStatus.Active, legacyRow.Status);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(legacyRaw));

        // With the key set, issue works immediately.
        Assert.True((await Service().IssueTableQrAsync(branch.Id, table.Id)).IsSuccess);
    }

    [Fact]
    public async Task A_changed_derivation_key_refuses_reprint_409_but_the_card_keeps_working()
    {
        var (_, branch) = await SetupTradingAsync();
        var table = await CreateTableAsync(branch.Id);
        var raw = await IssueAsync(branch.Id, table.Id);

        // Key rotated under the printed card: reprint refuses plainly,
        // rotates nothing, and guests keep resolving the same card.
        var reprint = await Service(qrKey: OtherQrKey).IssueTableQrAsync(branch.Id, table.Id);
        Assert.False(reprint.IsSuccess);
        Assert.Equal("store.qr_key_changed", reprint.Failure!.Code);
        Assert.Equal(409, reprint.Failure.HttpStatus);
        Assert.Contains("still works", reprint.Failure.Message);
        var row = await _db.BranchTableQrs.SingleAsync(x => x.TableId == table.Id);
        Assert.Equal(BranchTableQrStatus.Active, row.Status);
        Assert.Equal(1, row.QrVersion);
        Assert.NotNull(await Resolver().ResolveTableContextAsync(raw));

        // Owner Replace under the new key mints version 2; reprint
        // under the new key is byte-identical again.
        var replaced = await Service(qrKey: OtherQrKey).ReplaceTableQrAsync(branch.Id, table.Id);
        Assert.True(replaced.IsSuccess, replaced.Failure?.Message);
        Assert.Equal(2, replaced.Value!.Qr.QrVersion);
        Assert.Null(await Resolver().ResolveTableContextAsync(raw));
        Assert.NotNull(await Resolver().ResolveTableContextAsync(replaced.Value.RawToken));
        var reprinted = await Service(qrKey: OtherQrKey).IssueTableQrAsync(branch.Id, table.Id);
        Assert.Equal(replaced.Value.RawToken, reprinted.Value!.RawToken);
    }
}
