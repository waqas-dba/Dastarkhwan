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
/// Storefront theme configuration (completion program, A5a): the
/// allow-list funnel (accept exactly the vocabulary; reject a bad
/// template, a hex colour, an unknown section and a duplicated section
/// as store.validation), the storefront.customization entitlement
/// failing closed on both writes, draft/publish semantics — and above
/// all the visibility rule: the DRAFT IS NEVER PUBLIC. The public
/// profile carries the theme only after publish, and a later draft edit
/// does not move the public theme until it is itself published. Same
/// harness shape as StoreDeliverySettingsTests (TestDb, D-062).
/// </summary>
public sealed class StoreStorefrontConfigTests : IDisposable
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

    public StoreStorefrontConfigTests()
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
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    private IStorePublicProfile Public() => new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));

    private static readonly DateTime Instant = new(2026, 12, 9, 4, 0, 0, DateTimeKind.Utc);

    private static StorefrontThemeConfig ValidConfig() => new(
        "modern", "teal", "saffron-dark", ShowCover: true, ShowHours: true,
        ShowAbout: false, ShowBranches: true,
        new[] { "menu", "about", "hours", "branches", "contact" });

    /// <summary>Creates an Active, public store for a fresh tenant and
    /// scripts the customization entitlement for it. The ambient tenant
    /// is left on the new tenant.</summary>
    private async Task<string> SetupAsync(bool entitled = true)
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        if (entitled)
            _entitlements.ScriptBoolean(StoreFeatureKeys.StorefrontCustomization, true);
        var slug = $"theme-store-{++_setupCount}";
        var store = await Service().CreateStoreAsync(new CreateStoreRequest("Karachi Kitchen", slug));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var profile = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, "+92 300 1234567", null, null, null,
            "PKR", "en-PK", true, StoreBusinessType.Restaurant));
        Assert.True(profile.IsSuccess, profile.Failure?.Message);
        Assert.True((await Service().ActivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        return slug;
    }

    [Fact]
    public async Task A_fresh_store_has_no_draft_and_no_published_config()
    {
        await SetupAsync();
        var result = await Service().GetStorefrontConfigAsync();
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Null(result.Value!.Draft);
        Assert.Null(result.Value.Published);
        Assert.Null(result.Value.UpdatedAtUtc);
    }

    [Fact]
    public async Task Customer_policy_draft_is_private_and_publication_is_immutable_and_hashed()
    {
        var slug = await SetupAsync();
        var firstText = "Ordering Terms\nOrders are paid in cash on delivery.";
        var saved = await Service().SaveCustomerPolicyDraftAsync(CustomerPolicyKind.OrderingTerms,
            new SaveCustomerPolicyDraftRequest(firstText));
        Assert.True(saved.IsSuccess, saved.Failure?.Message);
        Assert.Null(await Public().GetPublishedCustomerPolicyAsync(slug, CustomerPolicyKind.OrderingTerms, Instant));
        var beforePublish = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.False(beforePublish!.HasPublishedOrderingTerms);

        var published = await Service().PublishCustomerPolicyAsync(CustomerPolicyKind.OrderingTerms);
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.Equal(1, published.Value!.Version);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(firstText))).ToLowerInvariant(), published.Value.ContentSha256);
        var publicDoc = await Public().GetPublishedCustomerPolicyAsync(slug, CustomerPolicyKind.OrderingTerms, Instant);
        Assert.Equal(firstText, publicDoc!.Content);
        Assert.True((await Public().GetPublicProfileAsync(slug, Instant))!.HasPublishedOrderingTerms);

        var secondText = "Ordering Terms\nOrders are paid in cash at the counter.";
        Assert.True((await Service().SaveCustomerPolicyDraftAsync(CustomerPolicyKind.OrderingTerms,
            new SaveCustomerPolicyDraftRequest(secondText))).IsSuccess);
        Assert.Equal(firstText, (await Public().GetPublishedCustomerPolicyAsync(slug,
            CustomerPolicyKind.OrderingTerms, Instant))!.Content);
        var second = await Service().PublishCustomerPolicyAsync(CustomerPolicyKind.OrderingTerms);
        Assert.True(second.IsSuccess, second.Failure?.Message);
        Assert.Equal(2, second.Value!.Version);
        Assert.Equal(2, await _db.CustomerPolicyVersions.CountAsync());
    }

    [Fact]
    public async Task Published_policy_reader_by_store_is_kind_general_and_tenant_scoped()
    {
        // Table/QR terms consent reader leg: the kind-general read behind
        // validate exposure + POST /qr/table/policy answers only the
        // exact tenant+store's latest PUBLISHED version per kind.
        await SetupAsync();
        var store = await _db.Stores.SingleAsync();
        IStorePublishedOrderingTermsReader reader =
            new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));

        // Nothing published yet (drafts below must not leak either).
        Assert.Null(await reader.GetPublishedCustomerPolicyByStoreAsync(
            store.TenantId, store.Id, CustomerPolicyKind.OrderingTerms));
        Assert.True((await Service().SaveCustomerPolicyDraftAsync(CustomerPolicyKind.OrderingTerms,
            new SaveCustomerPolicyDraftRequest("Draft terms only."))).IsSuccess);
        Assert.Null(await reader.GetPublishedCustomerPolicyByStoreAsync(
            store.TenantId, store.Id, CustomerPolicyKind.OrderingTerms));

        Assert.True((await Service().PublishCustomerPolicyAsync(CustomerPolicyKind.OrderingTerms)).IsSuccess);
        Assert.True((await Service().SaveCustomerPolicyDraftAsync(CustomerPolicyKind.PrivacyPolicy,
            new SaveCustomerPolicyDraftRequest("We keep your phone for your order only."))).IsSuccess);
        Assert.True((await Service().PublishCustomerPolicyAsync(CustomerPolicyKind.PrivacyPolicy)).IsSuccess);

        var terms = await reader.GetPublishedCustomerPolicyByStoreAsync(
            store.TenantId, store.Id, CustomerPolicyKind.OrderingTerms);
        Assert.Equal(1, terms!.Version);
        Assert.Equal("Draft terms only.", terms.Content);
        var privacy = await reader.GetPublishedCustomerPolicyByStoreAsync(
            store.TenantId, store.Id, CustomerPolicyKind.PrivacyPolicy);
        Assert.Equal(1, privacy!.Version);
        // The ordering-terms convenience read is the same row.
        Assert.Equal(terms.VersionId,
            (await reader.GetPublishedOrderingTermsAsync(store.TenantId, store.Id))!.VersionId);

        // Wrong tenant, wrong store and an undefined kind all answer null.
        Assert.Null(await reader.GetPublishedCustomerPolicyByStoreAsync(
            Guid.NewGuid(), store.Id, CustomerPolicyKind.OrderingTerms));
        Assert.Null(await reader.GetPublishedCustomerPolicyByStoreAsync(
            store.TenantId, Guid.NewGuid(), CustomerPolicyKind.OrderingTerms));
        Assert.Null(await reader.GetPublishedCustomerPolicyByStoreAsync(
            store.TenantId, store.Id, (CustomerPolicyKind)99));
    }

    [Fact]
    public async Task Customer_policy_does_not_publish_html_or_blank_text()
    {
        await SetupAsync();
        var html = await Service().SaveCustomerPolicyDraftAsync(CustomerPolicyKind.PrivacyPolicy,
            new SaveCustomerPolicyDraftRequest("<script>alert(1)</script>"));
        Assert.False(html.IsSuccess);
        Assert.Equal(400, html.Failure!.HttpStatus);
        var blank = await Service().PublishCustomerPolicyAsync(CustomerPolicyKind.PrivacyPolicy);
        Assert.False(blank.IsSuccess);
    }

    [Fact]
    public async Task Saving_a_valid_draft_succeeds_and_normalizes_spelling()
    {
        await SetupAsync();
        var shouted = ValidConfig() with { Template = "Modern", PrimaryColor = "TEAL" };
        var result = await Service().SaveStorefrontConfigDraftAsync(new SaveStorefrontConfigDraftRequest(shouted));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal("modern", result.Value!.Draft!.Template);
        Assert.Equal("teal", result.Value.Draft.PrimaryColor);
        Assert.Null(result.Value.Published); // a draft is not a publication
    }

    [Theory]
    [InlineData("fancy")] // unknown template
    [InlineData("")]      // empty template
    public async Task An_out_of_allowlist_template_is_a_validation_error(string template)
    {
        await SetupAsync();
        var result = await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(ValidConfig() with { Template = template }));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task A_hex_colour_is_a_validation_error_no_arbitrary_css_values()
    {
        await SetupAsync();
        var result = await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(ValidConfig() with { PrimaryColor = "#145A46" }));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task An_unknown_or_duplicated_section_is_a_validation_error()
    {
        await SetupAsync();
        var unknown = await Service().SaveStorefrontConfigDraftAsync(new SaveStorefrontConfigDraftRequest(
            ValidConfig() with { SectionOrder = new[] { "menu", "gallery" } }));
        Assert.Equal("store.validation", unknown.Failure!.Code);

        var duplicated = await Service().SaveStorefrontConfigDraftAsync(new SaveStorefrontConfigDraftRequest(
            ValidConfig() with { SectionOrder = new[] { "menu", "menu" } }));
        Assert.Equal("store.validation", duplicated.Failure!.Code);
    }

    [Fact]
    public async Task Without_the_entitlement_both_writes_fail_closed_and_nothing_is_stored()
    {
        await SetupAsync(entitled: false);
        var save = await Service().SaveStorefrontConfigDraftAsync(new SaveStorefrontConfigDraftRequest(ValidConfig()));
        Assert.False(save.IsSuccess);
        Assert.Equal("store.storefront_not_entitled", save.Failure!.Code);
        Assert.Equal(403, save.Failure.HttpStatus);

        var publish = await Service().PublishStorefrontConfigAsync();
        Assert.Equal("store.storefront_not_entitled", publish.Failure!.Code);

        var read = await Service().GetStorefrontConfigAsync();
        Assert.True(read.IsSuccess, read.Failure?.Message); // the read is not gated
        Assert.Null(read.Value!.Draft);
    }

    [Fact]
    public async Task Publishing_without_a_draft_is_a_validation_error()
    {
        await SetupAsync();
        var result = await Service().PublishStorefrontConfigAsync();
        Assert.False(result.IsSuccess);
        Assert.Equal("store.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task The_draft_is_never_public_and_publish_promotes_it_verbatim()
    {
        var slug = await SetupAsync();
        Assert.True((await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(ValidConfig()))).IsSuccess);

        // Draft saved: the public profile still carries NO theme.
        var beforePublish = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.NotNull(beforePublish);
        Assert.Null(beforePublish!.Theme);

        var published = await Service().PublishStorefrontConfigAsync();
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.Equal(ValidConfig().Template, published.Value!.Published!.Template);

        var afterPublish = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.NotNull(afterPublish!.Theme);
        Assert.Equal("modern", afterPublish.Theme!.Template);
        Assert.Equal("saffron-dark", afterPublish.Theme.AccentColor);
        Assert.Equal(new[] { "menu", "about", "hours", "branches", "contact" }, afterPublish.Theme.SectionOrder);

        // A new draft edit does NOT move the public theme until published.
        Assert.True((await Service().SaveStorefrontConfigDraftAsync(new SaveStorefrontConfigDraftRequest(
            ValidConfig() with { Template = "classic" }))).IsSuccess);
        var afterEdit = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.Equal("modern", afterEdit!.Theme!.Template);
    }

    [Fact]
    public async Task Another_tenant_cannot_see_or_publish_this_stores_config()
    {
        await SetupAsync();
        Assert.True((await Service().SaveStorefrontConfigDraftAsync(
            new SaveStorefrontConfigDraftRequest(ValidConfig()))).IsSuccess);

        // A second tenant with its own store (and its own entitlement)
        // sees only its own — empty — config state, and publishing there
        // cannot reach the first store's draft.
        await SetupAsync();
        var read = await Service().GetStorefrontConfigAsync();
        Assert.True(read.IsSuccess, read.Failure?.Message);
        Assert.Null(read.Value!.Draft);
        var publish = await Service().PublishStorefrontConfigAsync();
        Assert.Equal("store.validation", publish.Failure!.Code); // no draft of ITS OWN
    }
}
