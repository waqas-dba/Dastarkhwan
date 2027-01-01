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
/// ST-03 branch coverage (spec §G acceptance list): creation under the entitlement
/// gate (unconfigured ⇒ 403, limit reached ⇒ 409, unlimited, closed branches not
/// counted, downgrade over-limit flag), Code normalization/uniqueness/immutability,
/// the Main-branch rules (auto-main, atomic SetMain, successor-required guards),
/// the lifecycle graph, tenant/store isolation at both the service and DbContext
/// levels, contact override resolution, address/location validation, the T-3
/// suspended-tenant rule, and the concurrency 409 mapping on branch writes.
/// Same provider-selectable harness per test, mirroring StoreServiceTests (D-062);
/// the advisory lock is a no-op off PostgreSQL, so on SQLite lock-specific behaviour
/// is asserted through its service-level outcomes (counts, swap atomicity), while the
/// PostgreSQL mode executes the lock itself.
/// </summary>
public sealed class StoreBranchServiceTests : IDisposable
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

    public StoreBranchServiceTests()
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

    /// <summary>Registers the tenant, scripts the branch limit (null = unconfigured)
    /// and creates its store. The ambient tenant is left on the new tenant.</summary>
    private async Task<(Guid TenantId, StoreDto Store)> SetupAsync(decimal? branchLimit = 3, bool unlimited = false)
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        if (unlimited) _entitlements.ScriptNumeric("store.max_branches", null, unlimited: true);
        else if (branchLimit is not null) _entitlements.ScriptNumeric("store.max_branches", branchLimit);
        // Slugs are globally unique, so each tenant's store needs its own.
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess);
        return (tenantId, store.Value!);
    }

    private static CreateBranchRequest Branch(string name, string? code = null) => new(name, code);

    /// <summary>Full-replace branch update (the ST-03 PUT shape): every scalar is
    /// supplied; null contacts clear the branch's own copies.</summary>
    private static UpdateBranchRequest Update(string name, string? phone = null, string? whatsApp = null,
        string? email = null, string? timezone = null) => new(name, phone, whatsApp, email, timezone);

    private async Task<StoreBranchDto> CreateBranchAsync(string name, string? code = null)
    {
        var result = await Service().CreateBranchAsync(Branch(name, code));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return result.Value!;
    }

    [Fact]
    public async Task First_branch_becomes_main_with_defaults_applied()
    {
        await SetupAsync();
        var branch = await CreateBranchAsync("Main Branch");

        Assert.Equal("main-branch", branch.Code); // derived from the name when omitted (D-049)
        Assert.True(branch.IsMain);
        Assert.Equal(StoreBranchStatus.Draft, branch.Status);
        Assert.Equal("Asia/Karachi", branch.Timezone); // branch-level default (OD-04)
        Assert.False(branch.DineInEnabled);
        Assert.False(branch.TakeawayEnabled);
        Assert.False(branch.WhatsAppOrderingEnabled);
        Assert.Null(branch.Phone);
    }

    [Fact]
    public async Task Second_branch_is_not_main_and_the_list_orders_main_first_with_limit_metadata()
    {
        await SetupAsync(branchLimit: 3);
        var first = await CreateBranchAsync("Clifton");
        await CreateBranchAsync("DHA");

        var list = await Service().ListBranchesAsync(1, 20);
        Assert.True(list.IsSuccess);
        Assert.Equal(2, list.Value!.TotalCount);
        Assert.Equal(2, list.Value.BranchCount);
        Assert.Equal(3, list.Value.BranchLimit);
        Assert.False(list.Value.IsUnlimited);
        Assert.False(list.Value.IsOverLimit);
        Assert.Equal(first.Id, list.Value.Items[0].Id); // main first
    }

    [Fact]
    public async Task Code_is_normalized_and_unique_within_the_store()
    {
        await SetupAsync();
        var branch = await CreateBranchAsync("DHA Outlet", " DHA Phase 5! ");
        Assert.Equal("dha-phase-5", branch.Code);

        var duplicate = await Service().CreateBranchAsync(Branch("Another Outlet", "dha-phase-5"));
        Assert.False(duplicate.IsSuccess);
        Assert.Equal("store.branch_code_taken", duplicate.Failure!.Code);
        Assert.Equal(409, duplicate.Failure.HttpStatus);
    }

    [Fact]
    public async Task Codes_derived_from_equal_names_suffix_instead_of_colliding()
    {
        // OB-11: a derived code never blocks creation — the second
        // "Clifton" branch is clifton-2. Explicit duplicate codes still
        // refuse (Code_is_normalized_and_unique_within_the_store).
        await SetupAsync();
        await CreateBranchAsync("Clifton");
        var duplicate = await Service().CreateBranchAsync(Branch("Clifton"));
        Assert.True(duplicate.IsSuccess, duplicate.Failure?.Message);
        Assert.Equal("clifton-2", duplicate.Value!.Code);
    }

    [Fact]
    public async Task Renaming_a_branch_does_not_change_its_code()
    {
        await SetupAsync();
        var branch = await CreateBranchAsync("Clifton", "clifton-1");

        var renamed = await Service().UpdateBranchAsync(branch.Id, Update("Clifton Flagship"));
        Assert.True(renamed.IsSuccess);
        Assert.Equal("Clifton Flagship", renamed.Value!.Name);
        Assert.Equal("clifton-1", renamed.Value.Code); // Code is immutable in ST-03 (D-049)
    }

    [Fact]
    public async Task Create_branch_without_a_store_is_404()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric("store.max_branches", 3);

        var result = await Service().CreateBranchAsync(Branch("Nowhere"));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Unconfigured_entitlement_blocks_the_first_branch_as_not_entitled()
    {
        await SetupAsync(branchLimit: null); // plan carries no store.max_branches → fail closed at 0
        var result = await Service().CreateBranchAsync(Branch("Main"));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.branches_not_entitled", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task A_zero_configured_limit_is_also_not_entitled()
    {
        await SetupAsync(branchLimit: 0);
        var result = await Service().CreateBranchAsync(Branch("Main"));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.branches_not_entitled", result.Failure!.Code);
    }

    [Fact]
    public async Task Configured_limit_reached_blocks_creation_with_409()
    {
        await SetupAsync(branchLimit: 1);
        await CreateBranchAsync("Only Branch");

        var second = await Service().CreateBranchAsync(Branch("One Too Many"));
        Assert.False(second.IsSuccess);
        Assert.Equal("store.branch_limit_reached", second.Failure!.Code);
        Assert.Equal(409, second.Failure.HttpStatus);
    }

    [Fact]
    public async Task Unlimited_entitlement_allows_branches_and_reports_no_limit()
    {
        await SetupAsync(unlimited: true);
        await CreateBranchAsync("One");
        await CreateBranchAsync("Two");
        await CreateBranchAsync("Three");

        var list = await Service().ListBranchesAsync(1, 20);
        Assert.True(list.Value!.IsUnlimited);
        Assert.Null(list.Value.BranchLimit);
        Assert.False(list.Value.IsOverLimit);
    }

    [Fact]
    public async Task Closed_branches_do_not_count_toward_the_limit()
    {
        await SetupAsync(branchLimit: 1);
        var only = await CreateBranchAsync("First");
        Assert.True((await Service().CloseBranchAsync(only.Id, new ChangeBranchStatusRequest())).IsSuccess);

        // The slot is free again, and the replacement becomes Main.
        var replacement = await CreateBranchAsync("Replacement");
        Assert.True(replacement.IsMain);
    }

    [Fact]
    public async Task Downgrade_flags_over_limit_blocks_creation_and_leaves_existing_branches_untouched()
    {
        await SetupAsync(branchLimit: 2);
        var first = await CreateBranchAsync("One");
        await CreateBranchAsync("Two");

        _entitlements.ScriptNumeric("store.max_branches", 1); // plan downgraded
        var list = await Service().ListBranchesAsync(1, 20);
        Assert.True(list.Value!.IsOverLimit);
        Assert.Equal(2, list.Value.BranchCount);
        Assert.Equal(1, list.Value.BranchLimit);

        var third = await Service().CreateBranchAsync(Branch("Three"));
        Assert.False(third.IsSuccess);
        Assert.Equal("store.branch_limit_reached", third.Failure!.Code);

        // Existing branches are never deleted or force-closed by a downgrade (D-048).
        var update = await Service().UpdateBranchAsync(first.Id, Update("One Renamed"));
        Assert.True(update.IsSuccess);
    }

    [Fact]
    public async Task Cross_tenant_branch_access_is_404_and_lists_are_isolated()
    {
        var (tenantA, _) = await SetupAsync();
        var branchA = await CreateBranchAsync("A Branch");
        var (tenantB, _) = await SetupAsync();
        Assert.NotEqual(tenantA, tenantB);

        _tenant.Id = tenantB;
        var service = Service();
        var get = await service.GetBranchAsync(branchA.Id);
        Assert.False(get.IsSuccess);
        Assert.Equal("store.not_found", get.Failure!.Code);
        var update = await service.UpdateBranchAsync(branchA.Id, Update("Hijack"));
        Assert.False(update.IsSuccess);
        Assert.Equal("store.not_found", update.Failure!.Code);

        // Every other id-addressed operation answers the same uniform 404 (STR-SEC-006).
        Assert.Equal("store.not_found", (await service.SetMainBranchAsync(branchA.Id)).Failure!.Code);
        Assert.Equal("store.not_found", (await service.CloseBranchAsync(branchA.Id, new ChangeBranchStatusRequest())).Failure!.Code);
        Assert.Equal("store.not_found", (await service.UpdateBranchAddressAsync(branchA.Id,
            new UpdateBranchAddressRequest(new StoreBranchAddressDto(
                "PK", "Sindh", "Karachi South", "Karachi", null, "Street", null, null, null)))).Failure!.Code);
        Assert.Equal("store.not_found", (await service.UpdateBranchLocationAsync(branchA.Id,
            new UpdateBranchLocationRequest(24.86m, 67.0m))).Failure!.Code);

        var list = await service.ListBranchesAsync(1, 20);
        Assert.Equal(0, list.Value!.TotalCount);
    }

    [Fact]
    public async Task Branch_query_filter_hides_other_tenants_and_fails_closed_without_a_tenant()
    {
        var (tenantA, _) = await SetupAsync();
        await CreateBranchAsync("A Branch");
        var (tenantB, _) = await SetupAsync();

        _tenant.Id = tenantA;
        Assert.Single(await _db.Branches.ToListAsync());
        _tenant.Id = tenantB;
        Assert.Empty(await _db.Branches.ToListAsync());
        _tenant.Id = null;
        Assert.Empty(await _db.Branches.ToListAsync()); // fail closed, never all rows
    }

    [Fact]
    public async Task SetMain_swaps_atomically_is_idempotent_and_rejects_a_closed_target()
    {
        await SetupAsync();
        var a = await CreateBranchAsync("Alpha");
        var b = await CreateBranchAsync("Beta");

        var swapped = await Service().SetMainBranchAsync(b.Id);
        Assert.True(swapped.IsSuccess);
        Assert.True(swapped.Value!.IsMain);
        var aAfter = await Service().GetBranchAsync(a.Id);
        Assert.False(aAfter.Value!.IsMain);

        // Re-designating the current Main is a no-op success, not an error.
        var repeat = await Service().SetMainBranchAsync(b.Id);
        Assert.True(repeat.IsSuccess);
        Assert.True(repeat.Value!.IsMain);

        // Close the demoted branch, then it can no longer become Main.
        Assert.True((await Service().CloseBranchAsync(a.Id, new ChangeBranchStatusRequest())).IsSuccess);
        var closedTarget = await Service().SetMainBranchAsync(a.Id);
        Assert.False(closedTarget.IsSuccess);
        Assert.Equal("store.invalid_transition", closedTarget.Failure!.Code);

        var operations = await _db.AuditLogs.IgnoreQueryFilters().Select(x => x.Operation).ToListAsync();
        Assert.Equal(2, operations.Count(x => x == "branch.created")); // exactly one per mutation (STR-DB-003)
        Assert.Equal(1, operations.Count(x => x == "branch.main_changed")); // the idempotent repeat wrote none
    }

    [Fact]
    public async Task Suspending_or_closing_the_main_requires_a_designated_successor()
    {
        await SetupAsync();
        var main = await CreateBranchAsync("Main");
        var other = await CreateBranchAsync("Other");

        // Activate the Main first: from Draft the lifecycle graph alone would block
        // a suspend, so only an Active Main isolates the successor rule itself.
        await CompletenessSeed.OpenBranchAsync(Service(), _entitlements, main.Id);

        var suspend = await Service().SuspendBranchAsync(main.Id, new ChangeBranchStatusRequest());
        Assert.False(suspend.IsSuccess);
        Assert.Equal("store.invalid_transition", suspend.Failure!.Code);
        var close = await Service().CloseBranchAsync(main.Id, new ChangeBranchStatusRequest());
        Assert.False(close.IsSuccess);
        Assert.Equal("store.invalid_transition", close.Failure!.Code);

        Assert.True((await Service().SetMainBranchAsync(other.Id)).IsSuccess);
        Assert.True((await Service().CloseBranchAsync(main.Id, new ChangeBranchStatusRequest())).IsSuccess);
    }

    [Fact]
    public async Task Closing_the_only_branch_clears_its_main_flag()
    {
        var (tenantId, _) = await SetupAsync();
        var only = await CreateBranchAsync("Only");

        var closed = await Service().CloseBranchAsync(only.Id, new ChangeBranchStatusRequest());
        Assert.True(closed.IsSuccess);
        Assert.False(closed.Value!.IsMain);
        Assert.Equal(StoreBranchStatus.Closed, closed.Value.Status);

        var resolver = new StoreResolver(_db);
        Assert.Null(await resolver.GetMainBranchAsync(tenantId));
    }

    [Fact]
    public async Task Branch_lifecycle_follows_the_validated_graph()
    {
        await SetupAsync();
        var branch = await CreateBranchAsync("Lifecycle");
        var service = Service();
        var request = new ChangeBranchStatusRequest("note");

        var invalid = await service.SuspendBranchAsync(branch.Id, request); // Draft cannot suspend
        Assert.False(invalid.IsSuccess);
        Assert.Equal("store.invalid_transition", invalid.Failure!.Code);

        await CompletenessSeed.CompleteBranchAsync(service, _entitlements, branch.Id);
        Assert.Equal(StoreBranchStatus.Active, (await service.ActivateBranchAsync(branch.Id, request)).Value!.Status);
        Assert.Equal(StoreBranchStatus.Suspended, (await service.SuspendBranchAsync(branch.Id, request)).Value!.Status);
        Assert.Equal(StoreBranchStatus.Active, (await service.ReactivateBranchAsync(branch.Id, request)).Value!.Status);
        Assert.Equal(StoreBranchStatus.Closed, (await service.CloseBranchAsync(branch.Id, request)).Value!.Status);

        var reopen = await service.ActivateBranchAsync(branch.Id, request); // Closed is terminal
        Assert.False(reopen.IsSuccess);
        Assert.Equal("store.invalid_transition", reopen.Failure!.Code);
    }

    [Fact]
    public async Task Draft_activation_enforces_current_limit_and_usage_counts_non_closed()
    {
        var (tenantId, _) = await SetupAsync(branchLimit: 2);
        var first = await CreateBranchAsync("One");
        var second = await CreateBranchAsync("Two");
        var service = Service();
        await CompletenessSeed.OpenBranchAsync(service, _entitlements, first.Id);
        await CompletenessSeed.CompleteBranchAsync(service, _entitlements, second.Id);

        // Downgrade to 1: the Active branch is grandfathered, but
        // opening the Draft is an addition over the current limit.
        _entitlements.ScriptNumeric("store.max_branches", 1);
        service = Service(); // fresh gate reads the downgraded limit
        var refused = await service.ActivateBranchAsync(second.Id,
            new ChangeBranchStatusRequest());
        Assert.False(refused.IsSuccess);
        Assert.Equal("store.branch_limit_reached", refused.Failure!.Code);
        Assert.Equal(StoreBranchStatus.Draft,
            (await service.GetBranchAsync(second.Id)).Value!.Status);
        Assert.Equal(StoreBranchStatus.Active,
            (await service.GetBranchAsync(first.Id)).Value!.Status);

        // Downgrade impact usage counts non-Closed (Active+Draft),
        // matching the creation gate — not Active alone.
        var usage = await new StoreResolver(_db).GetUsageAsync(tenantId);
        Assert.Equal(2, usage!.ActiveBranches);

        // Suspended->Active return is not gated by the limit.
        Assert.True((await service.SetMainBranchAsync(second.Id)).IsSuccess);
        Assert.True((await service.SuspendBranchAsync(first.Id,
            new ChangeBranchStatusRequest())).IsSuccess);
        var back = await service.ReactivateBranchAsync(first.Id,
            new ChangeBranchStatusRequest());
        Assert.True(back.IsSuccess, back.Failure?.Message);
    }

    [Fact]
    public async Task Suspend_then_draft_activate_then_reactivate_cannot_bypass_limit()
    {
        var (tenantId, _) = await SetupAsync(branchLimit: 2);
        var first = await CreateBranchAsync("One");
        var second = await CreateBranchAsync("Two");
        var service = Service();
        await CompletenessSeed.OpenBranchAsync(service, _entitlements, first.Id);
        await CompletenessSeed.CompleteBranchAsync(service, _entitlements, second.Id);

        // Downgrade to 1, then try the bypass: suspend the Active
        // branch to free its slot, open the Draft, reactivate.
        // The Draft gate counts non-Closed others (the Suspended
        // branch included), matching creation/usage.
        _entitlements.ScriptNumeric("store.max_branches", 1);
        service = Service();
        Assert.True((await service.SetMainBranchAsync(second.Id)).IsSuccess);
        Assert.True((await service.SuspendBranchAsync(first.Id,
            new ChangeBranchStatusRequest())).IsSuccess);
        var refused = await service.ActivateBranchAsync(second.Id,
            new ChangeBranchStatusRequest());
        Assert.False(refused.IsSuccess);
        Assert.Equal("store.branch_limit_reached", refused.Failure!.Code);
        Assert.Equal(StoreBranchStatus.Draft,
            (await service.GetBranchAsync(second.Id)).Value!.Status);

        // Reactivating the suspended branch still works, and only
        // one branch is Active — never two over the limit.
        var back = await service.ReactivateBranchAsync(first.Id,
            new ChangeBranchStatusRequest());
        Assert.True(back.IsSuccess, back.Failure?.Message);
        Assert.Equal(StoreBranchStatus.Active,
            (await service.GetBranchAsync(first.Id)).Value!.Status);
        Assert.Equal(2, (await new StoreResolver(_db).GetUsageAsync(tenantId))!
            .ActiveBranches);

        // Closing the other branch frees the slot for real.
        Assert.True((await service.CloseBranchAsync(first.Id,
            new ChangeBranchStatusRequest())).IsSuccess);
        var opened = await service.ActivateBranchAsync(second.Id,
            new ChangeBranchStatusRequest());
        Assert.True(opened.IsSuccess, opened.Failure?.Message);
        Assert.Equal(StoreBranchStatus.Active, opened.Value!.Status);
    }

    [Fact]
    public async Task Branch_writes_are_blocked_once_the_store_is_closed_but_reads_still_work()
    {
        await SetupAsync();
        var branch = await CreateBranchAsync("Branch");
        var service = Service();
        Assert.True((await service.CloseAsync(new ChangeStoreStatusRequest("done"))).IsSuccess);

        var create = await service.CreateBranchAsync(Branch("Too Late"));
        Assert.False(create.IsSuccess);
        Assert.Equal("store.invalid_transition", create.Failure!.Code);
        var update = await service.UpdateBranchAsync(branch.Id, Update("Nope"));
        Assert.False(update.IsSuccess);
        Assert.Equal("store.invalid_transition", update.Failure!.Code);
        Assert.True((await service.GetBranchAsync(branch.Id)).IsSuccess);
    }

    [Fact]
    public async Task Address_and_location_updates_validate_their_inputs()
    {
        await SetupAsync();
        var branch = await CreateBranchAsync("Located");
        var service = Service();

        // STR-FR-010 required set: country, province, district, city, street.
        var noCity = await service.UpdateBranchAddressAsync(branch.Id, new UpdateBranchAddressRequest(
            new StoreBranchAddressDto("PK", "Sindh", "Karachi South", " ", null, "Main Boulevard", null, null, null)));
        Assert.False(noCity.IsSuccess);
        Assert.Equal("store.validation", noCity.Failure!.Code);

        var noDistrict = await service.UpdateBranchAddressAsync(branch.Id, new UpdateBranchAddressRequest(
            new StoreBranchAddressDto("PK", "Sindh", null, "Karachi", null, "Main Boulevard", null, null, null)));
        Assert.False(noDistrict.IsSuccess);
        Assert.Equal("store.validation", noDistrict.Failure!.Code);

        var saved = await service.UpdateBranchAddressAsync(branch.Id, new UpdateBranchAddressRequest(
            new StoreBranchAddressDto("pk", "Sindh", "Karachi South", "Karachi", "Clifton",
                "Khayaban-e-Ittehad", "Plot 12-C", "Near the park", null))); // postal code optional in Pakistan
        Assert.True(saved.IsSuccess);
        Assert.Equal("PK", saved.Value!.Address.Country); // case-insensitive input, stored canonical
        Assert.Equal("Karachi", saved.Value.Address.City);
        Assert.Null(saved.Value.Address.PostalCode);

        var badLatitude = await service.UpdateBranchLocationAsync(branch.Id,
            new UpdateBranchLocationRequest(91m, 67.0011m));
        Assert.False(badLatitude.IsSuccess);
        Assert.Equal("store.validation", badLatitude.Failure!.Code);

        var unpaired = await service.UpdateBranchLocationAsync(branch.Id,
            new UpdateBranchLocationRequest(null, 67.0011m));
        Assert.False(unpaired.IsSuccess);
        Assert.Equal("store.validation", unpaired.Failure!.Code);

        var placeholder = await service.UpdateBranchLocationAsync(branch.Id,
            new UpdateBranchLocationRequest(0m, 0m)); // the (0,0) "no fix" placeholder (STR-FR-011)
        Assert.False(placeholder.IsSuccess);
        Assert.Equal("store.validation", placeholder.Failure!.Code);

        var located = await service.UpdateBranchLocationAsync(branch.Id,
            new UpdateBranchLocationRequest(24.8608m, 67.0011m));
        Assert.True(located.IsSuccess);
        Assert.Equal(24.8608m, located.Value!.Latitude);
        Assert.Equal(67.0011m, located.Value.Longitude);
    }

    [Fact]
    public async Task Branch_timezone_must_be_a_real_zone_and_a_blank_one_resets_to_the_default()
    {
        await SetupAsync();
        var branch = await CreateBranchAsync("Zoned");
        var service = Service();

        var bogus = await service.UpdateBranchAsync(branch.Id, Update("Zoned", timezone: "Mars/Olympus_Mons"));
        Assert.False(bogus.IsSuccess);
        Assert.Equal("store.validation", bogus.Failure!.Code);

        var moved = await service.UpdateBranchAsync(branch.Id, Update("Zoned", timezone: "Asia/Dubai"));
        Assert.True(moved.IsSuccess);
        Assert.Equal("Asia/Dubai", moved.Value!.Timezone);

        // Full replace: an omitted timezone falls back to the platform default.
        var reset = await service.UpdateBranchAsync(branch.Id, Update("Zoned 2"));
        Assert.True(reset.IsSuccess);
        Assert.Equal("Asia/Karachi", reset.Value!.Timezone);
    }

    [Fact]
    public async Task Contact_overrides_are_own_copies_with_no_store_fallback_C_A07()
    {
        await SetupAsync();
        var service = Service();
        Assert.True((await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, "+92 300 1111111", "+92 300 2222222", null, null,
            "PKR", "en-PK", true))).IsSuccess);

        // C-A07: no override stored, and NO store fallback — resolved echoes
        // the branch's own (empty) copies.
        var branch = await CreateBranchAsync("Contacts");
        Assert.Null(branch.Phone);
        Assert.Null(branch.ResolvedPhone);
        Assert.Null(branch.ResolvedWhatsAppNumber);

        var overridden = await service.UpdateBranchAsync(branch.Id, Update("Contacts", phone: "+92 321 9999999"));
        Assert.Equal("+92 321 9999999", overridden.Value!.Phone);
        Assert.Equal("+92 321 9999999", overridden.Value.ResolvedPhone);
        Assert.Null(overridden.Value.ResolvedWhatsAppNumber); // unset channel stays unset (C-A07)

        // Clearing the override leaves it unset — never inherited (C-A07).
        var cleared = await service.UpdateBranchAsync(branch.Id, Update("Contacts"));
        Assert.Null(cleared.Value!.Phone);
        Assert.Null(cleared.Value.ResolvedPhone);
    }

    [Fact]
    public async Task A_concurrent_branch_edit_surfaces_as_409_not_an_exception()
    {
        await SetupAsync();
        var branch = await CreateBranchAsync("Contended");

        using (var other = new StoreDbContext(_options, _tenant))
        {
            var row = await other.Branches.FirstAsync(x => x.Id == branch.Id);
            row.Name = "Concurrent Winner";
            row.ConcurrencyStamp = Guid.NewGuid();
            await other.SaveChangesAsync();
        }

        var result = await Service().UpdateBranchAsync(branch.Id, Update("Losing Edit"));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.concurrency_conflict", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task A_non_active_tenant_fails_closed_on_store_and_branch_operations()
    {
        var (tenantId, _) = await SetupAsync();
        var branch = await CreateBranchAsync("Branch");
        _tenantStatus.NonActive.Add(tenantId); // tenant suspended platform-side (T-3)
        var service = Service();

        var create = await service.CreateBranchAsync(Branch("Blocked"));
        Assert.False(create.IsSuccess);
        Assert.Equal("store.tenant_suspended", create.Failure!.Code);
        Assert.Equal(403, create.Failure.HttpStatus);
        Assert.Equal("store.tenant_suspended", (await service.GetBranchAsync(branch.Id)).Failure!.Code);
        Assert.Equal("store.tenant_suspended", (await service.ListBranchesAsync(1, 20)).Failure!.Code);
        Assert.Equal("store.tenant_suspended", (await service.GetCurrentStoreAsync()).Failure!.Code);

        // A status source that cannot answer fails closed the same way.
        _tenantStatus.NonActive.Remove(tenantId);
        _tenantStatus.ThrowOnCheck = true;
        Assert.Equal("store.tenant_suspended", (await Service().CreateBranchAsync(Branch("Blocked"))).Failure!.Code);
    }

    [Fact]
    public async Task Branch_writes_require_the_fresh_manage_permission_reads_require_view()
    {
        await SetupAsync();
        var branch = await CreateBranchAsync("Guarded");

        var viewOnly = new FakeStorePermissionChecker(allowed: new[] { "store.view" });
        var denied = await Service(viewOnly).CreateBranchAsync(Branch("Nope"));
        Assert.False(denied.IsSuccess);
        Assert.Equal("store.forbidden", denied.Failure!.Code);
        Assert.True((await Service(viewOnly).ListBranchesAsync(1, 20)).IsSuccess);
        Assert.True((await Service(viewOnly).GetBranchAsync(branch.Id)).IsSuccess);

        // Standard check grants manage but the FRESH check does not: writes re-check
        // against current authority, so the write is denied (D-048 fresh-guard rule).
        var stale = new FakeStorePermissionChecker(allowed: new[] { "store.view", "store.manage" });
        stale.FreshAllowed.Remove("store.manage");
        var staleDenied = await Service(stale).UpdateBranchAsync(branch.Id, Update("Stale"));
        Assert.False(staleDenied.IsSuccess);
        Assert.Equal("store.forbidden", staleDenied.Failure!.Code);
        Assert.Contains("store.manage", stale.FreshChecks);
    }

    [Fact]
    public async Task A_reserved_code_is_rejected_like_a_reserved_slug()
    {
        await SetupAsync();
        var result = await Service().CreateBranchAsync(Branch("Admin Office", "admin"));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.branch_code_reserved", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Create_branch_fails_closed_when_the_entitlement_reader_is_unavailable()
    {
        await SetupAsync();
        _entitlements.ThrowOnRead = true; // Subscription cannot answer (STR-INT-004)

        var result = await Service().CreateBranchAsync(Branch("Main"));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.branches_not_entitled", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Equal(0, await _db.Branches.IgnoreQueryFilters().CountAsync()); // no partial state
    }

    [Fact]
    public async Task Create_branch_validates_an_asserted_address_and_marker()
    {
        await SetupAsync();
        var service = Service();

        var noDistrict = await service.CreateBranchAsync(new CreateBranchRequest("Bad Address",
            Address: new StoreBranchAddressDto("PK", "Sindh", null, "Karachi", null, "Street", null, null, null)));
        Assert.False(noDistrict.IsSuccess);
        Assert.Equal("store.validation", noDistrict.Failure!.Code);

        var placeholder = await service.CreateBranchAsync(new CreateBranchRequest("No Fix",
            Latitude: 0m, Longitude: 0m));
        Assert.False(placeholder.IsSuccess);
        Assert.Equal("store.validation", placeholder.Failure!.Code);

        var located = await service.CreateBranchAsync(new CreateBranchRequest("Located",
            Address: new StoreBranchAddressDto("PK", "Sindh", "Karachi South", "Karachi", "Clifton",
                "Khayaban-e-Ittehad", null, null, "75600"),
            Latitude: 24.8608m, Longitude: 67.0011m));
        Assert.True(located.IsSuccess);
        Assert.Equal("Karachi", located.Value!.Address.City);
        Assert.Equal("75600", located.Value.Address.PostalCode);
        Assert.Equal(24.8608m, located.Value.Latitude);
    }

    [Fact]
    public async Task Resolver_reads_branches_by_explicit_tenant_only()
    {
        var (tenantId, store) = await SetupAsync();
        var main = await CreateBranchAsync("Main");
        await CreateBranchAsync("Second");
        var resolver = new StoreResolver(_db);

        var mainSummary = await resolver.GetMainBranchAsync(tenantId);
        Assert.NotNull(mainSummary);
        Assert.Equal(main.Id, mainSummary!.BranchId);
        Assert.Equal(store.Id, mainSummary.StoreId);
        Assert.True(mainSummary.IsMain);

        var all = await resolver.ListBranchesAsync(tenantId);
        Assert.Equal(2, all.Count);
        Assert.Equal(main.Id, all[0].BranchId); // main first

        var stranger = Guid.NewGuid();
        Assert.Null(await resolver.GetBranchAsync(stranger, main.Id));
        Assert.Null(await resolver.GetMainBranchAsync(stranger));
        Assert.Empty(await resolver.ListBranchesAsync(stranger));
    }

    [Fact]
    public async Task Branch_summaries_are_readable_by_catalog_view_without_store_view()
    {
        // B6: a catalog-only manager gets branch chips (identity only);
        // the full branch list stays store.view.
        await SetupAsync();
        var main = await CreateBranchAsync("Main");
        await CreateBranchAsync("Second");

        var catalogOnly = Service(new FakeStorePermissionChecker(allowed: new[] { "catalog.view" }));
        var summaries = await catalogOnly.ListBranchSummariesAsync();
        Assert.True(summaries.IsSuccess, summaries.Failure?.Code);
        Assert.Equal(2, summaries.Value!.Count);
        Assert.Equal(main.Id, summaries.Value[0].Id);
        Assert.Equal("Main", summaries.Value[0].Name);
        Assert.True(summaries.Value[0].IsMain);

        var full = await catalogOnly.ListBranchesAsync(1, 20);
        Assert.False(full.IsSuccess);
        Assert.Equal("store.forbidden", full.Failure!.Code);

        var denied = await Service(new FakeStorePermissionChecker()).ListBranchSummariesAsync();
        Assert.False(denied.IsSuccess);
        Assert.Equal("store.forbidden", denied.Failure!.Code);
    }
}
