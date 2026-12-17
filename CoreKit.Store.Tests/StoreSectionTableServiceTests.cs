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
/// ST-08 sections &amp; tables coverage (spec §C.8 G-group): sections as dumb
/// labels (STR-FR-020 — name unique per branch among ALL sections, deactivation
/// that touches nothing), tables as furniture (STR-FR-021 — name unique among
/// ACTIVE tables only, same-branch section validation with foreign ≡ missing,
/// deactivation only, no entitlement gate), the branch-write guard discipline
/// (fresh store.manage, T-3, Closed freezes), the concurrency 409 mapping, the
/// raw partial-unique backstop, and exactly-one-audit-row per mutation.
/// Same provider-selectable harness per test (TestDb, D-062), mirroring StoreChannelServiceTests.
/// </summary>
public sealed class StoreSectionTableServiceTests : IDisposable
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

    public StoreSectionTableServiceTests()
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

    private StoreService Service(IStorePermissionChecker? checker = null) => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    /// <summary>Registers a tenant and creates its store with one Draft branch.
    /// No channel or table entitlement is scripted — furniture management must
    /// not need any. The ambient tenant is left on the new tenant.</summary>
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

    private async Task<StoreBranchDto> SecondBranchAsync()
    {
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Second Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        return branch.Value!;
    }

    private async Task<int> AuditCountAsync(Guid branchId, string operation)
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.BranchId == branchId && x.Operation == operation);

    private static void AssertNotFound<T>(StoreResult<T> result)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal("store.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    // ------------------------------------------------------------- sections

    [Fact]
    public async Task Creating_a_section_succeeds_and_persists_name_display_order_and_active_flag()
    {
        var (_, branch) = await SetupAsync();

        var result = await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Family Hall", 2));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal("Family Hall", result.Value!.Name);
        Assert.Equal(2, result.Value.DisplayOrder);
        Assert.True(result.Value.IsActive);
        var listed = await Service().ListSectionsAsync(branch.Id);
        var section = Assert.Single(listed.Value!);
        Assert.Equal(result.Value.Id, section.Id); // persisted, not just echoed
        Assert.Equal(1, await AuditCountAsync(branch.Id, "section.created"));
    }

    [Fact]
    public async Task Duplicate_section_name_in_the_same_branch_is_rejected()
    {
        var (_, branch) = await SetupAsync();
        Assert.True((await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).IsSuccess);

        var duplicate = await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"));

        Assert.False(duplicate.IsSuccess);
        Assert.Equal("store.section_name_taken", duplicate.Failure!.Code);
        Assert.Equal(409, duplicate.Failure.HttpStatus);
        Assert.Single((await Service().ListSectionsAsync(branch.Id)).Value!);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "section.created")); // the denial wrote nothing
    }

    [Fact]
    public async Task A_deactivated_sections_name_stays_taken_until_it_is_renamed()
    {
        var (_, branch) = await SetupAsync();
        var section = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).Value!;
        Assert.True((await Service().DeactivateSectionAsync(branch.Id, section.Id)).IsSuccess);

        // The sections unique is NOT active-only (STR-DB-004), unlike tables.
        var duplicate = await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"));
        Assert.Equal("store.section_name_taken", duplicate.Failure!.Code);

        // Renaming the deactivated section frees the name.
        Assert.True((await Service().UpdateSectionAsync(branch.Id, section.Id,
            new UpdateBranchSectionRequest("Terrace", 0))).IsSuccess);
        Assert.True((await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).IsSuccess);
    }

    [Fact]
    public async Task The_same_section_name_is_allowed_in_different_branches()
    {
        var (_, branch) = await SetupAsync();
        var other = await SecondBranchAsync();
        Assert.True((await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).IsSuccess);

        var result = await Service().CreateSectionAsync(other.Id, new CreateBranchSectionRequest("Rooftop"));

        Assert.True(result.IsSuccess, result.Failure?.Message);
    }

    [Fact]
    public async Task Renaming_a_section_to_a_sibling_sections_name_is_rejected()
    {
        var (_, branch) = await SetupAsync();
        Assert.True((await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).IsSuccess);
        var hall = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Family Hall"))).Value!;

        var result = await Service().UpdateSectionAsync(branch.Id, hall.Id, new UpdateBranchSectionRequest("Rooftop", 1));

        Assert.Equal("store.section_name_taken", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Updating_a_section_changes_name_and_display_order_and_audits_once()
    {
        var (_, branch) = await SetupAsync();
        var section = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Hall", 3))).Value!;

        var result = await Service().UpdateSectionAsync(branch.Id, section.Id, new UpdateBranchSectionRequest("Main Hall", 1));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal("Main Hall", result.Value!.Name);
        Assert.Equal(1, result.Value.DisplayOrder);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "section.updated"));

        // A no-change update is a quiet success: no save, no second audit row.
        var noop = await Service().UpdateSectionAsync(branch.Id, section.Id, new UpdateBranchSectionRequest("Main Hall", 1));
        Assert.True(noop.IsSuccess);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "section.updated"));
    }

    [Fact]
    public async Task Deactivating_a_section_marks_it_inactive_and_leaves_its_tables_untouched()
    {
        var (_, branch) = await SetupAsync();
        var section = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).Value!;
        var table = (await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("T-1", SectionId: section.Id))).Value!;

        var result = await Service().DeactivateSectionAsync(branch.Id, section.Id);

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.False(result.Value!.IsActive);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "section.deactivated"));
        // The dumb-label rule: the table keeps its grouping and stays active.
        var tables = await Service().ListTablesAsync(branch.Id);
        var listed = Assert.Single(tables.Value!);
        Assert.Equal(table.Id, listed.Id);
        Assert.Equal(section.Id, listed.SectionId);
        Assert.Equal("Rooftop", listed.SectionName);
        Assert.True(listed.IsActive);
        // Already inactive: a quiet no-op success, no second audit row.
        Assert.True((await Service().DeactivateSectionAsync(branch.Id, section.Id)).IsSuccess);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "section.deactivated"));
    }

    [Fact]
    public async Task Section_operations_for_a_foreign_branch_are_not_found()
    {
        var (_, branch) = await SetupAsync();
        var other = await SecondBranchAsync();
        var section = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).Value!;

        AssertNotFound(await Service().UpdateSectionAsync(other.Id, section.Id, new UpdateBranchSectionRequest("X", 0)));
        AssertNotFound(await Service().DeactivateSectionAsync(other.Id, section.Id));
        AssertNotFound(await Service().ListSectionsAsync(Guid.NewGuid()));
        AssertNotFound(await Service().CreateSectionAsync(Guid.NewGuid(), new CreateBranchSectionRequest("X")));
    }

    [Fact]
    public async Task Section_writes_require_the_fresh_manage_permission()
    {
        var (_, branch) = await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false, StorePermissionNames.Manage, StorePermissionNames.View);
        checker.FreshAllowed.Remove(StorePermissionNames.Manage); // standard grants it, fresh does not

        var result = await Service(checker).CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks); // the FRESH path gated the write

        var viewOnly = new FakeStorePermissionChecker(allowAll: false, StorePermissionNames.View);
        var denied = await Service(viewOnly).CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"));
        Assert.Equal("store.forbidden", denied.Failure!.Code);
    }

    [Fact]
    public async Task Section_operations_are_blocked_for_a_suspended_tenant_and_a_throwing_checker()
    {
        var (tenantId, branch) = await SetupAsync();
        _tenantStatus.NonActive.Add(tenantId);
        var suspended = await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"));
        Assert.Equal("store.tenant_suspended", suspended.Failure!.Code);
        Assert.Equal(403, suspended.Failure.HttpStatus);

        _tenantStatus.NonActive.Remove(tenantId);
        _tenantStatus.ThrowOnCheck = true;
        var throwing = await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"));
        Assert.Equal("store.tenant_suspended", throwing.Failure!.Code);
    }

    [Fact]
    public async Task Section_writes_on_a_closed_branch_or_closed_store_are_invalid_transition()
    {
        var (_, branch) = await SetupAsync();
        var section = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).Value!;
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var onClosedBranch = await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Hall"));
        Assert.Equal("store.invalid_transition", onClosedBranch.Failure!.Code);
        Assert.Equal(409, onClosedBranch.Failure.HttpStatus);
        // The freeze precedes even the flag flips (and any no-change shortcut).
        var flipOnClosed = await Service().DeactivateSectionAsync(branch.Id, section.Id);
        Assert.Equal("store.invalid_transition", flipOnClosed.Failure!.Code);

        var (_, branch2) = await SetupAsync();
        Assert.True((await Service().CloseAsync(new ChangeStoreStatusRequest())).IsSuccess);
        var onClosedStore = await Service().CreateSectionAsync(branch2.Id, new CreateBranchSectionRequest("Hall"));
        Assert.Equal("store.invalid_transition", onClosedStore.Failure!.Code);
    }

    [Fact]
    public async Task Section_create_with_an_empty_or_over_length_name_is_validation_and_saves_nothing()
    {
        var (_, branch) = await SetupAsync();

        var empty = await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("   "));
        Assert.Equal("store.validation", empty.Failure!.Code);
        Assert.Equal(400, empty.Failure.HttpStatus);
        var overlong = await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest(new string('x', 161)));
        Assert.Equal("store.validation", overlong.Failure!.Code);
        var negativeOrder = await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Hall", -1));
        Assert.Equal("store.validation", negativeOrder.Failure!.Code);
        Assert.Empty((await Service().ListSectionsAsync(branch.Id)).Value!);
    }

    [Fact]
    public async Task A_concurrent_section_edit_surfaces_as_409()
    {
        var (_, branch) = await SetupAsync();
        var section = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Hall"))).Value!;

        // A second context rotates the section's stamp in the database; the
        // service's context keeps its tracked copy with the stale stamp.
        using (var other = new StoreDbContext(_options, _tenant))
        {
            var row = await other.BranchSections.FirstAsync(x => x.Id == section.Id);
            row.Name = "Concurrent Winner";
            row.ConcurrencyStamp = Guid.NewGuid();
            await other.SaveChangesAsync();
        }

        var result = await Service().UpdateSectionAsync(branch.Id, section.Id, new UpdateBranchSectionRequest("Losing Edit", 0));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.concurrency_conflict", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    // ------------------------------------------------------------- tables

    [Fact]
    public async Task Creating_a_table_without_a_section_succeeds()
    {
        var (_, branch) = await SetupAsync();

        var result = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1", Capacity: 4, Notes: "Window seat"));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Null(result.Value!.SectionId);
        Assert.Null(result.Value.SectionName);
        Assert.Equal(4, result.Value.Capacity);
        Assert.Equal("Window seat", result.Value.Notes);
        Assert.True(result.Value.IsActive);
        Assert.False(result.Value.HasActiveQr);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.created"));
    }

    [Fact]
    public async Task Creating_a_table_with_a_section_of_the_same_branch_succeeds()
    {
        var (_, branch) = await SetupAsync();
        var section = (await Service().CreateSectionAsync(branch.Id, new CreateBranchSectionRequest("Rooftop"))).Value!;

        var result = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1", SectionId: section.Id));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(section.Id, result.Value!.SectionId);
        Assert.Equal("Rooftop", result.Value.SectionName);
    }

    [Fact]
    public async Task Creating_a_table_with_a_section_from_another_branch_is_not_found()
    {
        var (_, branch) = await SetupAsync();
        var other = await SecondBranchAsync();
        var foreignSection = (await Service().CreateSectionAsync(other.Id, new CreateBranchSectionRequest("Rooftop"))).Value!;

        var foreign = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1", SectionId: foreignSection.Id));
        var missing = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1", SectionId: Guid.NewGuid()));

        // Indistinguishable: a section that exists elsewhere answers exactly
        // like one that exists nowhere (STR-SEC-003).
        AssertNotFound(foreign);
        AssertNotFound(missing);
        Assert.Equal(foreign.Failure!.Message, missing.Failure!.Message);
        Assert.Empty((await Service().ListTablesAsync(branch.Id)).Value!);
    }

    [Fact]
    public async Task Duplicate_active_table_name_in_the_same_branch_is_rejected()
    {
        var (_, branch) = await SetupAsync();
        Assert.True((await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).IsSuccess);

        var duplicate = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"));

        Assert.Equal("store.table_name_taken", duplicate.Failure!.Code);
        Assert.Equal(409, duplicate.Failure.HttpStatus);
        Assert.Single((await Service().ListTablesAsync(branch.Id)).Value!);
    }

    [Fact]
    public async Task The_same_table_name_is_allowed_in_different_branches()
    {
        var (_, branch) = await SetupAsync();
        var other = await SecondBranchAsync();
        Assert.True((await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).IsSuccess);

        var result = await Service().CreateTableAsync(other.Id, new CreateBranchTableRequest("T-1"));

        Assert.True(result.IsSuccess, result.Failure?.Message);
    }

    [Fact]
    public async Task Deactivating_a_table_frees_its_name_for_reuse()
    {
        var (_, branch) = await SetupAsync();
        var table = (await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).Value!;
        Assert.True((await Service().DeactivateTableAsync(branch.Id, table.Id)).IsSuccess);

        var reused = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"));

        Assert.True(reused.IsSuccess, reused.Failure?.Message);
        Assert.NotEqual(table.Id, reused.Value!.Id);
    }

    [Fact]
    public async Task Renaming_a_table_onto_an_active_siblings_name_is_rejected()
    {
        var (_, branch) = await SetupAsync();
        Assert.True((await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).IsSuccess);
        var t2 = (await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-2"))).Value!;

        var result = await Service().UpdateTableAsync(branch.Id, t2.Id, new UpdateBranchTableRequest("T-1"));

        Assert.Equal("store.table_name_taken", result.Failure!.Code);
    }

    [Fact]
    public async Task Reactivating_a_table_onto_a_taken_name_is_rejected()
    {
        var (_, branch) = await SetupAsync();
        var t1 = (await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).Value!;
        Assert.True((await Service().DeactivateTableAsync(branch.Id, t1.Id)).IsSuccess);
        // While t1 is inactive its name is unconstrained: a new active T-1 is fine.
        Assert.True((await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).IsSuccess);

        var result = await Service().ActivateTableAsync(branch.Id, t1.Id);

        Assert.Equal("store.table_name_taken", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task A_second_raw_active_table_row_with_the_same_name_violates_the_partial_unique_index()
    {
        var (_, branch) = await SetupAsync();
        Assert.True((await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).IsSuccess);

        // Service-bypassing insert: the partial unique index itself arbitrates
        // (provable on SQLite — filtered indexes are real there). The index
        // is on (BranchId, NormalizedName), so the raw row must carry the
        // normalized form the service would have written ("T-1" here);
        // leaving it at the entity default (empty) would not collide.
        _db.BranchTables.Add(new CoreKit.Store.Domain.BranchTable
        {
            Id = Guid.NewGuid(), BranchId = branch.Id, Name = "T-1",
            NormalizedName = "T-1", IsActive = true,
            CreatedAtUtc = _time.GetUtcNow().UtcDateTime
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Table_operations_for_a_foreign_branch_or_table_are_not_found()
    {
        var (_, branch) = await SetupAsync();
        var other = await SecondBranchAsync();
        var table = (await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).Value!;

        AssertNotFound(await Service().UpdateTableAsync(other.Id, table.Id, new UpdateBranchTableRequest("X")));
        AssertNotFound(await Service().DeactivateTableAsync(other.Id, table.Id));
        AssertNotFound(await Service().ActivateTableAsync(other.Id, table.Id));
        AssertNotFound(await Service().UpdateTableAsync(branch.Id, Guid.NewGuid(), new UpdateBranchTableRequest("X")));
        AssertNotFound(await Service().CreateTableAsync(Guid.NewGuid(), new CreateBranchTableRequest("X")));
        AssertNotFound(await Service().ListTablesAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Table_writes_require_the_fresh_manage_permission()
    {
        var (_, branch) = await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false, StorePermissionNames.Manage, StorePermissionNames.View);
        checker.FreshAllowed.Remove(StorePermissionNames.Manage);

        var result = await Service(checker).CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"));

        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
    }

    [Fact]
    public async Task Table_operations_are_blocked_for_a_suspended_tenant_and_a_throwing_checker()
    {
        var (tenantId, branch) = await SetupAsync();
        _tenantStatus.NonActive.Add(tenantId);
        var suspended = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"));
        Assert.Equal("store.tenant_suspended", suspended.Failure!.Code);

        _tenantStatus.NonActive.Remove(tenantId);
        _tenantStatus.ThrowOnCheck = true;
        var throwing = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"));
        Assert.Equal("store.tenant_suspended", throwing.Failure!.Code);
    }

    [Fact]
    public async Task Table_writes_on_a_closed_branch_are_invalid_transition_but_a_suspended_branch_stays_configurable()
    {
        var (_, branch) = await SetupAsync();
        var table = (await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).Value!;
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var onClosed = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-2"));
        Assert.Equal("store.invalid_transition", onClosed.Failure!.Code);
        Assert.Equal(409, onClosed.Failure.HttpStatus);
        var deactivateOnClosed = await Service().DeactivateTableAsync(branch.Id, table.Id);
        Assert.Equal("store.invalid_transition", deactivateOnClosed.Failure!.Code);
        // Reads still work on a Closed branch (the channels precedent).
        Assert.True((await Service().ListTablesAsync(branch.Id)).IsSuccess);

        var (_, branch2) = await SetupAsync();
        await CompletenessSeed.OpenBranchAsync(Service(), _entitlements, branch2.Id);
        Assert.True((await Service().SuspendBranchAsync(branch2.Id, new ChangeBranchStatusRequest())).IsSuccess);
        var onSuspended = await Service().CreateTableAsync(branch2.Id, new CreateBranchTableRequest("T-1"));
        Assert.True(onSuspended.IsSuccess, onSuspended.Failure?.Message);
    }

    [Fact]
    public async Task Each_table_mutation_writes_exactly_one_audit_row()
    {
        var (_, branch) = await SetupAsync();
        var table = (await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1"))).Value!;
        Assert.True((await Service().UpdateTableAsync(branch.Id, table.Id,
            new UpdateBranchTableRequest("T-1", Capacity: 6))).IsSuccess);
        Assert.True((await Service().DeactivateTableAsync(branch.Id, table.Id)).IsSuccess);
        Assert.True((await Service().ActivateTableAsync(branch.Id, table.Id)).IsSuccess);

        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.created"));
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.updated"));
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.deactivated"));
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.activated"));
        // A no-op update writes none.
        Assert.True((await Service().UpdateTableAsync(branch.Id, table.Id,
            new UpdateBranchTableRequest("T-1", Capacity: 6))).IsSuccess);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "table.updated"));
    }

    [Fact]
    public async Task A_takeaway_only_branch_with_zero_tables_lists_empty_and_validates_nothing()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.Takeaway, true);
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(false, true, false))).IsSuccess);

        var sections = await Service().ListSectionsAsync(branch.Id);
        var tables = await Service().ListTablesAsync(branch.Id);

        Assert.True(sections.IsSuccess);
        Assert.Empty(sections.Value!);
        Assert.True(tables.IsSuccess);
        Assert.Empty(tables.Value!);
    }

    [Fact]
    public async Task Table_create_validation_rejects_bad_capacity_and_overlong_notes()
    {
        var (_, branch) = await SetupAsync();

        var zeroCapacity = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1", Capacity: 0));
        Assert.Equal("store.validation", zeroCapacity.Failure!.Code);
        var hugeCapacity = await Service().CreateTableAsync(branch.Id, new CreateBranchTableRequest("T-1", Capacity: 101));
        Assert.Equal("store.validation", hugeCapacity.Failure!.Code);
        var overlongNotes = await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("T-1", Notes: new string('n', 501)));
        Assert.Equal("store.validation", overlongNotes.Failure!.Code);
        Assert.Empty((await Service().ListTablesAsync(branch.Id)).Value!);
    }
}
