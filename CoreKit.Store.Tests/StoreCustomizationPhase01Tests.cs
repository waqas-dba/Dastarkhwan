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
/// Store customization Phase 0+1 (owner-approved 2026-12-21): social
/// links + announcement (ungated, domain/length validated, public
/// projection with server-evaluated expiry), public store/branch
/// email, theme v=1 with optional-member tolerance, the four new
/// colours, inert showBranches/section positions removed, cover
/// visibility unified with the cover picture (immediate, ungated),
/// branding media ownership + deletion clearing, draft-save
/// concurrency, history/timestamps, and downgrade truth (draft-only
/// never blocks).
/// </summary>
public sealed class StoreCustomizationPhase01Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;
    private Guid _tenantId;

    public StoreCustomizationPhase01Tests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service() => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time,
        new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    private StoreResolver Resolver() =>
        new(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));

    private static readonly DateTime Instant = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

    private async Task<string> SetupAsync(bool entitled = false)
    {
        _tenantId = Guid.NewGuid();
        _knownTenants.Add(_tenantId);
        _tenant.Id = _tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        if (entitled)
            _entitlements.ScriptBoolean(StoreFeatureKeys.StorefrontCustomization, true);
        var slug = $"custom-store-{++_setupCount}";
        Assert.True((await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", slug))).IsSuccess);
        Assert.True((await Service().UpdateProfileAsync(Profile())).IsSuccess);
        Assert.True((await Service().ActivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        return slug;
    }

    private static UpdateStoreProfileRequest Profile(
        string? facebook = null, string? instagram = null, string? tiktok = null, string? youtube = null,
        string? announcement = null, bool announcementOn = false, DateTime? announcementEnds = null) => new(
        "Karachi Kitchen", null, null, "+92 300 1234567", null,
        "hello@karachi.example", null, "PKR", "en-PK", true, StoreBusinessType.Restaurant,
        FacebookUrl: facebook, InstagramUrl: instagram, TiktokUrl: tiktok, YoutubeUrl: youtube,
        AnnouncementText: announcement, AnnouncementEnabled: announcementOn,
        AnnouncementEndsAtUtc: announcementEnds);

    private string OwnMedia(string ext = "png") => $"/media/files/{_tenantId:N}/{Guid.NewGuid():N}.{ext}";

    [Fact]
    public async Task Social_links_are_ungated_domain_validated_and_projected_with_email()
    {
        var slug = await SetupAsync(entitled: false); // no customization entitlement
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest(
            "Main", Email: "main@karachi.example"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        await CompletenessSeed.OpenBranchAsync(Service(), _entitlements, branch.Value!.Id);

        var saved = await Service().UpdateProfileAsync(Profile(
            facebook: "https://www.facebook.com/karachikitchen",
            instagram: "https://instagram.com/karachi.kitchen",
            tiktok: "https://www.tiktok.com/@karachikitchen",
            youtube: "https://www.youtube.com/@KarachiKitchen"));
        Assert.True(saved.IsSuccess, saved.Failure?.Message);
        Assert.Equal("https://www.facebook.com/karachikitchen", saved.Value!.FacebookUrl);

        var profile = await Resolver().GetPublicProfileAsync(slug, Instant);
        Assert.NotNull(profile);
        Assert.Equal("hello@karachi.example", profile!.Email);
        Assert.Equal("https://instagram.com/karachi.kitchen", profile.InstagramUrl);
        Assert.Equal("https://www.tiktok.com/@karachikitchen", profile.TiktokUrl);
        Assert.Equal("https://www.youtube.com/@KarachiKitchen", profile.YoutubeUrl);
        Assert.Equal("main@karachi.example", Assert.Single(profile.Branches).Email);
    }

    [Theory]
    [InlineData("https://facebook.com.evil.example/karachi")] // lookalike host
    [InlineData("https://evilfacebook.com/karachi")]
    [InlineData("http://www.facebook.com/karachi")]          // https only
    [InlineData("https://www.facebook.com/")]                // bare homepage
    [InlineData("https://www.instagram.com/karachi")]        // wrong platform field
    [InlineData("facebook.com/karachi")]                     // not absolute
    public async Task A_social_link_off_its_platform_host_is_refused(string facebook)
    {
        await SetupAsync();
        var result = await Service().UpdateProfileAsync(Profile(facebook: facebook));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task Announcement_projects_only_while_on_and_not_expired()
    {
        var slug = await SetupAsync();
        var ends = Instant.AddDays(2);
        Assert.True((await Service().UpdateProfileAsync(Profile(
            announcement: "Closed on Friday", announcementOn: true,
            announcementEnds: ends))).IsSuccess);

        Assert.Equal("Closed on Friday",
            (await Resolver().GetPublicProfileAsync(slug, Instant))!.AnnouncementText);
        Assert.Equal("Closed on Friday",
            (await Resolver().GetPublicProfileAsync(slug, ends.AddSeconds(-1)))!.AnnouncementText);
        // At the auto-off instant it is already off; after, likewise.
        Assert.Null((await Resolver().GetPublicProfileAsync(slug, ends))!.AnnouncementText);
        Assert.Null((await Resolver().GetPublicProfileAsync(slug, ends.AddDays(1)))!.AnnouncementText);

        // Switched off: text is kept for the owner, never projected.
        Assert.True((await Service().UpdateProfileAsync(Profile(
            announcement: "Closed on Friday", announcementOn: false))).IsSuccess);
        Assert.Null((await Resolver().GetPublicProfileAsync(slug, Instant))!.AnnouncementText);
        Assert.Equal("Closed on Friday", (await Service().GetCurrentStoreAsync()).Value!.AnnouncementText);
    }

    [Fact]
    public async Task Announcement_length_blank_on_and_past_stop_date_are_refused()
    {
        await SetupAsync();
        var tooLong = await Service().UpdateProfileAsync(Profile(
            announcement: new string('x', 81), announcementOn: true));
        Assert.Equal("store.validation", tooLong.Failure!.Code);

        var blankOn = await Service().UpdateProfileAsync(Profile(announcementOn: true));
        Assert.Equal("store.validation", blankOn.Failure!.Code);

        var pastStop = await Service().UpdateProfileAsync(Profile(
            announcement: "Eid hours", announcementOn: true,
            announcementEnds: Instant.AddMinutes(-1)));
        Assert.Equal("store.validation", pastStop.Failure!.Code);

        var exactly80 = await Service().UpdateProfileAsync(Profile(
            announcement: new string('x', 80), announcementOn: true));
        Assert.True(exactly80.IsSuccess, exactly80.Failure?.Message);
    }

    [Fact]
    public async Task Youtu_be_short_links_are_accepted_like_the_frontend()
    {
        await SetupAsync();
        var saved = await Service().UpdateProfileAsync(Profile(
            youtube: "https://youtu.be/abc123"));
        Assert.True(saved.IsSuccess, saved.Failure?.Message);
        Assert.Equal("https://youtu.be/abc123", saved.Value!.YoutubeUrl);
        // Bare short host still names no shop.
        var bare = await Service().UpdateProfileAsync(Profile(youtube: "https://youtu.be/"));
        Assert.Equal("store.validation", bare.Failure!.Code);
    }

    [Fact]
    public async Task An_expired_announcement_does_not_trap_unrelated_profile_edits()
    {
        await SetupAsync();
        var ends = Instant.AddHours(1);
        Assert.True((await Service().UpdateProfileAsync(Profile(
            announcement: "Eid hours", announcementOn: true,
            announcementEnds: ends))).IsSuccess);

        // Time passes; the message stops showing on its own.
        _time.Now = _time.Now.AddHours(2);

        // Unrelated edit resending the expired announcement unchanged passes.
        var unrelated = await Service().UpdateProfileAsync(Profile(
            facebook: "https://www.facebook.com/karachikitchen",
            announcement: "Eid hours", announcementOn: true,
            announcementEnds: ends));
        Assert.True(unrelated.IsSuccess, unrelated.Failure?.Message);

        // A newly-set past stop date is still refused.
        var newlyPast = await Service().UpdateProfileAsync(Profile(
            announcement: "Eid hours", announcementOn: true,
            announcementEnds: ends.AddMinutes(30)));
        Assert.Equal("store.validation", newlyPast.Failure!.Code);

        // Switching off passes; switching back on with the old past
        // date is a new fiction and is refused.
        Assert.True((await Service().UpdateProfileAsync(Profile(
            announcement: "Eid hours", announcementOn: false,
            announcementEnds: ends))).IsSuccess);
        var backOn = await Service().UpdateProfileAsync(Profile(
            announcement: "Eid hours", announcementOn: true,
            announcementEnds: ends));
        Assert.Equal("store.validation", backOn.Failure!.Code);
    }

    [Theory]
    [InlineData("navy")]
    [InlineData("plum")]
    [InlineData("rust")]
    [InlineData("olive")]
    public async Task The_four_new_colours_are_in_the_allowlist(string colour)
    {
        await SetupAsync(entitled: true);
        var result = await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig(
                "classic", colour, colour, true, true, new[] { "about", "menu" })));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(colour, result.Value!.Draft!.PrimaryColor);
        Assert.Equal(1, result.Value.Draft.V);
    }

    [Fact]
    public async Task Inert_section_positions_are_no_longer_accepted()
    {
        await SetupAsync(entitled: true);
        foreach (var order in new[] { new[] { "menu", "hours" }, new[] { "branches" }, new[] { "contact", "menu" } })
        {
            var result = await Service().SaveStorefrontConfigDraftAsync(
                new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig(
                    SectionOrder: order)));
            Assert.Equal("store.validation", result.Failure!.Code);
        }
    }

    [Fact]
    public async Task Legacy_and_future_theme_json_parses_without_resetting_the_theme()
    {
        var slug = await SetupAsync(entitled: true);
        var store = await _db.Stores.SingleAsync();
        _db.StorefrontConfigs.Add(new StorefrontConfig
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, StoreId = store.Id,
            CreatedAtUtc = Instant,
            // Legacy inert members + inert positions + a future member.
            PublishedJson = """{"template":"classic","primaryColor":"navy","accentColor":"olive","showCover":false,"showHours":false,"showAbout":true,"showBranches":false,"sectionOrder":["about","hours","menu","branches"],"futureGlow":true,"v":2}""",
            // Missing optional members fall back per-field.
            DraftJson = """{"primaryColor":"plum","somethingNew":{"nested":1}}"""
        });
        await _db.SaveChangesAsync();

        var theme = (await Resolver().GetPublicProfileAsync(slug, Instant))!.Theme;
        Assert.NotNull(theme);
        Assert.Equal("classic", theme!.Template);
        Assert.Equal("navy", theme.PrimaryColor);
        Assert.False(theme.ShowHours);
        Assert.Equal(new[] { "about", "menu" }, theme.SectionOrder);
        Assert.Equal(1, theme.V);

        var read = await Service().GetStorefrontConfigAsync();
        Assert.Equal("plum", read.Value!.Draft!.PrimaryColor);
        Assert.Equal("modern", read.Value.Draft.Template);
        Assert.Equal(new[] { "menu", "about" }, read.Value.Draft.SectionOrder);
    }

    [Fact]
    public async Task A_stale_draft_save_is_a_plain_conflict_and_a_fresh_one_succeeds()
    {
        await SetupAsync(entitled: true);
        var first = await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig(PrimaryColor: "teal")));
        Assert.True(first.IsSuccess, first.Failure?.Message);

        _time.Now = _time.Now.AddMinutes(5);
        var second = await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig(PrimaryColor: "maroon"),
                ExpectedUpdatedAtUtc: first.Value!.UpdatedAtUtc,
                ExpectedConcurrencyStamp: first.Value.ConcurrencyStamp));
        Assert.True(second.IsSuccess, second.Failure?.Message);

        // The first editor, still holding the old stamp, is refused.
        var stale = await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig(PrimaryColor: "charcoal"),
                ExpectedUpdatedAtUtc: first.Value.UpdatedAtUtc,
                ExpectedConcurrencyStamp: first.Value.ConcurrencyStamp));
        Assert.False(stale.IsSuccess);
        Assert.Equal(409, stale.Failure!.HttpStatus);
        Assert.Equal("store.concurrency_conflict", stale.Failure.Code);
        Assert.Equal("maroon",
            (await Service().GetStorefrontConfigAsync()).Value!.Draft!.PrimaryColor);
    }

    [Fact]
    public async Task Save_publish_save_with_the_returned_updated_at_succeeds()
    {
        // Cross-contract pin (review P1): the editor sends back the
        // DTO's updatedAtUtc + concurrencyStamp. Publish moves
        // updatedAtUtc but NOT draftUpdatedAtUtc, so an editor that
        // sent the draft stamp 409'd on its first save after every
        // publish. The returned updatedAtUtc must carry the whole
        // save -> publish -> save sequence.
        await SetupAsync(entitled: true);
        var saved = await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig(PrimaryColor: "teal")));
        Assert.True(saved.IsSuccess, saved.Failure?.Message);

        _time.Now = _time.Now.AddMinutes(5);
        var published = await Service().PublishStorefrontConfigAsync();
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.NotEqual(published.Value!.DraftUpdatedAtUtc, published.Value.UpdatedAtUtc);

        _time.Now = _time.Now.AddMinutes(5);
        var again = await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig(PrimaryColor: "maroon"),
                ExpectedUpdatedAtUtc: published.Value.UpdatedAtUtc,
                ExpectedConcurrencyStamp: published.Value.ConcurrencyStamp));
        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.Equal("maroon", again.Value!.Draft!.PrimaryColor);
    }

    [Fact]
    public async Task Publish_keeps_timestamps_and_one_step_of_history()
    {
        await SetupAsync(entitled: true);
        Assert.True((await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig(PrimaryColor: "teal")))).IsSuccess);
        var published = await Service().PublishStorefrontConfigAsync();
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.NotNull(published.Value!.DraftUpdatedAtUtc);
        Assert.NotNull(published.Value.PublishedAtUtc);
        Assert.Null(published.Value.PreviousPublished);

        _time.Now = _time.Now.AddHours(1);
        Assert.True((await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig(PrimaryColor: "rust")))).IsSuccess);
        var republished = await Service().PublishStorefrontConfigAsync();
        Assert.Equal("teal", republished.Value!.PreviousPublished!.PrimaryColor);
        Assert.Equal("rust", republished.Value.Published!.PrimaryColor);
    }

    [Fact]
    public async Task Cover_visibility_is_immediate_and_ungated_like_the_picture()
    {
        var slug = await SetupAsync(entitled: false);
        var cover = OwnMedia("jpg");
        var hidden = await Service().UpdateBrandingAsync(
            new UpdateStoreBrandingRequest(null, cover, ShowCover: false));
        Assert.True(hidden.IsSuccess, hidden.Failure?.Message);
        Assert.False(hidden.Value!.ShowCover);
        var profile = await Resolver().GetPublicProfileAsync(slug, Instant);
        Assert.False(profile!.ShowCover);
        Assert.Equal(cover, profile.CoverUrl); // picture kept, visibility off

        // A picture-only replace (null ShowCover) keeps visibility.
        var logo = OwnMedia();
        Assert.True((await Service().UpdateBrandingAsync(
            new UpdateStoreBrandingRequest(logo, cover))).IsSuccess);
        Assert.False((await Resolver().GetPublicProfileAsync(slug, Instant))!.ShowCover);

        var shown = await Service().UpdateBrandingAsync(
            new UpdateStoreBrandingRequest(logo, cover, ShowCover: true));
        Assert.True(shown.Value!.ShowCover);
    }

    [Fact]
    public async Task Branding_rejects_cross_tenant_media_and_grandfathers_legacy_external()
    {
        await SetupAsync();
        var foreign = $"/media/files/{Guid.NewGuid():N}/{Guid.NewGuid():N}.png";
        var cross = await Service().UpdateBrandingAsync(new UpdateStoreBrandingRequest(foreign, null));
        Assert.False(cross.IsSuccess);
        Assert.Equal("store.validation", cross.Failure!.Code);

        // Legacy external logo already stored: resending it unchanged
        // (e.g. while toggling cover visibility) is not trapped.
        var store = await _db.Stores.SingleAsync();
        store.LogoUrl = "https://legacy.example/logo.png";
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var kept = await Service().UpdateBrandingAsync(new UpdateStoreBrandingRequest(
            "https://legacy.example/logo.png", null, ShowCover: false));
        Assert.True(kept.IsSuccess, kept.Failure?.Message);
        // Adopting a NEW external value is still refused.
        var adopted = await Service().UpdateBrandingAsync(new UpdateStoreBrandingRequest(
            "https://legacy.example/other.png", null));
        Assert.False(adopted.IsSuccess);
    }

    [Fact]
    public async Task Deleting_branding_media_clears_the_reference()
    {
        await SetupAsync();
        var logo = OwnMedia();
        var cover = OwnMedia("jpg");
        Assert.True((await Service().UpdateBrandingAsync(
            new UpdateStoreBrandingRequest(logo, cover))).IsSuccess);

        IStoreBrandingMediaReferences references = Service();
        Assert.True(await references.IsBrandingMediaReferencedAsync(_tenantId, logo));
        Assert.True(await references.ClearBrandingMediaReferenceAsync(_tenantId, logo));
        var store = await Service().GetCurrentStoreAsync();
        Assert.Null(store.Value!.LogoUrl);
        Assert.Equal(cover, store.Value.CoverUrl);
        // Idempotent, and another tenant's reference is untouched.
        Assert.False(await references.ClearBrandingMediaReferenceAsync(_tenantId, logo));
        Assert.False(await references.IsBrandingMediaReferencedAsync(Guid.NewGuid(), cover));
    }

    [Fact]
    public async Task Draft_only_theme_does_not_block_downgrade_but_published_does()
    {
        await SetupAsync(entitled: true);
        Assert.True((await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(new StorefrontThemeConfig()))).IsSuccess);
        var draftOnly = await Resolver().GetUsageAsync(_tenantId);
        Assert.False(draftOnly!.UsesStorefrontCustomization);
        Assert.False(draftOnly.HasPublishedTheme);

        Assert.True((await Service().PublishStorefrontConfigAsync()).IsSuccess);
        var published = await Resolver().GetUsageAsync(_tenantId);
        Assert.True(published!.UsesStorefrontCustomization);
        Assert.True(published.HasPublishedTheme);
    }
}
