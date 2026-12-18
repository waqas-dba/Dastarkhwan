using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-06 service coverage (spec §G acceptance list, §C.8 H-group): the weekly
/// schedule and special-date override writes (full-replace PUT semantics, the
/// validation rules of spec §D.12 workflow 8 — no zero-length intervals, no
/// overlaps after overnight normalization including the next-day spill check,
/// the four-interval cap), the audit discipline (one row per actual change, an
/// identical replace is a no-op), the branch-write guard discipline applied to
/// hours (fresh store.manage, T-3, Closed-store freeze, Closed branch, foreign
/// branch not found), and the IStoreAvailability verdict composition (lifecycle
/// first, tenant status composed, checker failure fails closed).
/// Same provider-selectable harness per test (TestDb, D-062), mirroring StoreBranchServiceTests.
/// </summary>
public sealed class StoreHoursServiceTests : IDisposable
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
    private readonly FakeDeliveryService _delivery = new();

    public StoreHoursServiceTests()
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

    private IStoreAvailability Availability(StoreEntitlementGate? gate = null) => new StoreResolver(_db, _tenantStatus, gate, delivery: _delivery);

    /// <summary>A gate over the shared fake reader, freshly built per call site:
    /// gate memoisation is per instance, so a test that re-scripts the reader
    /// MUST build a new gate (and resolver) to observe the new answer (ST-07).</summary>
    private StoreEntitlementGate Gate() => new(_entitlements);

    /// <summary>Registers a tenant, scripts a branch limit and creates its store
    /// with one Draft branch. The ambient tenant is left on the new tenant.</summary>
    private async Task<(Guid TenantId, StoreBranchDto Branch)> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric("store.max_branches", 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        return (tenantId, branch.Value!);
    }

    private async Task ActivateStoreAndBranchAsync(StoreBranchDto branch)
    {
        var service = Service();
        Assert.True((await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, null, null, null, null, "PKR", "en-PK", true,
            StoreBusinessType.Restaurant))).IsSuccess);
        await CompletenessSeed.OpenShopAsync(service, _entitlements, branch.Id);
    }

    private static BranchHoursIntervalDto Iv(int openH, int openM, int closeH, int closeM)
        => new(new TimeOnly(openH, openM), new TimeOnly(closeH, closeM));

    private static BranchDayHoursDto Day(DayOfWeek day, params BranchHoursIntervalDto[] intervals)
        => new(day, intervals);

    private static UpdateBranchHoursRequest Week(params BranchDayHoursDto[] days) => new(days);

    private async Task<int> AuditCountAsync(Guid branchId, string operation)
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.BranchId == branchId && x.Operation == operation);

    // ------------------------------------------------------------------ weekly

    [Fact]
    public async Task Weekly_hours_roundtrip_and_audit_once_per_change()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        var week = Week(
            Day(DayOfWeek.Monday, Iv(9, 0, 17, 0)), Day(DayOfWeek.Tuesday, Iv(9, 0, 17, 0)),
            Day(DayOfWeek.Saturday, Iv(10, 0, 14, 0), Iv(18, 0, 23, 0)));

        var put = await service.UpdateBranchHoursAsync(branch.Id, week);
        Assert.True(put.IsSuccess, put.Failure?.Message);
        Assert.Equal("Asia/Karachi", put.Value!.Timezone);
        Assert.Equal(3, put.Value.Weekly.Count);
        var saturday = Assert.Single(put.Value.Weekly, d => d.Day == DayOfWeek.Saturday);
        Assert.Equal(new[] { Iv(10, 0, 14, 0), Iv(18, 0, 23, 0) }, saturday.Intervals);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "branch.hours_updated"));

        // An identical replace changes nothing: no write, no second audit row.
        Assert.True((await service.UpdateBranchHoursAsync(branch.Id, week)).IsSuccess);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "branch.hours_updated"));

        // A changed replace lands and audits again; omitted days become closed.
        var changed = await service.UpdateBranchHoursAsync(branch.Id, Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))));
        Assert.True(changed.IsSuccess);
        Assert.Single(changed.Value!.Weekly);
        Assert.Equal(2, await AuditCountAsync(branch.Id, "branch.hours_updated"));
    }

    [Fact]
    public async Task Weekly_hours_reject_invalid_interval_sets()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();

        // Zero-length interval: no 24-hour encoding exists (D-050).
        var zero = await service.UpdateBranchHoursAsync(branch.Id, Week(Day(DayOfWeek.Monday, Iv(9, 0, 9, 0))));
        Assert.Equal("store.validation", zero.Failure!.Code);
        // Overlapping intervals on one day.
        var overlap = await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 13, 0), Iv(12, 0, 17, 0))));
        Assert.Equal("store.validation", overlap.Failure!.Code);
        // Two intervals starting at the same time.
        var sameStart = await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 12, 0), Iv(9, 0, 17, 0))));
        Assert.Equal("store.validation", sameStart.Failure!.Code);
        // Five intervals exceed the per-day cap.
        var tooMany = await service.UpdateBranchHoursAsync(branch.Id, Week(Day(DayOfWeek.Monday,
            Iv(6, 0, 7, 0), Iv(8, 0, 9, 0), Iv(10, 0, 11, 0), Iv(12, 0, 13, 0), Iv(14, 0, 15, 0))));
        Assert.Equal("store.validation", tooMany.Failure!.Code);
        // The same weekday listed twice.
        var dupDay = await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 12, 0)), Day(DayOfWeek.Monday, Iv(13, 0, 17, 0))));
        Assert.Equal("store.validation", dupDay.Failure!.Code);
        Assert.Equal(400, dupDay.Failure.HttpStatus);
        // Nothing was ever written — no rows, and no audit rows either.
        var read = await service.GetBranchHoursAsync(branch.Id);
        Assert.Empty(read.Value!.Weekly);
        Assert.Equal(0, await AuditCountAsync(branch.Id, "branch.hours_updated"));
    }

    [Fact]
    public async Task An_empty_weekly_put_is_valid_and_means_closed_all_week()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        Assert.True((await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))))).IsSuccess);
        var emptied = await service.UpdateBranchHoursAsync(branch.Id, Week());
        Assert.True(emptied.IsSuccess, emptied.Failure?.Message);
        Assert.Empty(emptied.Value!.Weekly);
    }

    [Fact]
    public async Task Hours_writes_use_the_fresh_permission_check()
    {
        var (_, branch) = await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: true);
        Assert.True((await Service(checker).UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))))).IsSuccess);
        // The write's authority came through the FRESH (cache-bypassing) check.
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
    }

    [Fact]
    public async Task Weekly_hours_reject_an_undefined_weekday()
    {
        var (_, branch) = await SetupAsync();
        // A numeric enum value off the wire: (DayOfWeek)99 is not a weekday, and
        // must answer store.validation — never reach the database check
        // constraint as an unmapped 500 (independent-review P2-2).
        var bad = await Service().UpdateBranchHoursAsync(branch.Id,
            Week(Day((DayOfWeek)99, Iv(9, 0, 17, 0))));
        Assert.Equal("store.validation", bad.Failure!.Code);
    }

    [Fact]
    public async Task Special_hours_may_not_collide_with_neighbouring_spill()
    {
        // Cross-set spill consistency (independent-review P2-1): the no-overlap
        // rule applies to EFFECTIVE sets, so special dates are checked against
        // the weekly spill on both sides, and weekly replaces against stored
        // specials. December 2026: the 11th is a Friday, the 12th a Saturday.
        var (_, branch) = await SetupAsync();
        var service = Service();
        var friday = new DateOnly(2026, 12, 11);
        var saturday = new DateOnly(2026, 12, 12);

        Assert.True((await service.UpdateBranchHoursAsync(branch.Id, Week(
            Day(DayOfWeek.Friday, Iv(18, 0, 2, 0)), Day(DayOfWeek.Saturday, Iv(10, 0, 14, 0))))).IsSuccess);
        // (a) Friday's weekly spill occupies Saturday until 02:00 — a special
        // Saturday set opening 01:00 collides with it.
        var intoSpill = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(saturday, false, new[] { Iv(1, 0, 5, 0) }));
        Assert.Equal("store.validation", intoSpill.Failure!.Code);
        // (c) Opening at 03:00, after the spill closes, is fine.
        Assert.True((await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(saturday, false, new[] { Iv(3, 0, 5, 0) }))).IsSuccess);
        // Re-shape the week (no Friday overnight; Saturday opens 01:00) and
        // clear the Saturday special back to the weekly set.
        Assert.True((await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Saturday, Iv(1, 0, 5, 0))))).IsSuccess);
        Assert.True((await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(saturday, false, Array.Empty<BranchHoursIntervalDto>()))).IsSuccess);
        // (b) A special Friday overnight (20:00–03:00) would spill into the
        // weekly Saturday 01:00 opening — rejected from the other direction.
        var outOfSpill = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(friday, false, new[] { Iv(20, 0, 3, 0) }));
        Assert.Equal("store.validation", outOfSpill.Failure!.Code);
    }

    [Fact]
    public async Task Overnight_spill_may_not_overlap_the_next_days_early_interval()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        // Friday 18:00–02:00 occupies Saturday until 02:00 — a 01:00 Saturday
        // opening overlaps the spill and is rejected...
        var clash = await service.UpdateBranchHoursAsync(branch.Id, Week(
            Day(DayOfWeek.Friday, Iv(18, 0, 2, 0)), Day(DayOfWeek.Saturday, Iv(1, 0, 5, 0))));
        Assert.Equal("store.validation", clash.Failure!.Code);
        // ...while a Saturday opening at the spill's close (02:00) or later is fine.
        var ok = await service.UpdateBranchHoursAsync(branch.Id, Week(
            Day(DayOfWeek.Friday, Iv(18, 0, 2, 0)), Day(DayOfWeek.Saturday, Iv(10, 0, 14, 0))));
        Assert.True(ok.IsSuccess, ok.Failure?.Message);
    }

    // ----------------------------------------------------------------- special

    [Fact]
    public async Task Special_hours_marker_intervals_and_clear_roundtrip()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        var eid = new DateOnly(2026, 12, 25);

        // The closed-all-day marker, with its operator reason.
        var marker = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(eid, true, Array.Empty<BranchHoursIntervalDto>(), "Eid"));
        Assert.True(marker.IsSuccess, marker.Failure?.Message);
        var entry = Assert.Single(marker.Value!.SpecialDates);
        Assert.True(entry.IsClosed);
        Assert.Equal("Eid", entry.Reason);
        Assert.Equal(1, await AuditCountAsync(branch.Id, "branch.special_hours_updated"));

        // Replaced by a two-interval Ramadan-style set for another date.
        var ramadan = new DateOnly(2027, 2, 18);
        var set = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(ramadan, false, new[] { Iv(5, 0, 6, 30), Iv(18, 0, 23, 0) }, "Ramadan"));
        Assert.True(set.IsSuccess, set.Failure?.Message);
        Assert.Equal(2, set.Value!.SpecialDates.Count);

        // An identical re-PUT of the marker changes nothing: no second audit row.
        Assert.True((await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(eid, true, Array.Empty<BranchHoursIntervalDto>(), "Eid"))).IsSuccess);
        Assert.Equal(2, await AuditCountAsync(branch.Id, "branch.special_hours_updated"));

        // Clearing (not closed, no intervals) removes the override entirely.
        var cleared = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(eid, false, Array.Empty<BranchHoursIntervalDto>()));
        Assert.True(cleared.IsSuccess);
        Assert.DoesNotContain(cleared.Value!.SpecialDates, d => d.Date == eid);

        // Clearing a date that has no override is a successful no-op.
        var noopClear = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(new DateOnly(2026, 12, 31), false, Array.Empty<BranchHoursIntervalDto>()));
        Assert.True(noopClear.IsSuccess);
    }

    [Fact]
    public async Task Delete_special_hours_removes_the_override_idempotently()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        var eid = new DateOnly(2026, 12, 25);
        Assert.True((await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(eid, true, Array.Empty<BranchHoursIntervalDto>(), "Eid"))).IsSuccess);

        // DELETE removes the marker and answers the full hours picture.
        var deleted = await service.DeleteBranchSpecialHoursAsync(branch.Id, eid);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        Assert.DoesNotContain(deleted.Value!.SpecialDates, d => d.Date == eid);
        // One audit row for the set, one for the removal.
        Assert.Equal(2, await AuditCountAsync(branch.Id, "branch.special_hours_updated"));

        // Idempotent: deleting again (or a date that never had an
        // override) succeeds unchanged, with no further audit row.
        Assert.True((await service.DeleteBranchSpecialHoursAsync(branch.Id, eid)).IsSuccess);
        Assert.True((await service.DeleteBranchSpecialHoursAsync(
            branch.Id, new DateOnly(2026, 12, 31))).IsSuccess);
        Assert.Equal(2, await AuditCountAsync(branch.Id, "branch.special_hours_updated"));

        // Same write window as the PUT: a deep-past date is refused.
        var past = await service.DeleteBranchSpecialHoursAsync(branch.Id, new DateOnly(2026, 11, 1));
        Assert.False(past.IsSuccess);
        Assert.Equal("store.validation", past.Failure!.Code);

        // Same fresh store.manage gate as the PUT: a viewer cannot delete.
        var viewOnly = new FakeStorePermissionChecker(allowed: new[] { StorePermissionNames.View });
        var denied = await Service(viewOnly).DeleteBranchSpecialHoursAsync(branch.Id, eid);
        Assert.False(denied.IsSuccess);
    }

    [Fact]
    public async Task Special_hours_reject_contradictory_and_invalid_sets()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        var date = new DateOnly(2026, 12, 25);
        // A closed marker WITH intervals is a contradiction (A1: marker OR set).
        var both = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(date, true, new[] { Iv(9, 0, 17, 0) }));
        Assert.Equal("store.validation", both.Failure!.Code);
        // Overlapping intervals inside the set.
        var overlap = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(date, false, new[] { Iv(9, 0, 13, 0), Iv(12, 0, 17, 0) }));
        Assert.Equal("store.validation", overlap.Failure!.Code);
        // An over-long reason.
        var longReason = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(date, true, Array.Empty<BranchHoursIntervalDto>(), new string('x', 161)));
        Assert.Equal("store.validation", longReason.Failure!.Code);
    }

    [Fact]
    public async Task Special_dates_are_bounded_to_yesterday_through_a_year_ahead()
    {
        // The harness clock stands at 2026-12-05 (branch-local, Asia/Karachi).
        var (_, branch) = await SetupAsync();
        var service = Service();
        var closed = new[] { Iv(9, 0, 17, 0) };
        // Deep past: rejected — history is not rewritable through this surface.
        var past = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(new DateOnly(2026, 11, 1), false, closed));
        Assert.Equal("store.validation", past.Failure!.Code);
        // More than 366 days out: rejected.
        var far = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(new DateOnly(2027, 12, 31), false, closed));
        Assert.Equal("store.validation", far.Failure!.Code);
        // Yesterday stays writable: its overnight spill may still be live.
        var yesterday = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(new DateOnly(2026, 12, 4), true, Array.Empty<BranchHoursIntervalDto>(), "One-off closure"));
        Assert.True(yesterday.IsSuccess, yesterday.Failure?.Message);
    }

    // ------------------------------------------------------------------ guards

    [Fact]
    public async Task Hours_writes_require_fresh_manage_and_reads_require_view()
    {
        var (_, branch) = await SetupAsync();
        var viewOnly = new FakeStorePermissionChecker(allowed: new[] { StorePermissionNames.View });
        // The read passes on store.view...
        Assert.True((await Service(viewOnly).GetBranchHoursAsync(branch.Id)).IsSuccess);
        // ...the write is refused (fresh store.manage is missing).
        var write = await Service(viewOnly).UpdateBranchHoursAsync(branch.Id, Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))));
        Assert.Equal("store.forbidden", write.Failure!.Code);
        // No permission at all refuses the read too.
        var none = await Service(new FakeStorePermissionChecker()).GetBranchHoursAsync(branch.Id);
        Assert.Equal("store.forbidden", none.Failure!.Code);
    }

    [Fact]
    public async Task Hours_for_a_foreign_or_unknown_branch_are_not_found()
    {
        var (_, firstBranch) = await SetupAsync();
        await SetupAsync(); // a second tenant; the ambient tenant is now the second
        // The first tenant's branch is invisible inside the second tenant's store.
        var foreign = await Service().GetBranchHoursAsync(firstBranch.Id);
        Assert.Equal("store.not_found", foreign.Failure!.Code);
        var unknown = await Service().UpdateBranchHoursAsync(Guid.NewGuid(), Week());
        Assert.Equal("store.not_found", unknown.Failure!.Code);
        // The special-hours PUT answers the foreign branch identically (BOLA
        // per operation: no existence signal distinguishes foreign from unknown).
        var foreignSpecial = await Service().UpdateBranchSpecialHoursAsync(firstBranch.Id,
            new UpdateBranchSpecialHoursRequest(new DateOnly(2026, 12, 25), true, Array.Empty<BranchHoursIntervalDto>()));
        Assert.Equal("store.not_found", foreignSpecial.Failure!.Code);
        Assert.Equal(unknown.Failure.HttpStatus, foreignSpecial.Failure.HttpStatus);
    }

    [Fact]
    public async Task Hours_writes_are_blocked_for_a_suspended_tenant()
    {
        var (tenantId, branch) = await SetupAsync();
        _tenantStatus.NonActive.Add(tenantId);
        var write = await Service().UpdateBranchHoursAsync(branch.Id, Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))));
        Assert.Equal("store.tenant_suspended", write.Failure!.Code);
        Assert.Equal(403, write.Failure.HttpStatus);
        // An unanswerable tenant status fails closed the same way.
        _tenantStatus.NonActive.Remove(tenantId);
        _tenantStatus.ThrowOnCheck = true;
        var unanswerable = await Service().UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(new DateOnly(2026, 12, 25), true, Array.Empty<BranchHoursIntervalDto>()));
        Assert.Equal("store.tenant_suspended", unanswerable.Failure!.Code);
    }

    [Fact]
    public async Task Hours_writes_are_blocked_on_a_closed_branch_and_a_closed_store()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        // A second branch takes over as Main so the first may close.
        var second = await service.CreateBranchAsync(new CreateBranchRequest("Second Branch"));
        Assert.True(second.IsSuccess);
        Assert.True((await service.SetMainBranchAsync(second.Value!.Id)).IsSuccess);
        Assert.True((await service.CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);
        var onClosedBranch = await service.UpdateBranchHoursAsync(branch.Id, Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))));
        Assert.Equal("store.invalid_transition", onClosedBranch.Failure!.Code);
        Assert.Equal(409, onClosedBranch.Failure.HttpStatus);
        var specialOnClosedBranch = await service.UpdateBranchSpecialHoursAsync(branch.Id,
            new UpdateBranchSpecialHoursRequest(new DateOnly(2026, 12, 25), true, Array.Empty<BranchHoursIntervalDto>()));
        Assert.Equal("store.invalid_transition", specialOnClosedBranch.Failure!.Code);

        // Closing the store freezes the remaining branch's hours too.
        Assert.True((await service.CloseAsync(new ChangeStoreStatusRequest())).IsSuccess);
        var onClosedStore = await service.UpdateBranchHoursAsync(second.Value.Id, Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))));
        Assert.False(onClosedStore.IsSuccess);
        Assert.Equal(409, onClosedStore.Failure!.HttpStatus);
    }

    // ------------------------------------------------------------- availability

    [Fact]
    public async Task Availability_follows_the_schedule_for_an_active_branch()
    {
        var (tenantId, branch) = await SetupAsync();
        var service = Service();
        await ActivateStoreAndBranchAsync(branch);
        Assert.True((await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0)), Day(DayOfWeek.Tuesday, Iv(9, 0, 17, 0))))).IsSuccess);

        // Monday 10:00 PKT (05:00 UTC): open until 17:00 PKT = 12:00 UTC.
        var open = await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, new DateTime(2026, 12, 7, 5, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(open);
        Assert.True(open!.IsOpen);
        Assert.Equal(new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc), open.NextClosingUtc);
        Assert.Equal(new[] { Iv(9, 0, 17, 0) }, open.TodayIntervals);
        // Monday 18:00 PKT (13:00 UTC): closed; next opening Tuesday 09:00 PKT.
        var closed = await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, new DateTime(2026, 12, 7, 13, 0, 0, DateTimeKind.Utc));
        Assert.False(closed!.IsOpen);
        Assert.Equal(new DateTime(2026, 12, 8, 4, 0, 0, DateTimeKind.Utc), closed.NextOpeningUtc);
    }

    [Fact]
    public async Task Availability_is_closed_for_non_active_lifecycles_without_advertising_a_schedule()
    {
        var (tenantId, branch) = await SetupAsync();
        var service = Service();
        Assert.True((await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))))).IsSuccess);
        var mondayTenPkt = new DateTime(2026, 12, 7, 5, 0, 0, DateTimeKind.Utc);

        // Draft branch under a Draft store: closed, and no next opening is
        // advertised for a schedule that may never take effect.
        var draft = await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, mondayTenPkt);
        Assert.NotNull(draft);
        Assert.False(draft!.IsOpen);
        Assert.Null(draft.NextOpeningUtc);
        Assert.Empty(draft.TodayIntervals);

        await ActivateStoreAndBranchAsync(branch);
        Assert.True((await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, mondayTenPkt))!.IsOpen);

        // Suspended branch: closed regardless of schedule (STR-FR-019).
        Assert.True((await service.SuspendBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);
        Assert.False((await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, mondayTenPkt))!.IsOpen);
        Assert.True((await service.ReactivateBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        // Suspended store: closed regardless of schedule.
        Assert.True((await service.SuspendAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.False((await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, mondayTenPkt))!.IsOpen);
        Assert.True((await service.ReactivateAsync(new ChangeStoreStatusRequest())).IsSuccess);

        // Closed branch: closed regardless of schedule (a successor takes Main
        // first, per the ST-03 rule).
        var second = await service.CreateBranchAsync(new CreateBranchRequest("Second Branch"));
        Assert.True(second.IsSuccess);
        Assert.True((await service.SetMainBranchAsync(second.Value!.Id)).IsSuccess);
        Assert.True((await service.CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);
        Assert.False((await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, mondayTenPkt))!.IsOpen);
    }

    [Fact]
    public async Task Availability_for_a_branch_with_no_hours_is_closed_with_no_next_opening()
    {
        var (tenantId, branch) = await SetupAsync();
        await ActivateStoreAndBranchAsync(branch);
        // An Active branch with NO hours is unreachable through the service
        // since the completeness gate (2026-12-10); stage the legacy state
        // directly so the evaluator's closed verdict stays pinned.
        _db.BranchHours.RemoveRange(_db.BranchHours.Where(x => x.BranchId == branch.Id));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var verdict = await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id,
            new DateTime(2026, 12, 7, 5, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(verdict);
        Assert.False(verdict!.IsOpen);
        Assert.Null(verdict.NextOpeningUtc);
        Assert.Empty(verdict.TodayIntervals);
    }

    [Fact]
    public async Task Availability_composes_tenant_status_and_fails_closed_when_the_checker_throws()
    {
        var (tenantId, branch) = await SetupAsync();
        var service = Service();
        await ActivateStoreAndBranchAsync(branch);
        Assert.True((await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))))).IsSuccess);
        var mondayTenPkt = new DateTime(2026, 12, 7, 5, 0, 0, DateTimeKind.Utc);
        Assert.True((await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, mondayTenPkt))!.IsOpen);

        _tenantStatus.NonActive.Add(tenantId);
        Assert.False((await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, mondayTenPkt))!.IsOpen);
        _tenantStatus.NonActive.Remove(tenantId);
        _tenantStatus.ThrowOnCheck = true;
        Assert.False((await Availability().GetBranchAvailabilityAsync(tenantId, branch.Id, mondayTenPkt))!.IsOpen);
    }

    [Fact]
    public async Task Availability_for_a_missing_or_foreign_branch_is_null()
    {
        var (tenantId, branch) = await SetupAsync();
        var instant = new DateTime(2026, 12, 7, 5, 0, 0, DateTimeKind.Utc);
        Assert.Null(await Availability().GetBranchAvailabilityAsync(tenantId, Guid.NewGuid(), instant));
        Assert.Null(await Availability().GetBranchAvailabilityAsync(Guid.NewGuid(), branch.Id, instant));
    }

    // ------------------------------------------------------- channel eligibility
    // ST-07: the composed verdict — entitlement AND configuration AND the
    // availability verdict above, each leg reported independently so a falsified
    // leg is visible as itself, never collapsed into a bare false. Monday
    // 2026-12-07 05:00Z is 10:00 PKT, inside the Monday 09:00–17:00 schedule;
    // 13:00Z is 18:00 PKT, after close.

    private static readonly DateTime MondayOpenUtc = new(2026, 12, 7, 5, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime MondayClosedUtc = new(2026, 12, 7, 13, 0, 0, DateTimeKind.Utc);

    /// <summary>Activates store + branch, sets the Monday schedule and enables
    /// dine-in while entitled, leaving the branch fully eligible at MondayOpenUtc.</summary>
    private async Task SetupEligibleBranchAsync(StoreBranchDto branch)
    {
        var service = Service();
        await ActivateStoreAndBranchAsync(branch);
        Assert.True((await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))))).IsSuccess);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        // OB-07: dine-in on an open branch needs an active table first.
        Assert.True((await service.CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("T1"))).IsSuccess);
        var enabled = await service.UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(true, false, false));
        Assert.True(enabled.IsSuccess, enabled.Failure?.Message);
    }

    [Fact]
    public async Task Eligibility_is_true_only_when_entitled_configured_and_open()
    {
        var (tenantId, branch) = await SetupAsync();
        await SetupEligibleBranchAsync(branch);

        var verdict = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc);
        Assert.NotNull(verdict);
        Assert.True(verdict!.IsEntitled);
        Assert.True(verdict.IsConfigured);
        Assert.True(verdict.IsOpen);
        Assert.True(verdict.IsEligible);
    }

    [Fact]
    public async Task Eligibility_after_downgrade_keeps_configuration_but_loses_entitlement()
    {
        var (tenantId, branch) = await SetupAsync();
        await SetupEligibleBranchAsync(branch);
        Assert.True((await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc))!.IsEligible);

        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, false); // plan downgrade
        var verdict = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc);
        Assert.NotNull(verdict);
        Assert.False(verdict!.IsEntitled);
        Assert.True(verdict.IsConfigured); // the divergence is the visibility
        Assert.True(verdict.IsOpen);
        Assert.False(verdict.IsEligible);
        // The management view agrees: the stored flag was never rewritten.
        Assert.True((await Service().GetBranchAsync(branch.Id)).Value!.DineInEnabled);
    }

    [Fact]
    public async Task Eligibility_entitled_leg_falsified_by_an_unconfigured_key()
    {
        var (tenantId, branch) = await SetupAsync();
        await ActivateStoreAndBranchAsync(branch);
        Assert.True((await Service().UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))))).IsSuccess);
        // Configured directly on the row (the service would refuse the enable
        // without entitlement — that refusal is StoreChannelServiceTests' subject).
        var row = await _db.Branches.FirstAsync(x => x.Id == branch.Id);
        row.DineInEnabled = true;
        await _db.SaveChangesAsync();

        var verdict = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc);
        Assert.NotNull(verdict);
        Assert.False(verdict!.IsEntitled);
        Assert.True(verdict.IsConfigured);
        Assert.True(verdict.IsOpen);
        Assert.False(verdict.IsEligible);
    }

    [Fact]
    public async Task Eligibility_configured_leg_falsified()
    {
        var (tenantId, branch) = await SetupAsync();
        await ActivateStoreAndBranchAsync(branch);
        Assert.True((await Service().UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))))).IsSuccess);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true); // entitled, never enabled

        var verdict = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc);
        Assert.NotNull(verdict);
        Assert.True(verdict!.IsEntitled);
        Assert.False(verdict.IsConfigured);
        Assert.True(verdict.IsOpen);
        Assert.False(verdict.IsEligible);
    }

    [Fact]
    public async Task Eligibility_open_leg_falsified()
    {
        var (tenantId, branch) = await SetupAsync();
        await SetupEligibleBranchAsync(branch);

        var verdict = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayClosedUtc);
        Assert.NotNull(verdict);
        Assert.True(verdict!.IsEntitled);
        Assert.True(verdict.IsConfigured);
        Assert.False(verdict.IsOpen);
        Assert.False(verdict.IsEligible);
    }

    [Fact]
    public async Task Eligibility_with_gate_unwired_reports_not_entitled()
    {
        var (tenantId, branch) = await SetupAsync();
        await SetupEligibleBranchAsync(branch);

        var verdict = await Availability().GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc);
        Assert.NotNull(verdict);
        Assert.False(verdict!.IsEntitled); // the unwired leg fails closed…
        Assert.True(verdict.IsConfigured); // …without poisoning the other legs
        Assert.True(verdict.IsOpen);
        Assert.False(verdict.IsEligible);
    }

    [Fact]
    public async Task Eligibility_for_a_draft_branch_is_not_open()
    {
        var (tenantId, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(true, false, false))).IsSuccess);

        var verdict = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc);
        Assert.NotNull(verdict); // an existing branch answers a DTO, never null
        Assert.True(verdict!.IsEntitled);
        Assert.True(verdict.IsConfigured);
        Assert.False(verdict.IsOpen);
        Assert.False(verdict.IsEligible);
    }

    [Fact]
    public async Task Eligibility_for_a_suspended_tenant_enters_through_the_open_leg_only()
    {
        var (tenantId, branch) = await SetupAsync();
        await SetupEligibleBranchAsync(branch);

        // T-3 composes through the availability verdict: the entitlement leg is
        // an independent fact and still reports the plan's grant.
        _tenantStatus.NonActive.Add(tenantId);
        var suspended = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc);
        Assert.NotNull(suspended);
        Assert.True(suspended!.IsEntitled);
        Assert.True(suspended.IsConfigured);
        Assert.False(suspended.IsOpen);
        Assert.False(suspended.IsEligible);

        _tenantStatus.NonActive.Remove(tenantId);
        _tenantStatus.ThrowOnCheck = true; // checker failure fails the same leg closed
        var checkerDown = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc);
        Assert.False(checkerDown!.IsOpen);
        Assert.False(checkerDown.IsEligible);
    }

    [Fact]
    public async Task Eligibility_with_reader_throwing_reports_not_entitled()
    {
        var (tenantId, branch) = await SetupAsync();
        await SetupEligibleBranchAsync(branch);
        _entitlements.ThrowOnRead = true;

        var verdict = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.DineIn, MondayOpenUtc);
        Assert.NotNull(verdict);
        Assert.False(verdict!.IsEntitled);
        Assert.True(verdict.IsConfigured);
        Assert.False(verdict.IsEligible); // no exception escapes the verdict surface
    }

    [Fact]
    public async Task Eligibility_for_a_foreign_or_missing_branch_is_null()
    {
        var (tenantId, branch) = await SetupAsync();
        Assert.Null(await Availability(Gate()).GetBranchChannelEligibilityAsync(
            Guid.NewGuid(), branch.Id, BranchChannel.DineIn, MondayOpenUtc));
        Assert.Null(await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, Guid.NewGuid(), BranchChannel.DineIn, MondayOpenUtc));
    }

    [Fact]
    public async Task Eligibility_for_an_undefined_channel_is_all_false()
    {
        var (tenantId, branch) = await SetupAsync();
        await SetupEligibleBranchAsync(branch);

        var verdict = await Availability(Gate()).GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, (BranchChannel)99, MondayOpenUtc);
        Assert.NotNull(verdict);
        Assert.False(verdict!.IsEntitled);
        Assert.False(verdict.IsConfigured);
        Assert.False(verdict.IsOpen);
        Assert.False(verdict.IsEligible);
    }

    [Fact]
    public async Task Eligibility_reads_each_channels_own_flag_and_key()
    {
        var (tenantId, branch) = await SetupAsync();
        await ActivateStoreAndBranchAsync(branch);
        Assert.True((await Service().UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Monday, Iv(9, 0, 17, 0))))).IsSuccess);
        // Takeaway configured on the row, Delivery in delivery settings; WhatsApp is not.
        // All three keys entitled: only the CONFIGURED leg can differ per channel,
        // so a swapped column or key in the resolver's channel switch shows here.
        var row = await _db.Branches.FirstAsync(x => x.Id == branch.Id);
        row.TakeawayEnabled = true;
        await _db.SaveChangesAsync();
        _delivery.Set(branch.Id, enabled: true);
        _entitlements.ScriptBoolean(StoreFeatureKeys.Takeaway, true);
        _entitlements.ScriptBoolean(StoreFeatureKeys.WhatsAppOrdering, true);
        _entitlements.ScriptBoolean(StoreFeatureKeys.Delivery, true);
        var availability = Availability(Gate());

        var takeaway = await availability.GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.Takeaway, MondayOpenUtc);
        Assert.True(takeaway!.IsConfigured);
        Assert.True(takeaway.IsEligible);
        var delivery = await availability.GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.Delivery, MondayOpenUtc);
        Assert.True(delivery!.IsConfigured);
        Assert.True(delivery.IsEligible);
        var whatsApp = await availability.GetBranchChannelEligibilityAsync(
            tenantId, branch.Id, BranchChannel.WhatsAppOrdering, MondayOpenUtc);
        Assert.True(whatsApp!.IsEntitled);
        Assert.False(whatsApp.IsConfigured);
        Assert.False(whatsApp.IsEligible);
    }

    // ------------------------------------------------------------------ Q-11 owner status

    [Fact]
    public async Task Hours_read_carries_backend_status_with_plan_leg()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        // Test clock: Sat 2026-12-05 09:00 UTC = 14:00 Asia/Karachi.
        var put = await service.UpdateBranchHoursAsync(branch.Id,
            Week(Day(DayOfWeek.Saturday, Iv(10, 0, 23, 0))));
        Assert.True(put.IsSuccess, put.Failure?.Message);
        var status = put.Value!.Status;
        Assert.NotNull(status);
        Assert.True(status!.WithinHours);
        Assert.Equal(false, status.PlanPaused); // max_branches scripted entitled
        Assert.NotNull(status.NextClosingUtc);
        Assert.Null(status.NextOpeningUtc);

        // Not-entitled reader shape: plan leg true, schedule leg unchanged.
        _entitlements.Script(new EffectiveEntitlementDto(
            "store.max_branches", EntitlementType.Boolean, false, false, false, null));
        var paused = await Service().GetBranchHoursAsync(branch.Id);
        Assert.True(paused.IsSuccess, paused.Failure?.Message);
        Assert.Equal(true, paused.Value!.Status!.PlanPaused);
        Assert.True(paused.Value.Status.WithinHours);

        // Reader down: plan leg unknown (null), never assumed.
        _entitlements.ThrowOnRead = true;
        var unknown = await Service().GetBranchHoursAsync(branch.Id);
        Assert.True(unknown.IsSuccess, unknown.Failure?.Message);
        Assert.Null(unknown.Value!.Status!.PlanPaused);
    }
}
