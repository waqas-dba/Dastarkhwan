using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-01 foundation coverage (D-048): one store per tenant, the profile/branding/slug
/// surface, the validated lifecycle graph and the tenant-scoped audit list. Same harness
/// shape as the Subscription suites: the provider-selectable TestDb harness (D-062) —
/// SQLite in-memory by default, a per-test PostgreSQL scratch database when
/// ConnectionStrings__Default is configured (EnsureCreated either way), a settable
/// tenant, a fixed clock — advanced explicitly where an assertion depends on time
/// ordering. On SQLite the advisory lock is skipped, so SQLite proves the unique indexes
/// and every sequential path; the PostgreSQL mode is what executes the lock itself.
/// </summary>
public sealed class StoreServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();

    public StoreServiceTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service(IStorePermissionChecker? checker, bool withActor = true, bool withLookup = true)
    {
        // Harness fake with instance-carried actor state (the D-097 standard) —
        // never a fresh real HttpContextAccessor, whose shared static AsyncLocal
        // made this helper's actorless branch read ambient state (latent REL-01 twin).
        var accessor = withActor ? new TestHttpContextAccessor(_actor) : new TestHttpContextAccessor();
        return new StoreService(_db, _tenant, accessor, _time,
            withLookup ? new FakeTenantIdLookup(_knownTenants) : null, checker,
            null, new FakeStoreTenantStatusChecker());
    }

    private static FakeStorePermissionChecker AllowAll => new(allowAll: true);

    private async Task<StoreDto> CreateStoreAsync(Guid tenantId, string name = "Al Noor Restaurant", string? slug = null)
    {
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        var result = await Service(AllowAll).CreateStoreAsync(new CreateStoreRequest(name, slug));
        Assert.True(result.IsSuccess);
        return result.Value!;
    }

    private static UpdateStoreProfileRequest Profile(string name, string? phone = null, string? whatsApp = null,
        StoreBusinessType? businessType = null) => new(
        name, "Short description", "A longer description of the business", phone, whatsApp,
        "hello@example.com", "https://example.com", "PKR", "en-PK", IsPublic: true, BusinessType: businessType);

    [Fact]
    public async Task Create_store_derives_a_normalized_slug_and_starts_as_draft()
    {
        var tenantId = Guid.NewGuid();

        var store = await CreateStoreAsync(tenantId, "Al Noor Restaurant & Grill!");

        Assert.Equal(tenantId, store.TenantId);
        Assert.Equal("al-noor-restaurant-grill", store.Slug);
        Assert.Equal(StoreStatus.Draft, store.Status);
        Assert.Equal("PKR", store.DefaultCurrency);
        Assert.Equal("en-PK", store.DefaultLocale);
        Assert.True(store.IsPublic);
        Assert.Equal(_time.Now.UtcDateTime, store.CreatedAtUtc);
        var audit = await _db.AuditLogs.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal("store.created", audit.Operation);
        Assert.Equal(_actor, audit.ActorId);
    }

    [Fact]
    public async Task Create_store_normalizes_an_explicit_slug()
    {
        var tenantId = Guid.NewGuid();

        var store = await CreateStoreAsync(tenantId, "Whatever Name", "  My SHOP -- Lahore!! ");

        Assert.Equal("my-shop-lahore", store.Slug);
    }

    [Fact]
    public async Task Create_store_twice_for_the_same_tenant_returns_already_exists()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);

        _tenant.Id = tenantId;
        var second = await Service(AllowAll).CreateStoreAsync(new CreateStoreRequest("Second Store", "second-store"));

        Assert.False(second.IsSuccess);
        Assert.Equal("store.already_exists", second.Failure!.Code);
        Assert.Equal(409, second.Failure.HttpStatus);
        Assert.Equal(1, await _db.Stores.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId));
    }

    [Fact]
    public async Task Second_store_row_for_the_same_tenant_violates_the_unique_index()
    {
        // The database backstop behind the advisory-locked creation path: even a caller
        // that bypasses the service cannot persist a second store for one tenant.
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);

        _db.Stores.Add(new Domain.Store
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = "Smuggled", Slug = "smuggled-store",
            DefaultCurrency = "PKR", DefaultLocale = "en-PK", Status = StoreStatus.Draft, CreatedAtUtc = _time.Now.UtcDateTime
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());

        _db.ChangeTracker.Clear();
        Assert.Equal(1, await _db.Stores.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId));
    }

    [Fact]
    public async Task Create_store_with_a_slug_owned_by_another_tenant_returns_slug_taken()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await CreateStoreAsync(tenantA, "Noor", "noor");

        _knownTenants.Add(tenantB);
        _tenant.Id = tenantB;
        var result = await Service(AllowAll).CreateStoreAsync(new CreateStoreRequest("Noor Two", "noor"));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.slug_taken", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Create_store_with_a_reserved_slug_is_rejected()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;

        var result = await Service(AllowAll).CreateStoreAsync(new CreateStoreRequest("Admin", "admin"));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.slug_reserved", result.Failure!.Code);
    }

    [Fact]
    public async Task Create_store_without_a_resolved_tenant_fails()
    {
        _tenant.Id = null;

        var result = await Service(AllowAll).CreateStoreAsync(new CreateStoreRequest("No Tenant"));

        Assert.False(result.IsSuccess);
        Assert.Equal("tenant.required", result.Failure!.Code);
    }

    [Fact]
    public async Task Create_store_for_an_unknown_tenant_is_not_found()
    {
        var tenantId = Guid.NewGuid(); // deliberately NOT registered with the lookup
        _tenant.Id = tenantId;

        var result = await Service(AllowAll).CreateStoreAsync(new CreateStoreRequest("Ghost"));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.tenant_not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Get_current_store_returns_the_tenants_own_store()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var storeA = await CreateStoreAsync(tenantA, "Store A", "store-a");
        await CreateStoreAsync(tenantB, "Store B", "store-b");

        _tenant.Id = tenantA;
        var current = await Service(AllowAll).GetCurrentStoreAsync();

        Assert.True(current.IsSuccess);
        Assert.Equal(storeA.Id, current.Value!.Id);
        Assert.Equal("store-a", current.Value.Slug);
    }

    [Fact]
    public async Task Update_profile_replaces_fields_and_writes_audit()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        var updated = await service.UpdateProfileAsync(Profile("Al Noor — Revised", phone: "+92 300 1234567", whatsApp: "+92 300 1234567"));

        Assert.True(updated.IsSuccess);
        Assert.Equal("Al Noor — Revised", updated.Value!.Name);
        Assert.Equal("+92 300 1234567", updated.Value.Phone);
        // The store's contact and WhatsApp numbers may be the same number (owner's
        // contact-number model): no uniqueness applies to either field. The
        // WhatsApp copy is stored canonical (+92…, audit S7); the display
        // phone keeps the owner's spelling.
        Assert.Equal("+923001234567", updated.Value.WhatsAppNumber);
        Assert.NotNull(updated.Value.UpdatedAtUtc);
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.Operation == "store.profile_updated").SingleAsync();
        Assert.Equal("store", audit.EntityType);
    }

    [Fact]
    public async Task Contact_numbers_may_repeat_across_stores()
    {
        // Repetition is expected, not an error: two different tenants' stores may publish
        // the same phone number (e.g. one operator running both businesses).
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await CreateStoreAsync(tenantA, "Store A", "store-a");
        await CreateStoreAsync(tenantB, "Store B", "store-b");
        var service = Service(AllowAll);

        _tenant.Id = tenantA;
        Assert.True((await service.UpdateProfileAsync(Profile("Store A", phone: "0300 1234567"))).IsSuccess);
        _tenant.Id = tenantB;
        var other = await service.UpdateProfileAsync(Profile("Store B", phone: "0300 1234567"));

        Assert.True(other.IsSuccess);
        Assert.Equal("0300 1234567", other.Value!.Phone);
    }

    [Fact]
    public async Task Update_profile_rejects_an_implausible_phone_and_a_bad_currency()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        var badPhone = await service.UpdateProfileAsync(Profile("Al Noor", phone: "call-me-maybe"));
        Assert.False(badPhone.IsSuccess);
        Assert.Equal("store.validation", badPhone.Failure!.Code);

        var badCurrency = await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Al Noor", null, null, null, null, null, null, "PK", "en-PK", true));
        Assert.False(badCurrency.IsSuccess);
        Assert.Equal("store.validation", badCurrency.Failure!.Code);
    }

    [Fact]
    public async Task Update_branding_rejects_external_and_accepts_own_uploaded_media()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        var relative = await service.UpdateBrandingAsync(new UpdateStoreBrandingRequest("/images/logo.png", null));
        Assert.False(relative.IsSuccess);
        Assert.Equal("store.validation", relative.Failure!.Code);

        var ftp = await service.UpdateBrandingAsync(new UpdateStoreBrandingRequest("ftp://example.com/logo.png", null));
        Assert.False(ftp.IsSuccess);
        Assert.Equal("store.validation", ftp.Failure!.Code);

        // Phase 0: a NEW external logo/cover is refused (ownership).
        var external = await service.UpdateBrandingAsync(new UpdateStoreBrandingRequest(
            "https://cdn.example.com/logo.png", "https://cdn.example.com/cover.jpg"));
        Assert.False(external.IsSuccess);
        Assert.Equal("store.validation", external.Failure!.Code);

        var logo = $"/media/files/{tenantId:N}/{Guid.NewGuid():N}.png";
        var cover = $"/media/files/{tenantId:N}/{Guid.NewGuid():N}.jpg";
        var ok = await service.UpdateBrandingAsync(new UpdateStoreBrandingRequest(logo, cover));
        Assert.True(ok.IsSuccess, ok.Failure?.Message);
        Assert.Equal(logo, ok.Value!.LogoUrl);
        Assert.Equal(cover, ok.Value.CoverUrl);
    }

    [Fact]
    public async Task Change_slug_retains_the_old_slug_as_a_permanent_alias()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var store = await CreateStoreAsync(tenantA, "Old Name", "old-name");
        _tenant.Id = tenantA;
        var service = Service(AllowAll);

        var changed = await service.ChangeSlugAsync(new ChangeStoreSlugRequest("new-name"));
        Assert.True(changed.IsSuccess);
        Assert.Equal("new-name", changed.Value!.Slug);

        var alias = await _db.SlugAliases.SingleAsync(x => x.StoreId == store.Id);
        Assert.Equal("old-name", alias.OldSlug);

        // The retired slug stays taken for everyone else — links under it are A's forever.
        _knownTenants.Add(tenantB);
        _tenant.Id = tenantB;
        var squatter = await Service(AllowAll).CreateStoreAsync(new CreateStoreRequest("Squatter", "old-name"));
        Assert.False(squatter.IsSuccess);
        Assert.Equal("store.slug_taken", squatter.Failure!.Code);

        // Changing back consumes the store's own alias instead of colliding with it.
        _tenant.Id = tenantA;
        var back = await service.ChangeSlugAsync(new ChangeStoreSlugRequest("old-name"));
        Assert.True(back.IsSuccess);
        Assert.Equal("old-name", back.Value!.Slug);
        var aliases = await _db.SlugAliases.Where(x => x.StoreId == store.Id).Select(x => x.OldSlug).ToListAsync();
        Assert.Equal(new[] { "new-name" }, aliases);
    }

    [Fact]
    public async Task Lifecycle_transitions_follow_the_validated_graph()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);
        var request = new ChangeStoreStatusRequest("operator note");

        // The activation completeness gate: the store needs a public contact
        // (business type is optional since the owner ruling of 2026-12-13).
        Assert.True((await service.UpdateProfileAsync(Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: StoreBusinessType.Restaurant))).IsSuccess);

        // Draft cannot be suspended — it never traded.
        var invalid = await service.SuspendAsync(request);
        Assert.False(invalid.IsSuccess);
        Assert.Equal("store.invalid_transition", invalid.Failure!.Code);
        Assert.Equal(409, invalid.Failure.HttpStatus);

        Assert.Equal(StoreStatus.Active, (await service.ActivateAsync(request)).Value!.Status);
        Assert.Equal(StoreStatus.Suspended, (await service.SuspendAsync(request)).Value!.Status);
        Assert.Equal(StoreStatus.Active, (await service.ReactivateAsync(request)).Value!.Status);
        Assert.Equal(StoreStatus.Closed, (await service.CloseAsync(request)).Value!.Status);

        // Closed is terminal.
        var reopen = await service.ActivateAsync(request);
        Assert.False(reopen.IsSuccess);
        Assert.Equal("store.invalid_transition", reopen.Failure!.Code);

        var operations = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Operation).ToListAsync();
        Assert.Equal(
            new[] { "store.activated", "store.closed", "store.created", "store.profile_updated", "store.reactivated", "store.suspended" },
            operations.Order());
    }

    [Fact]
    public async Task Activation_without_business_type_succeeds_once_a_contact_is_present()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        // Owner ruling 2026-12-13 (supersedes STR-FR-001): business type is
        // optional and never gates activation. The unrelated completeness
        // gate still holds — with no public contact the store cannot open,
        // and the refusal must not name the business type as missing.
        var blocked = await service.ActivateAsync(new ChangeStoreStatusRequest("go live"));
        Assert.False(blocked.IsSuccess);
        Assert.Equal("store.incomplete", blocked.Failure!.Code);
        Assert.Equal(409, blocked.Failure.HttpStatus);
        Assert.Contains("phone or WhatsApp", blocked.Failure.Message);
        Assert.DoesNotContain("kind of business", blocked.Failure.Message);

        // Contact only, business type still unstated: activation succeeds.
        Assert.True((await service.UpdateProfileAsync(Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: null))).IsSuccess);
        var activated = await service.ActivateAsync(new ChangeStoreStatusRequest("go live"));
        Assert.True(activated.IsSuccess, activated.Failure?.Message);
        Assert.Equal(StoreStatus.Active, activated.Value!.Status);
        Assert.Null(activated.Value.BusinessType);
    }

    [Fact]
    public async Task Business_type_can_be_cleared_while_active_or_suspended_and_reactivation_succeeds()
    {
        // Owner ruling 2026-12-13: clearing the business type is allowed in
        // every lifecycle state (the BL-2/D-066 Active/Suspended invariant is
        // retired), and reactivation without a type succeeds.
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);
        var request = new ChangeStoreStatusRequest("operator note");

        Assert.True((await service.UpdateProfileAsync(Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: StoreBusinessType.Restaurant))).IsSuccess);
        Assert.True((await service.ActivateAsync(request)).IsSuccess);

        // Clearing while Active succeeds; the store stays Active.
        var clearWhileActive = await service.UpdateProfileAsync(Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: null));
        Assert.True(clearWhileActive.IsSuccess, clearWhileActive.Failure?.Message);
        Assert.Null(clearWhileActive.Value!.BusinessType);
        Assert.Equal(StoreStatus.Active, clearWhileActive.Value.Status);

        Assert.True((await service.SuspendAsync(request)).IsSuccess);

        // Set then clear while Suspended: both succeed.
        Assert.True((await service.UpdateProfileAsync(Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: StoreBusinessType.Cafe))).IsSuccess);
        var clearWhileSuspended = await service.UpdateProfileAsync(Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: null));
        Assert.True(clearWhileSuspended.IsSuccess, clearWhileSuspended.Failure?.Message);
        Assert.Null(clearWhileSuspended.Value!.BusinessType);

        var reactivated = await service.ReactivateAsync(request);
        Assert.True(reactivated.IsSuccess, reactivated.Failure?.Message);
        Assert.Equal(StoreStatus.Active, reactivated.Value!.Status);
        Assert.Null(reactivated.Value.BusinessType);
    }

    [Fact]
    public async Task Reactivation_without_business_type_succeeds_for_a_legacy_suspended_row()
    {
        // A Suspended row with no business type (legacy data, staged here
        // directly on the row) reactivates freely: business type is optional
        // (owner ruling 2026-12-13). The contact completeness gate is the
        // only store-level requirement and it is satisfied here.
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);
        var request = new ChangeStoreStatusRequest("operator note");

        Assert.True((await service.UpdateProfileAsync(Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: StoreBusinessType.Restaurant))).IsSuccess);
        Assert.True((await service.ActivateAsync(request)).IsSuccess);
        Assert.True((await service.SuspendAsync(request)).IsSuccess);

        var row = await _db.Stores.SingleAsync(x => x.TenantId == tenantId);
        row.BusinessType = null;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var reactivated = await service.ReactivateAsync(request);
        Assert.True(reactivated.IsSuccess, reactivated.Failure?.Message);
        Assert.Equal(StoreStatus.Active, reactivated.Value!.Status);
        Assert.Null(reactivated.Value.BusinessType);
    }

    [Fact]
    public async Task Undefined_business_type_value_is_still_refused_when_supplied()
    {
        // Optional does not mean unvalidated: a supplied value outside the
        // controlled vocabulary is refused and nothing is persisted.
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        var result = await service.UpdateProfileAsync(
            Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: (StoreBusinessType)99));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.validation", result.Failure!.Code);
        Assert.Null((await service.GetCurrentStoreAsync()).Value!.BusinessType);
    }

    [Fact]
    public async Task Business_type_can_still_be_cleared_on_a_draft_store()
    {
        // Clearing on a Draft also succeeds (business type is optional in
        // every state since the owner ruling of 2026-12-13).
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        Assert.True((await service.UpdateProfileAsync(Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: StoreBusinessType.Restaurant))).IsSuccess);
        var cleared = await service.UpdateProfileAsync(Profile("Karachi Kitchen", phone: "+92 300 1234567", businessType: null));
        Assert.True(cleared.IsSuccess);
        Assert.Null(cleared.Value!.BusinessType);
        Assert.Equal(StoreStatus.Draft, cleared.Value.Status);
    }

    [Fact]
    public async Task Profile_validation_enforces_the_currency_and_locale_allow_lists()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        // STR-FR-032 (addendum A3): only the platform's supported sets are accepted.
        var usd = await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, null, null, null, null, "USD", "en-PK", true));
        Assert.False(usd.IsSuccess);
        Assert.Equal("store.validation", usd.Failure!.Code);

        var french = await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, null, null, null, null, "PKR", "fr-FR", true));
        Assert.False(french.IsSuccess);
        Assert.Equal("store.validation", french.Failure!.Code);

        // D-151: Urdu locale removed entirely — ur-PK is refused.
        var urdu = await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, null, null, null, null, "pkr", "UR-pk", true));
        Assert.False(urdu.IsSuccess);
        Assert.Equal("store.validation", urdu.Failure!.Code);
        // Case-insensitive input is stored in its canonical supported form.
        var english = await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, null, null, null, null, "pkr", "EN-pk", true));
        Assert.True(english.IsSuccess);
        Assert.Equal("PKR", english.Value!.DefaultCurrency);
        Assert.Equal("en-PK", english.Value!.DefaultLocale);
    }

    [Fact]
    public async Task List_audit_returns_the_tenants_entries_newest_first()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await CreateStoreAsync(tenantA, "Store A", "store-a");
        await CreateStoreAsync(tenantB, "Store B", "store-b");

        _tenant.Id = tenantA;
        var service = Service(AllowAll);
        _time.Now = _time.Now.AddHours(2); // later than both creations, so ordering is deterministic
        Assert.True((await service.UpdateProfileAsync(Profile("Store A"))).IsSuccess);

        var page = (await service.ListAuditAsync(1, 10)).Value!;

        Assert.Equal(2, page.TotalCount);
        Assert.Equal("store.profile_updated", page.Items[0].Operation);
        Assert.Equal(_time.Now.UtcDateTime, page.Items[0].OccurredAtUtc);
        Assert.Equal("store.created", page.Items[1].Operation);
        Assert.All(page.Items, x => Assert.Equal(tenantA, x.TenantId));
    }

    // ------------------------------------------------------------- store tax (D-118, F1)

    [Fact]
    public async Task Update_store_tax_sets_the_rate_persists_and_audits_once()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        var service = Service(AllowAll);

        var result = await service.UpdateStoreTaxAsync(new UpdateStoreTaxRequest(16.5m));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(16.5m, result.Value!.TaxRatePercent);
        var reread = await service.GetCurrentStoreAsync();
        Assert.Equal(16.5m, reread.Value!.TaxRatePercent); // persisted, not just echoed

        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.Operation == "store.tax_updated")
            .ToListAsync();
        Assert.Single(audit);
    }

    [Fact]
    public async Task Update_store_tax_with_the_current_rate_is_a_no_change_success()
    {
        var tenantId = Guid.NewGuid();
        var store = await CreateStoreAsync(tenantId);
        Assert.Equal(0m, store.TaxRatePercent); // default: not configured charges nothing
        var service = Service(AllowAll);

        var result = await service.UpdateStoreTaxAsync(new UpdateStoreTaxRequest(0m));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        var audits = await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.TenantId == tenantId && x.Operation == "store.tax_updated");
        Assert.Equal(0, audits); // no change: no save, no audit row
    }

    [Fact]
    public async Task Update_store_tax_rejects_out_of_range_and_three_decimal_rates()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        var service = Service(AllowAll);

        foreach (var rate in new[] { -1m, 100.01m, 16.505m })
        {
            var result = await service.UpdateStoreTaxAsync(new UpdateStoreTaxRequest(rate));
            Assert.False(result.IsSuccess, $"rate {rate} should fail");
            Assert.Equal("store.validation", result.Failure!.Code);
            Assert.Equal(400, result.Failure.HttpStatus);
        }

        // The boundary values themselves are legal.
        Assert.True((await service.UpdateStoreTaxAsync(new UpdateStoreTaxRequest(100m))).IsSuccess);
        Assert.True((await service.UpdateStoreTaxAsync(new UpdateStoreTaxRequest(0m))).IsSuccess);
    }

    [Fact]
    public async Task Update_store_tax_without_fresh_store_manage_is_forbidden()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId);
        var checker = new FakeStorePermissionChecker(allowAll: false, StorePermissionNames.View);

        var result = await Service(checker).UpdateStoreTaxAsync(new UpdateStoreTaxRequest(16m));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
    }
}
