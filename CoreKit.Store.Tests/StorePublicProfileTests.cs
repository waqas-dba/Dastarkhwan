using System.Data.Common;
using CoreKit.Delivery.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-09 public-profile coverage (STR-FR-027, STR-SEC-009/010, §D.10,
/// §C.8 I-group): the visibility truth table (Active ∧ IsPublic ∧ tenant
/// Active — every other state answers the SAME null, so the surface is no
/// existence oracle), alias resolution, branch inclusion (Active only),
/// the availability/eligibility projections composed from ST-06/ST-07, the
/// resolved public contacts, the store.digital_menu flag (D-051(c)), and
/// the STR-NFR-001 query budget. Same provider-selectable harness per test (TestDb, D-062), mirroring
/// StoreQrServiceTests; the resolver is constructed per call so each read
/// gets a fresh entitlement gate (request-scoped memoisation).
///
/// The evaluated instant is Saturday 2026-12-05 07:00 UTC = 12:00 in
/// Asia/Karachi: the main branch's Saturday 09:00–17:00 schedule is open.
/// </summary>
public sealed class StorePublicProfileTests : IDisposable
{
    private static readonly DateTime Instant = new(2026, 12, 5, 7, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;

    public StorePublicProfileTests()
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

    private IStorePublicProfile Public() => new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));

    private readonly FakeDeliveryService _delivery = new();

    private IStorePublicProfile PublicWithDelivery() => new StoreResolver(
        _db, _tenantStatus, new StoreEntitlementGate(_entitlements), delivery: _delivery);

    // Structural projection equality (the CI #171 fix): the public DTOs are
    // records whose collection members (Branches, TodayIntervals) are
    // IReadOnlyList<…>, and record equality compares those members by
    // REFERENCE — the resolver materializes a fresh list on every call, so
    // two projections of the same data could never be record-equal even
    // though every projected value is identical. The claim these tests pin
    // is indistinguishability of the projected VALUES, so they compare
    // field by field, with the collections compared element-wise (xUnit's
    // sequence equality — the interval records themselves carry only
    // TimeOnly values and ARE value-equal).
    private static void AssertAvailabilityEqual(StorePublicAvailabilityDto expected, StorePublicAvailabilityDto actual)
    {
        Assert.Equal(expected.IsOpen, actual.IsOpen);
        Assert.Equal(expected.TodayIntervals, actual.TodayIntervals);
        Assert.Equal(expected.NextOpeningUtc, actual.NextOpeningUtc);
        Assert.Equal(expected.NextClosingUtc, actual.NextClosingUtc);
    }

    private static void AssertBranchEqual(StorePublicBranchDto expected, StorePublicBranchDto actual)
    {
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Code, actual.Code);
        Assert.Equal(expected.IsMain, actual.IsMain);
        Assert.Equal(expected.Address, actual.Address);
        Assert.Equal(expected.Latitude, actual.Latitude);
        Assert.Equal(expected.Longitude, actual.Longitude);
        Assert.Equal(expected.Phone, actual.Phone);
        Assert.Equal(expected.WhatsAppNumber, actual.WhatsAppNumber);
        AssertAvailabilityEqual(expected.Availability, actual.Availability);
        Assert.Equal(expected.Channels, actual.Channels);
        // Weekly hours (GloriaFood mission): same structural comparison —
        // timezone plus day-by-day flags and intervals.
        Assert.Equal(expected.WeeklyHours is null, actual.WeeklyHours is null);
        if (expected.WeeklyHours is not null && actual.WeeklyHours is not null)
        {
            Assert.Equal(expected.WeeklyHours.Timezone, actual.WeeklyHours.Timezone);
            Assert.Equal(expected.WeeklyHours.Days.Count, actual.WeeklyHours.Days.Count);
            for (var i = 0; i < expected.WeeklyHours.Days.Count; i++)
            {
                Assert.Equal(expected.WeeklyHours.Days[i].Day, actual.WeeklyHours.Days[i].Day);
                Assert.Equal(expected.WeeklyHours.Days[i].IsClosed, actual.WeeklyHours.Days[i].IsClosed);
                Assert.Equal(expected.WeeklyHours.Days[i].Intervals, actual.WeeklyHours.Days[i].Intervals);
            }
        }
    }

    private static void AssertProfileEqual(StorePublicProfileDto expected, StorePublicProfileDto actual)
    {
        Assert.Equal(expected.Slug, actual.Slug);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.BusinessType, actual.BusinessType);
        Assert.Equal(expected.DescriptionShort, actual.DescriptionShort);
        Assert.Equal(expected.DescriptionFull, actual.DescriptionFull);
        Assert.Equal(expected.LogoUrl, actual.LogoUrl);
        Assert.Equal(expected.CoverUrl, actual.CoverUrl);
        Assert.Equal(expected.Phone, actual.Phone);
        Assert.Equal(expected.WhatsAppNumber, actual.WhatsAppNumber);
        Assert.Equal(expected.WebsiteUrl, actual.WebsiteUrl);
        Assert.Equal(expected.DigitalMenuEnabled, actual.DigitalMenuEnabled);
        Assert.Equal(expected.Branches.Count, actual.Branches.Count);
        for (var i = 0; i < expected.Branches.Count; i++)
            AssertBranchEqual(expected.Branches[i], actual.Branches[i]);
    }

    /// <summary>Creates a store for a fresh tenant (Draft, not yet public).</summary>
    private async Task<(Guid TenantId, string Slug)> SetupStoreAsync(bool publish = true, bool activate = true,
        StoreBusinessType? businessType = StoreBusinessType.Restaurant)
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var slug = $"public-store-{++_setupCount}";
        var store = await Service().CreateStoreAsync(new CreateStoreRequest("Karachi Kitchen", slug));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var profile = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", "Short desc", "Full desc", "03001112222", "03009998888",
            "hello@karachikitchen.example", "https://karachikitchen.example",
            "PKR", "en-PK", publish, businessType));
        Assert.True(profile.IsSuccess, profile.Failure?.Message);
        // Branding rides its own operation (URL references only).
        var branding = await Service().UpdateBrandingAsync(new UpdateStoreBrandingRequest(
            "https://karachikitchen.example/logo.png", "https://karachikitchen.example/cover.png"));
        Assert.True(branding.IsSuccess, branding.Failure?.Message);
        if (activate)
            Assert.True((await Service().ActivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        return (tenantId, slug);
    }

    private async Task<StoreBranchDto> AddBranchAsync(string name, bool activate = true)
    {
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest(name));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        if (activate)
            await CompletenessSeed.OpenBranchAsync(Service(), _entitlements, branch.Value!.Id);
        return branch.Value!;
    }

    private async Task SetSaturdayHoursAsync(Guid branchId)
    {
        var hours = await Service().UpdateBranchHoursAsync(branchId, new UpdateBranchHoursRequest(
            new[]
            {
                new BranchDayHoursDto(DayOfWeek.Saturday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(17, 0)) })
            }));
        Assert.True(hours.IsSuccess, hours.Failure?.Message);
    }

    // ------------------------------------------------------- the control

    [Fact]
    public async Task An_active_public_store_resolves_with_the_allow_listed_profile()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branch.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DigitalMenu, true);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(profile);
        Assert.Equal(slug, profile!.Slug);
        Assert.Equal("Karachi Kitchen", profile.Name);
        Assert.Equal(StoreBusinessType.Restaurant, profile.BusinessType);
        Assert.Equal("Short desc", profile.DescriptionShort);
        Assert.Equal("Full desc", profile.DescriptionFull);
        Assert.Equal("https://karachikitchen.example/logo.png", profile.LogoUrl);
        Assert.Equal("https://karachikitchen.example/cover.png", profile.CoverUrl);
        Assert.Equal("03001112222", profile.Phone);
        Assert.Equal("+923009998888", profile.WhatsAppNumber); // WhatsApp stored canonical +92… (audit S7)
        Assert.Equal("https://karachikitchen.example", profile.WebsiteUrl);
        Assert.True(profile.DigitalMenuEnabled);
        var main = Assert.Single(profile.Branches);
        Assert.Equal("Main Branch", main.Name);
        Assert.Equal(branch.Code, main.Code);
        Assert.True(main.IsMain);
    }

    [Fact]
    public async Task An_active_public_store_without_business_type_resolves_with_the_same_profile_shape()
    {
        // Business type is optional (owner ruling 2026-12-13): the store
        // activates without one and the public profile keeps its exact shape,
        // with businessType simply null (the with-type shape is pinned by
        // An_active_public_store_resolves_with_the_allow_listed_profile).
        var (_, slug) = await SetupStoreAsync(businessType: null);
        var branch = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branch.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DigitalMenu, true);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(profile);
        Assert.Equal(slug, profile!.Slug);
        Assert.Equal("Karachi Kitchen", profile.Name);
        Assert.Null(profile.BusinessType);
        Assert.Equal("Short desc", profile.DescriptionShort);
        Assert.Equal("03001112222", profile.Phone);
        Assert.True(profile.DigitalMenuEnabled);
        Assert.Single(profile.Branches);
    }

    // -------------------------------------------- the visibility truth table

    [Fact]
    public async Task An_unknown_slug_answers_the_generic_null()
    {
        await SetupStoreAsync();
        Assert.Null(await Public().GetPublicProfileAsync("no-such-store", Instant));
    }

    [Fact]
    public async Task A_malformed_or_missing_slug_answers_the_generic_null()
    {
        await SetupStoreAsync();
        Assert.Null(await Public().GetPublicProfileAsync(null, Instant));
        Assert.Null(await Public().GetPublicProfileAsync("", Instant));
        Assert.Null(await Public().GetPublicProfileAsync("!!", Instant));
        Assert.Null(await Public().GetPublicProfileAsync("ab", Instant)); // below the 3-char slug floor
    }

    [Fact]
    public async Task A_draft_store_answers_the_generic_null()
    {
        var (_, slug) = await SetupStoreAsync(activate: false);
        Assert.Null(await Public().GetPublicProfileAsync(slug, Instant));
    }

    [Fact]
    public async Task A_suspended_store_answers_the_generic_null()
    {
        var (_, slug) = await SetupStoreAsync();
        Assert.True((await Service().SuspendAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.Null(await Public().GetPublicProfileAsync(slug, Instant));
    }

    [Fact]
    public async Task A_closed_store_answers_the_generic_null()
    {
        var (_, slug) = await SetupStoreAsync();
        Assert.True((await Service().CloseAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.Null(await Public().GetPublicProfileAsync(slug, Instant));
    }

    [Fact]
    public async Task An_active_but_unpublished_store_answers_the_generic_null()
    {
        var (_, slug) = await SetupStoreAsync(publish: false);
        Assert.Null(await Public().GetPublicProfileAsync(slug, Instant));
    }

    [Fact]
    public async Task A_suspended_tenants_store_answers_the_generic_null()
    {
        var (tenantId, slug) = await SetupStoreAsync();
        _tenantStatus.NonActive.Add(tenantId);
        Assert.Null(await Public().GetPublicProfileAsync(slug, Instant));
    }

    [Fact]
    public async Task A_throwing_tenant_checker_answers_the_generic_null()
    {
        var (_, slug) = await SetupStoreAsync();
        _tenantStatus.ThrowOnCheck = true;
        Assert.Null(await Public().GetPublicProfileAsync(slug, Instant));
    }

    [Fact]
    public async Task An_unwired_tenant_checker_answers_the_generic_null()
    {
        var (_, slug) = await SetupStoreAsync();
        IStorePublicProfile unwired = new StoreResolver(_db, tenantStatus: null, new StoreEntitlementGate(_entitlements));
        Assert.Null(await unwired.GetPublicProfileAsync(slug, Instant));
    }

    [Fact]
    public async Task The_core_non_public_states_are_indistinguishable_from_an_unknown_slug()
    {
        // The aggregate oracle pin (the ST-08 pattern): one resolvable control,
        // and every hidden state collected into outcomes that must ALL be the
        // same null — no state may answer differently from any other.
        var (_, controlSlug) = await SetupStoreAsync();
        var hidden = new List<string>();

        var (_, draftSlug) = await SetupStoreAsync(activate: false);
        hidden.Add(draftSlug);

        var (_, unpublishedSlug) = await SetupStoreAsync(publish: false);
        hidden.Add(unpublishedSlug);

        var (suspendedTenant, suspendedTenantSlug) = await SetupStoreAsync();
        _tenantStatus.NonActive.Add(suspendedTenant);
        hidden.Add(suspendedTenantSlug);

        var (storeTenant, suspendedStoreSlug) = await SetupStoreAsync();
        _tenant.Id = storeTenant; // act on THAT tenant's store, not whichever came last
        Assert.True((await Service().SuspendAsync(new ChangeStoreStatusRequest())).IsSuccess);
        hidden.Add(suspendedStoreSlug);

        var profile = Public();
        Assert.NotNull(await profile.GetPublicProfileAsync(controlSlug, Instant));
        foreach (var slug in hidden.Append("never-existed"))
            Assert.Null(await profile.GetPublicProfileAsync(slug, Instant));
    }

    // ------------------------------------------------------------- aliases

    [Fact]
    public async Task An_old_slug_alias_resolves_to_the_store_under_its_canonical_slug()
    {
        var (_, slug) = await SetupStoreAsync();
        await AddBranchAsync("Main Branch");
        var renamed = await Service().ChangeSlugAsync(new ChangeStoreSlugRequest("karachi-kitchen-new"));
        Assert.True(renamed.IsSuccess, renamed.Failure?.Message);

        var viaAlias = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.NotNull(viaAlias);
        Assert.Equal("karachi-kitchen-new", viaAlias!.Slug); // canonical, not the alias used
        Assert.Single(viaAlias.Branches);

        var viaCanonical = await Public().GetPublicProfileAsync("karachi-kitchen-new", Instant);
        Assert.NotNull(viaCanonical);
    }

    [Fact]
    public async Task An_alias_of_a_store_that_stops_being_public_answers_the_generic_null()
    {
        var (_, slug) = await SetupStoreAsync();
        Assert.True((await Service().ChangeSlugAsync(new ChangeStoreSlugRequest("renamed-store"))).IsSuccess);
        // Unpublish AFTER the rename: the alias must go dark with the store.
        var profile = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", "Short desc", "Full desc", "03001112222", "03009998888",
            "hello@karachikitchen.example", "https://karachikitchen.example",
            "PKR", "en-PK", false, StoreBusinessType.Restaurant));
        Assert.True(profile.IsSuccess, profile.Failure?.Message);

        Assert.Null(await Public().GetPublicProfileAsync(slug, Instant));
        Assert.Null(await Public().GetPublicProfileAsync("renamed-store", Instant));
    }

    // ------------------------------------------------------------ branches

    [Fact]
    public async Task Only_active_branches_are_listed_main_first()
    {
        var (_, slug) = await SetupStoreAsync();
        var main = await AddBranchAsync("Main Branch");
        var second = await AddBranchAsync("Second Branch");
        await AddBranchAsync("Draft Branch", activate: false);
        var suspended = await AddBranchAsync("Suspended Branch");
        Assert.True((await Service().SuspendBranchAsync(suspended.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(profile);
        Assert.Equal(new[] { main.Code, second.Code }, profile!.Branches.Select(x => x.Code).ToArray());
        Assert.True(profile.Branches[0].IsMain);
        Assert.False(profile.Branches[1].IsMain);
    }

    [Fact]
    public async Task A_public_store_with_no_active_branch_still_resolves_with_an_empty_list()
    {
        var (_, slug) = await SetupStoreAsync();
        await AddBranchAsync("Draft Branch", activate: false);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(profile); // STR-FR-008: the business has not vanished
        Assert.Empty(profile!.Branches);
        var branches = await Public().GetPublicBranchesAsync(slug, Instant);
        Assert.NotNull(branches);
        Assert.Empty(branches!);
    }

    [Fact]
    public async Task The_branch_list_read_agrees_with_the_profile_and_hides_with_the_store()
    {
        var (_, slug) = await SetupStoreAsync();
        await AddBranchAsync("Main Branch");

        var branches = await Public().GetPublicBranchesAsync(slug, Instant);
        Assert.NotNull(branches);
        Assert.Single(branches!);

        Assert.Null(await Public().GetPublicBranchesAsync("no-such-store", Instant));
    }

    [Fact]
    public async Task A_branch_page_resolves_by_code_and_only_by_code_within_its_own_store()
    {
        var (_, slugA) = await SetupStoreAsync();
        var branchA = await AddBranchAsync("Alpha Branch");
        var (_, slugB) = await SetupStoreAsync();
        var branchB = await AddBranchAsync("Beta Branch");

        var page = await Public().GetPublicBranchAsync(slugA, branchA.Code, Instant);
        Assert.NotNull(page);
        Assert.Equal("Alpha Branch", page!.Name);

        // Store B's branch code under store A's slug: the same generic null as
        // a code that does not exist at all (STR-SEC-002).
        Assert.Null(await Public().GetPublicBranchAsync(slugA, branchB.Code, Instant));
        Assert.Null(await Public().GetPublicBranchAsync(slugA, "no-such-code", Instant));
        Assert.Null(await Public().GetPublicBranchAsync(slugA, null, Instant));
        Assert.Null(await Public().GetPublicBranchAsync("no-such-store", branchA.Code, Instant));
        Assert.NotNull(await Public().GetPublicBranchAsync(slugB, branchB.Code, Instant));
    }

    [Fact]
    public async Task A_non_active_branch_has_no_public_page()
    {
        var (_, slug) = await SetupStoreAsync();
        var draft = await AddBranchAsync("Draft Branch", activate: false);
        Assert.Null(await Public().GetPublicBranchAsync(slug, draft.Code, Instant));
    }

    // ------------------------------------------- availability & eligibility

    [Fact]
    public async Task Availability_projects_the_verdict_open_now_with_its_closing_instant()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branch.Id);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        var main = Assert.Single(profile!.Branches);
        Assert.True(main.Availability.IsOpen);
        Assert.Equal(new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(17, 0)) },
            main.Availability.TodayIntervals);
        // 17:00 Asia/Karachi = 12:00 UTC; while open there is no next opening.
        Assert.Equal(new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc), main.Availability.NextClosingUtc);
        Assert.Null(main.Availability.NextOpeningUtc);
    }

    [Fact]
    public async Task Weekly_hours_project_the_regular_week_with_closed_days_explicit()
    {
        // GloriaFood mission 2026-12-13: the public branch carries the
        // regular weekly table beside the today verdict — seven days,
        // Monday first, closed days present and flagged, intervals in
        // branch-local wall time with the stored timezone, overnight
        // closes preserved as stored.
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        var hours = await Service().UpdateBranchHoursAsync(branch.Id, new UpdateBranchHoursRequest(
            new[]
            {
                new BranchDayHoursDto(DayOfWeek.Monday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(17, 0)) }),
                new BranchDayHoursDto(DayOfWeek.Friday,
                    new[]
                    {
                        new BranchHoursIntervalDto(new TimeOnly(11, 0), new TimeOnly(15, 0)),
                        new BranchHoursIntervalDto(new TimeOnly(18, 0), new TimeOnly(2, 0))
                    }),
                new BranchDayHoursDto(DayOfWeek.Saturday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(17, 0)) })
            }));
        Assert.True(hours.IsSuccess, hours.Failure?.Message);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        var main = Assert.Single(profile!.Branches);
        Assert.NotNull(main.WeeklyHours);
        Assert.Equal(branch.Timezone, main.WeeklyHours!.Timezone);
        Assert.Equal(
            new[]
            {
                DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
                DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday,
                DayOfWeek.Sunday
            },
            main.WeeklyHours.Days.Select(d => d.Day).ToArray());
        Assert.Equal(
            new[] { false, true, true, true, false, false, true },
            main.WeeklyHours.Days.Select(d => d.IsClosed).ToArray());
        foreach (var closed in main.WeeklyHours.Days.Where(d => d.IsClosed))
            Assert.Empty(closed.Intervals);
        Assert.Equal(
            new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(17, 0)) },
            main.WeeklyHours.Days[0].Intervals);
        // Both Friday intervals, opening order, overnight close as stored.
        Assert.Equal(
            new[]
            {
                new BranchHoursIntervalDto(new TimeOnly(11, 0), new TimeOnly(15, 0)),
                new BranchHoursIntervalDto(new TimeOnly(18, 0), new TimeOnly(2, 0))
            },
            main.WeeklyHours.Days[4].Intervals);
        // The today verdict is unchanged by the projection (Saturday open).
        Assert.True(main.Availability.IsOpen);
        Assert.Equal(main.WeeklyHours.Days[5].Intervals, main.Availability.TodayIntervals);

        // The single-branch read projects the same table.
        var single = await Public().GetPublicBranchAsync(slug, main.Code, Instant);
        Assert.NotNull(single!.WeeklyHours);
        Assert.Equal(7, single.WeeklyHours!.Days.Count);
    }

    [Fact]
    public async Task Weekly_hours_project_all_closed_when_no_hours_are_stored()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        // The service refuses to strip hours from an OPEN branch, so this
        // state is legacy data only (a branch opened before the
        // completeness gate) — seeded by removing the rows directly. The
        // projection must still answer a total seven-closed-days table,
        // never null/absent days.
        _db.BranchHours.RemoveRange(
            _db.BranchHours.Where(x => x.BranchId == branch.Id));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        var main = Assert.Single(profile!.Branches);
        Assert.NotNull(main.WeeklyHours);
        Assert.Equal(7, main.WeeklyHours!.Days.Count);
        Assert.All(main.WeeklyHours.Days, day =>
        {
            Assert.True(day.IsClosed);
            Assert.Empty(day.Intervals);
        });
        Assert.False(main.Availability.IsOpen);
    }

    [Fact]
    public async Task Availability_projects_the_next_opening_across_a_closed_day()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        var hours = await Service().UpdateBranchHoursAsync(branch.Id, new UpdateBranchHoursRequest(
            new[]
            {
                new BranchDayHoursDto(DayOfWeek.Sunday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(10, 0), new TimeOnly(14, 0)) })
            }));
        Assert.True(hours.IsSuccess, hours.Failure?.Message);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        var main = Assert.Single(profile!.Branches);
        Assert.False(main.Availability.IsOpen);
        Assert.Empty(main.Availability.TodayIntervals);
        // Sunday 10:00 Asia/Karachi = 05:00 UTC on 2026-12-06.
        Assert.Equal(new DateTime(2026, 12, 6, 5, 0, 0, DateTimeKind.Utc), main.Availability.NextOpeningUtc);
        Assert.Null(main.Availability.NextClosingUtc);
    }

    [Fact]
    public async Task A_special_closed_date_projects_closed_with_the_reopening_after_it()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        var hours = await Service().UpdateBranchHoursAsync(branch.Id, new UpdateBranchHoursRequest(
            new[]
            {
                new BranchDayHoursDto(DayOfWeek.Saturday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(17, 0)) }),
                new BranchDayHoursDto(DayOfWeek.Sunday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(10, 0), new TimeOnly(14, 0)) })
            }));
        Assert.True(hours.IsSuccess, hours.Failure?.Message);
        // Eid closure on the Saturday the instant falls on: the special date
        // replaces the weekly Saturday schedule entirely.
        var special = await Service().UpdateBranchSpecialHoursAsync(branch.Id, new UpdateBranchSpecialHoursRequest(
            new DateOnly(2026, 12, 5), true, Array.Empty<BranchHoursIntervalDto>(), "Eid"));
        Assert.True(special.IsSuccess, special.Failure?.Message);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        var main = Assert.Single(profile!.Branches);
        Assert.False(main.Availability.IsOpen);
        Assert.Empty(main.Availability.TodayIntervals);
        Assert.Equal(new DateTime(2026, 12, 6, 5, 0, 0, DateTimeKind.Utc), main.Availability.NextOpeningUtc);
    }

    [Fact]
    public async Task Branches_in_different_timezones_compose_their_own_windows_independently()
    {
        // The union-window load (one specials query for all branches) must
        // serve each branch ITS OWN timezone's window: a special row that
        // belongs to the Dubai branch's Saturday must close Dubai and leave
        // Karachi — same instant, same weekly hours — untouched.
        var (_, slug) = await SetupStoreAsync();
        var karachi = await AddBranchAsync("Karachi Branch");
        await SetSaturdayHoursAsync(karachi.Id);
        var dubai = await Service().CreateBranchAsync(new CreateBranchRequest(
            "Dubai Branch", Timezone: "Asia/Dubai"));
        Assert.True(dubai.IsSuccess, dubai.Failure?.Message);
        await CompletenessSeed.OpenBranchAsync(Service(), _entitlements, dubai.Value!.Id);
        var dubaiHours = await Service().UpdateBranchHoursAsync(dubai.Value.Id, new UpdateBranchHoursRequest(
            new[]
            {
                new BranchDayHoursDto(DayOfWeek.Saturday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(17, 0)) }),
                new BranchDayHoursDto(DayOfWeek.Sunday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(10, 0), new TimeOnly(14, 0)) })
            }));
        Assert.True(dubaiHours.IsSuccess, dubaiHours.Failure?.Message);
        var dubaiSpecial = await Service().UpdateBranchSpecialHoursAsync(dubai.Value.Id,
            new UpdateBranchSpecialHoursRequest(new DateOnly(2026, 12, 5), true,
                Array.Empty<BranchHoursIntervalDto>(), "Eid"));
        Assert.True(dubaiSpecial.IsSuccess, dubaiSpecial.Failure?.Message);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        Assert.Equal(2, profile!.Branches.Count);
        var karachiPublic = profile.Branches.Single(x => x.Code == karachi.Code);
        Assert.True(karachiPublic.Availability.IsOpen); // 12:00 PKT, no special row of its own
        var dubaiPublic = profile.Branches.Single(x => x.Code == dubai.Value.Code);
        Assert.False(dubaiPublic.Availability.IsOpen); // its own Saturday is special-closed
        // Sunday 10:00 Asia/Dubai (UTC+4) = 06:00 UTC.
        Assert.Equal(new DateTime(2026, 12, 6, 6, 0, 0, DateTimeKind.Utc), dubaiPublic.Availability.NextOpeningUtc);
    }

    [Fact]
    public async Task Channel_projection_is_eligibility_only_entitled_configured_and_open()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branch.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        _entitlements.ScriptBoolean(StoreFeatureKeys.Takeaway, true);
        _entitlements.ScriptBoolean(StoreFeatureKeys.Delivery, true);
        // WhatsApp deliberately unscripted (unentitled, and left unconfigured
        // below — an unentitled enable is impossible by design, ST-07);
        // delivery is entitled but deliberately NOT configured below.
        // OB-07: dine-in on an open branch needs an active table.
        Assert.True((await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("T1"))).IsSuccess);
        var channels = await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(true, true, false));
        Assert.True(channels.IsSuccess, channels.Failure?.Message);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        var main = Assert.Single(profile!.Branches);
        Assert.True(main.Channels.DineIn);        // entitled ∧ configured ∧ open
        Assert.True(main.Channels.Takeaway);      // entitled ∧ configured ∧ open
        Assert.False(main.Channels.WhatsAppOrdering); // neither entitled nor configured
        Assert.False(main.Channels.Delivery);     // entitled but NOT configured
    }

    [Fact]
    public async Task Public_delivery_channel_also_requires_cod_on_and_an_active_area()
    {
        // E-03/E-04: entitled ∧ enabled ∧ open is not enough — cash on
        // delivery off or no live delivery area makes every delivery
        // order refuse, so channels.delivery must read false (the
        // facts are already public on this projection: paymentMethods
        // and the area geometry — no new oracle).
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branch.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.Delivery, true);

        async Task<bool> DeliveryChannelAsync()
        {
            var profile = await PublicWithDelivery().GetPublicProfileAsync(slug, Instant);
            var main = Assert.Single(profile!.Branches);
            Assert.True(main.Availability.IsOpen);
            return main.Channels.Delivery;
        }

        // Positive control: enabled + radius area + COD on (default).
        _delivery.Set(branch.Id, enabled: true, fee: 150m, radius: 5m);
        Assert.True(await DeliveryChannelAsync());

        // COD off: ineligible however good the area is.
        Assert.True((await Service().UpdateBranchPaymentMethodsAsync(branch.Id,
            new UpdateBranchPaymentMethodsRequest(true, false))).IsSuccess);
        Assert.False(await DeliveryChannelAsync());
        Assert.True((await Service().UpdateBranchPaymentMethodsAsync(branch.Id,
            new UpdateBranchPaymentMethodsRequest(true, true))).IsSuccess);
        Assert.True(await DeliveryChannelAsync());

        // Enabled with no area at all: fail closed, never unlimited.
        _delivery.Set(branch.Id, enabled: true, fee: 150m, radius: null);
        Assert.False(await DeliveryChannelAsync());

        // Malformed legacy polygon (< 3 points) with a stale radius
        // behind it: still no area.
        _delivery.Set(branch.Id, enabled: true, fee: 150m, radius: 5m,
            areaType: DeliveryAreaTypes.Polygon,
            polygon: new[] { new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.54m, 74.38m) });
        Assert.False(await DeliveryChannelAsync());

        // A real drawn ring is an active area.
        _delivery.Set(branch.Id, enabled: true, fee: 150m, radius: 5m,
            areaType: DeliveryAreaTypes.Polygon,
            polygon: new[]
            {
                new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.50m, 74.38m),
                new GeoPointDto(31.54m, 74.38m)
            });
        Assert.True(await DeliveryChannelAsync());

        // Zones saved but all off: the legacy echo never resurrects.
        DeliveryZoneDto Zone(bool active) => new(Guid.NewGuid(), branch.Id, "Main",
            DeliveryZoneShapeTypes.Circle, null, 5m, active, false,
            Guid.NewGuid(), DateTime.UtcNow, null);
        _delivery.Set(branch.Id, enabled: true, fee: 150m, radius: 5m,
            zones: new[] { Zone(active: false) });
        Assert.False(await DeliveryChannelAsync());
        _delivery.Set(branch.Id, enabled: true, fee: 150m, radius: 5m,
            zones: new[] { Zone(active: false), Zone(active: true) });
        Assert.True(await DeliveryChannelAsync());
    }

    [Fact]
    public async Task A_closed_branch_projects_no_eligible_channel_even_when_entitled_and_configured()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch"); // no hours: closed at the instant
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        // OB-07: dine-in on an open branch needs an active table.
        Assert.True((await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("T1"))).IsSuccess);
        var channels = await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(true, false, false));
        Assert.True(channels.IsSuccess, channels.Failure?.Message);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        var main = Assert.Single(profile!.Branches);
        Assert.False(main.Availability.IsOpen);
        Assert.False(main.Channels.DineIn); // the open leg fails: eligibility is an AND
    }

    [Fact]
    public async Task An_unentitled_channel_projects_false_even_when_configured_and_open()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branch.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        // OB-07: dine-in on an open branch needs an active table.
        Assert.True((await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("T1"))).IsSuccess);
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(true, false, false))).IsSuccess);
        // Downgrade: the plan loses dine-in AFTER configuration (config kept).
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, false);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        var main = Assert.Single(profile!.Branches);
        Assert.True(main.Availability.IsOpen);
        Assert.False(main.Channels.DineIn); // configured-but-not-entitled reads as a plain false
    }

    // ------------------------------------------------------------- contacts

    [Fact]
    public async Task Branch_contacts_are_own_copies_only_C_A07()
    {
        var (_, slug) = await SetupStoreAsync();
        await AddBranchAsync("Main Branch"); // seed gives it its own phone (C-A07)
        var withOverride = await Service().CreateBranchAsync(
            new CreateBranchRequest("Override Branch", Phone: "03215556666", WhatsAppNumber: "03217778888"));
        Assert.True(withOverride.IsSuccess, withOverride.Failure?.Message);
        await CompletenessSeed.OpenBranchAsync(Service(), _entitlements, withOverride.Value!.Id);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        Assert.Equal(2, profile!.Branches.Count);
        var main = profile.Branches.Single(x => x.IsMain);
        // C-A07: branch-own copy only — the store's numbers never leak in.
        Assert.Equal("+92 300 1234567", main.Phone);
        Assert.Null(main.WhatsAppNumber);
        var over = profile.Branches.Single(x => !x.IsMain);
        Assert.Equal("03215556666", over.Phone);
        Assert.Equal("+923217778888", over.WhatsAppNumber);
    }

    // ---------------------------------------------------------- digital menu

    [Fact]
    public async Task Digital_menu_defaults_false_and_follows_the_entitlement_only()
    {
        var (_, slug) = await SetupStoreAsync();

        var before = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.NotNull(before);
        Assert.False(before!.DigitalMenuEnabled); // unconfigured key: fail closed, profile still serves

        _entitlements.ScriptBoolean(StoreFeatureKeys.DigitalMenu, true);
        var after = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.True(after!.DigitalMenuEnabled);
    }

    [Fact]
    public async Task Digital_menu_fails_closed_when_subscription_is_down_but_the_profile_still_serves()
    {
        var (_, slug) = await SetupStoreAsync();
        _entitlements.ThrowOnRead = true;

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(profile);
        Assert.False(profile!.DigitalMenuEnabled);
    }

    // ------------------------------------------------------------ NFR-001

    /// <summary>Counts EF commands issued while a delegate runs (the ST-08
    /// interceptor precedent), so the batched-load budget is a test, not a
    /// comment. BOTH reader paths are overridden, exactly as in
    /// StoreQrServiceTests: the resolver reads asynchronously, and EF routes
    /// async reads through ReaderExecutingAsync alone — a sync-only override
    /// counts zero forever (the CI #171 defect: the budget tests measured a
    /// disconnected counter, and the branch-count-invariance test passed
    /// vacuously at 0 == 0).</summary>
    private sealed class CountingInterceptor : DbCommandInterceptor
    {
        public int Commands;
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Commands++;
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands++;
            return ValueTask.FromResult(result);
        }
    }

    private (IStorePublicProfile Profile, CountingInterceptor Counter) CountedProfile()
    {
        var interceptor = new CountingInterceptor();
        var options = _testDb.Builder<StoreDbContext>(_connection).AddInterceptors(interceptor).Options;
        var countingDb = new StoreDbContext(options, _tenant);
        return (new StoreResolver(countingDb, _tenantStatus, new StoreEntitlementGate(_entitlements)), interceptor);
    }

    [Fact]
    public async Task Profile_resolution_stays_within_the_batched_query_budget()
    {
        var (_, slug) = await SetupStoreAsync();
        var first = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(first.Id);
        await AddBranchAsync("Second Branch");
        await AddBranchAsync("Third Branch");

        var (profile, counter) = CountedProfile();
        var result = await profile.GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(result);
        Assert.Equal(3, result!.Branches.Count);
        // STR-NFR-001: slug (1) + branches (1) + weekly hours batched (1) +
        // special hours batched (1) = 4 Store queries for any branch count.
        // A5a (completion program) adds exactly ONE more constant probe —
        // the published theme config by UNIQUE(StoreId) — for a total of
        // 6 after the policy-publication capability probe, still independent
        // of branch count (the budget's purpose: no
        // per-branch N+1). The tenant-status check and the entitlement
        // reader calls (5 keys, one per key per scope) run on OTHER
        // modules' contexts and are deliberately outside this count.
        Assert.Equal(6, counter.Commands);
    }

    [Fact]
    public async Task The_query_count_does_not_grow_with_the_branch_count()
    {
        // The strong form of the budget (QA pass): a per-branch hours loop
        // turns the profile into 2+2N queries — the count with one branch
        // must EQUAL the count with three.
        var (_, slug) = await SetupStoreAsync();
        var first = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(first.Id);

        var (oneProfile, oneCounter) = CountedProfile();
        Assert.NotNull(await oneProfile.GetPublicProfileAsync(slug, Instant));

        await AddBranchAsync("Second Branch");
        await AddBranchAsync("Third Branch");
        var (threeProfile, threeCounter) = CountedProfile();
        var three = await threeProfile.GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(three);
        Assert.Equal(3, three!.Branches.Count);
        Assert.Equal(oneCounter.Commands, threeCounter.Commands);
    }

    [Fact]
    public async Task A_malformed_slug_costs_zero_queries_and_an_unknown_slug_stops_at_two()
    {
        await SetupStoreAsync();
        var (profile, counter) = CountedProfile();

        Assert.Null(await profile.GetPublicProfileAsync("!!", Instant));
        Assert.Equal(0, counter.Commands); // the syntactic gate answers before any query

        Assert.Null(await profile.GetPublicProfileAsync("never-existed", Instant));
        Assert.Equal(2, counter.Commands); // slug probe + alias probe, then stop — no branch/hours work
    }

    // ------------------------------------------------- aliases, continued

    [Fact]
    public async Task An_alias_chain_resolves_every_hop_to_the_canonical_profile()
    {
        var (_, slugA) = await SetupStoreAsync();
        await AddBranchAsync("Main Branch");
        Assert.True((await Service().ChangeSlugAsync(new ChangeStoreSlugRequest("chain-b"))).IsSuccess);
        Assert.True((await Service().ChangeSlugAsync(new ChangeStoreSlugRequest("chain-c"))).IsSuccess);

        var canonical = await Public().GetPublicProfileAsync("chain-c", Instant);
        Assert.NotNull(canonical);
        // Structural equality: an alias fetch is the canonical fetch, value
        // for value (record equality cannot say this — the DTOs carry list
        // members, which records compare by reference; see AssertProfileEqual).
        AssertProfileEqual(canonical!, (await Public().GetPublicProfileAsync(slugA, Instant))!);
        AssertProfileEqual(canonical!, (await Public().GetPublicProfileAsync("chain-b", Instant))!);
        Assert.Equal("chain-c", canonical!.Slug);
    }

    // ------------------------------------------------------------- no cache

    [Fact]
    public async Task Nothing_is_cached_a_suspension_darkens_the_surface_immediately()
    {
        var (_, slug) = await SetupStoreAsync();
        var profile = Public(); // ONE resolver instance across all three reads
        Assert.NotNull(await profile.GetPublicProfileAsync(slug, Instant));

        Assert.True((await Service().SuspendAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.Null(await profile.GetPublicProfileAsync(slug, Instant)); // STR-NFR-004: no stale answer

        Assert.True((await Service().ReactivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.NotNull(await profile.GetPublicProfileAsync(slug, Instant));
    }

    // ------------------------------------------- fail-closed legs, continued

    [Fact]
    public async Task An_unwired_entitlement_gate_leaves_the_profile_up_with_every_leg_false()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branch.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        // OB-07: dine-in on an open branch needs an active table.
        Assert.True((await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("T1"))).IsSuccess);
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id,
            new UpdateBranchChannelsRequest(true, false, false))).IsSuccess);

        IStorePublicProfile unwired = new StoreResolver(_db, _tenantStatus, entitlements: null);
        var profile = await unwired.GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(profile);
        Assert.False(profile!.DigitalMenuEnabled);
        var main = Assert.Single(profile.Branches);
        Assert.True(main.Availability.IsOpen);   // hours are Store's own data — still projected
        Assert.False(main.Channels.DineIn);      // but no leg grants without the gate
    }

    [Fact]
    public async Task A_mistyped_digital_menu_entitlement_reads_false()
    {
        var (_, slug) = await SetupStoreAsync();
        _entitlements.ScriptNumeric(StoreFeatureKeys.DigitalMenu, 1); // Numeric shape for a Boolean key

        var profile = await Public().GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(profile);
        Assert.False(profile!.DigitalMenuEnabled);
    }

    [Fact]
    public async Task A_downgraded_channel_is_indistinguishable_from_a_never_configured_one()
    {
        // Store A: dine-in configured, then the entitlement is revoked.
        var (_, slugA) = await SetupStoreAsync();
        var branchA = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branchA.Id);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        _entitlements.ScriptBoolean(StoreFeatureKeys.Takeaway, true);
        // OB-07: dine-in on an open branch needs an active table.
        Assert.True((await Service().CreateTableAsync(branchA.Id,
            new CreateBranchTableRequest("T1"))).IsSuccess);
        Assert.True((await Service().UpdateBranchChannelsAsync(branchA.Id,
            new UpdateBranchChannelsRequest(true, true, false))).IsSuccess);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, false); // the downgrade

        // Store B: dine-in never configured (and now equally unentitled).
        var (_, slugB) = await SetupStoreAsync();
        var branchB = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branchB.Id);
        // C-A05: an Active branch keeps >=1 channel, so B keeps takeaway
        // (matching A's surviving channel) and never configures dine-in.
        Assert.True((await Service().UpdateBranchChannelsAsync(branchB.Id,
            new UpdateBranchChannelsRequest(false, true, false))).IsSuccess);

        var a = await Public().GetPublicProfileAsync(slugA, Instant);
        var b = await Public().GetPublicProfileAsync(slugB, Instant);

        // The public shapes are identical: the downgrade is not visible
        // (D-051(g)) — the legs never travel, only the composed false.
        Assert.Equal(Assert.Single(b!.Branches).Channels, Assert.Single(a!.Branches).Channels);
        AssertAvailabilityEqual(Assert.Single(b.Branches).Availability, Assert.Single(a.Branches).Availability);
    }

    [Fact]
    public async Task The_branch_list_item_and_the_branch_page_are_the_same_projection()
    {
        var (_, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branch.Id);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);
        var page = await Public().GetPublicBranchAsync(slug, branch.Code, Instant);

        Assert.NotNull(page);
        AssertBranchEqual(Assert.Single(profile!.Branches), page!);
    }

    // ------------------------------------------------------- sentinel scan

    [Fact]
    public async Task The_serialized_profile_contains_no_internal_values()
    {
        var (tenantId, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        await SetSaturdayHoursAsync(branch.Id);
        // An operator note on a special date inside the load window: internal
        // text that must never travel (STR-FR-019 — verdict only).
        var special = await Service().UpdateBranchSpecialHoursAsync(branch.Id, new UpdateBranchSpecialHoursRequest(
            new DateOnly(2026, 12, 6), false,
            new[] { new BranchHoursIntervalDto(new TimeOnly(10, 0), new TimeOnly(14, 0)) },
            "renovation-secret-marker"));
        Assert.True(special.IsSuccess, special.Failure?.Message);
        var store = await Service().GetCurrentStoreAsync();
        Assert.True(store.IsSuccess);

        var profile = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.NotNull(profile);
        var json = System.Text.Json.JsonSerializer.Serialize(profile);

        Assert.DoesNotContain(tenantId.ToString(), json);
        Assert.DoesNotContain(store.Value!.Id.ToString(), json);
        Assert.DoesNotContain(branch.Id.ToString(), json);
        Assert.DoesNotContain("renovation-secret-marker", json);
        Assert.DoesNotContain("ordering.dine_in", json);
        Assert.DoesNotContain("store.digital_menu", json);
        Assert.DoesNotContain("TenantId", json);
        Assert.DoesNotContain("IsEntitled", json);
        Assert.DoesNotContain("IsConfigured", json);
        Assert.DoesNotContain("TokenHash", json);
    }

    // ------------------------------------------- IStorePublicLookup (Catalog P4)

    private IStorePublicLookup Lookup() => new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));

    [Fact]
    public async Task Public_lookup_answers_the_identity_of_a_visible_store_and_its_active_branch()
    {
        var (tenantId, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");

        var store = await Lookup().GetPublicStoreAsync(slug);
        Assert.NotNull(store);
        Assert.Equal(tenantId, store!.TenantId);
        Assert.Equal(slug, store.Slug);

        var identity = await Lookup().GetPublicBranchIdentityAsync(slug, branch.Code);
        Assert.NotNull(identity);
        Assert.Equal(branch.Id, identity!.BranchId);
        Assert.Equal(branch.Code, identity.Code);
        Assert.True(identity.IsMain);
        Assert.Equal("Asia/Karachi", identity.Timezone);
    }

    [Fact]
    public async Task Public_lookup_answers_the_same_null_for_hidden_stores_and_unknown_codes()
    {
        var (_, slug) = await SetupStoreAsync();
        await AddBranchAsync("Main Branch");

        Assert.Null(await Lookup().GetPublicStoreAsync("no-such-store"));
        Assert.Null(await Lookup().GetPublicBranchIdentityAsync(slug, "no-such-code"));
        Assert.Null(await Lookup().GetPublicBranchIdentityAsync("no-such-store", "main"));
        Assert.Null(await Lookup().GetPublicBranchIdentityAsync(slug, "!!bad code!!"));

        // A store that was never published (IsPublic false) is invisible here too.
        var (_, draftSlug) = await SetupStoreAsync(publish: false);
        Assert.Null(await Lookup().GetPublicStoreAsync(draftSlug));
    }

    [Fact]
    public async Task Public_lookup_hides_a_store_whose_tenant_is_not_active()
    {
        var (tenantId, slug) = await SetupStoreAsync();
        var branch = await AddBranchAsync("Main Branch");
        _tenantStatus.NonActive.Add(tenantId);

        Assert.Null(await Lookup().GetPublicStoreAsync(slug));
        Assert.Null(await Lookup().GetPublicBranchIdentityAsync(slug, branch.Code));
    }
}
