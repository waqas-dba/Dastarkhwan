using System.Globalization;
using System.Text;
using System.Text.Json;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// CSV import/export behavioural coverage (CAT-13/CAT-14), restored under
/// D-090 / audit R-02 (ERR-11): the D-077/D-078 pin file for this surface was
/// lost when the XLSX importer was replaced by the CSV one, leaving the whole
/// staged workflow — stage → review/edit → confirm/discard, plus export —
/// without a single behavioural test while the CI guard floor stayed at 86.
/// These facts pin the CURRENT server-side CSV implementation: staging and
/// its bounds, name matching (one normalized algorithm at stage AND edit —
/// ERR-8), confirm atomicity and idempotent replay (including the persisted
/// skipped count — ERR-14), the confirm-claim gates on edit/discard (ERR-5),
/// formula neutralization on export, and the export → import round trip
/// (ERR-1/ERR-2: the exporter's own file, multi-line descriptions and
/// variant columns included, must stage back cleanly).
/// Same provider-selectable harness as the rest of the suite (D-062).
/// COMPILE-VERIFIED ONLY in the authoring sandbox — the first executed
/// verdict is CI (the standing project caveat).
/// </summary>
public sealed class CatalogImportExportTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogImportExportTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(ICatalogPermissionChecker? checker, bool withActor = true)
    {
        var accessor = withActor ? new TestHttpContextAccessor(_actor) : new TestHttpContextAccessor();
        return new CatalogService(_db, _tenant, accessor, _time, _stores, checker, _tenantStatus, entitlements: new FakeEntitlementReader());
    }

    private static FakeCatalogPermissionChecker AllowAll => new(allowAll: true);

    private StoreSummary SetupTenant(Guid tenantId)
    {
        _tenant.Id = tenantId;
        return _stores.AddStore(tenantId);
    }

    private async Task<CatalogProductDto> CreateProductAsync(Guid tenantId, string name, decimal? basePrice = null,
        string? description = null)
    {
        SetupTenant(tenantId);
        var result = await CatalogSeed.CreateProductAsync(Service(AllowAll),
            new CreateCatalogProductRequest(name, Description: description, BasePrice: basePrice));
        Assert.True(result.IsSuccess);
        return result.Value!;
    }

    private static MemoryStream CsvStream(string csv) => new(Encoding.UTF8.GetBytes(csv));

    private async Task<CatalogResult<CatalogImportSessionDetailDto>> StageAsync(
        CatalogService service, string csv, string fileName = "menu.csv")
    {
        // Since 2026-12-16 an import row must name its group (owner rule);
        // fixtures that do not care about grouping get a "Foods" group
        // column injected. A CSV that already names a section/category
        // column passes through unchanged.
        var lines = csv.Split('\n');
        var header = lines[0].TrimEnd('\r').ToLowerInvariant();
        if (!header.Contains("section") && !header.Contains("category"))
        {
            lines[0] = "section," + lines[0];
            for (var i = 1; i < lines.Length; i++)
                if (lines[i].Trim().Length > 0) lines[i] = "Foods," + lines[i];
            csv = string.Join("\n", lines);
        }
        return await service.StageImportAsync(CsvStream(csv), fileName);
    }

    // ------------------------------------------------------------------ staging

    [Fact]
    public async Task Staging_prunes_abandoned_staged_sessions_past_retention_but_keeps_history_and_fresh_ones()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);

        var abandoned = await StageAsync(service, "name,price\nAbandoned,100\n");
        var confirmed = await StageAsync(service, "name,price\nConfirmed,200\n");
        var fresh = await StageAsync(service, "name,price\nFresh,300\n");
        Assert.True(abandoned.IsSuccess && confirmed.IsSuccess && fresh.IsSuccess);

        // Age two sessions past the 24h retention window. One stays Staged
        // (abandoned); the other becomes Confirmed history.
        var aged = _time.Now.UtcDateTime.AddHours(-25);
        var abandonedId = abandoned.Value!.Session.Id;
        var confirmedId = confirmed.Value!.Session.Id;
        await _db.ImportSessions.Where(x => x.Id == abandonedId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAtUtc, aged));
        await _db.ImportSessions.Where(x => x.Id == confirmedId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.CreatedAtUtc, aged)
                .SetProperty(x => x.Status, CatalogImportStatus.Confirmed));

        var next = await StageAsync(service, "name,price\nNext,400\n");
        Assert.True(next.IsSuccess);

        var remaining = await _db.ImportSessions.Select(x => x.Id).ToListAsync();
        Assert.DoesNotContain(abandonedId, remaining);      // abandoned: pruned
        Assert.Contains(confirmedId, remaining);           // history: kept
        Assert.Contains(fresh.Value!.Session.Id, remaining); // within retention: kept
        Assert.Contains(next.Value!.Session.Id, remaining);
    }

    [Fact]
    public async Task Stage_parses_rows_and_suggests_update_for_a_name_match()
    {
        var tenantId = Guid.NewGuid();
        var burger = await CreateProductAsync(tenantId, "Chicken Burger", 450m);
        var service = Service(AllowAll);

        var staged = await StageAsync(service,
            "name,price\nChicken Burger,500\nVeggie Wrap,250\n");

        Assert.True(staged.IsSuccess);
        var detail = staged.Value!;
        Assert.Equal(CatalogImportStatus.Staged, detail.Session.Status);
        Assert.Equal(2, detail.Session.RowCount);
        var matched = detail.Rows.Single(r => r.ProductName == "Chicken Burger");
        Assert.Equal(burger.Id, matched.MatchedProductId);
        Assert.Null(matched.Error);
        var fresh = detail.Rows.Single(r => r.ProductName == "Veggie Wrap");
        Assert.Null(fresh.MatchedProductId);
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId && x.Operation == "catalog.import_staged");
        Assert.Equal(_actor, audit.ActorId);
    }

    [Fact]
    public async Task Stage_rejects_a_non_csv_file_name()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var staged = await StageAsync(Service(AllowAll), "name\nFries\n", "menu.xlsx");

        Assert.False(staged.IsSuccess);
        Assert.Equal("catalog.import_unsupported_file", staged.Failure!.Code);
        Assert.Equal(400, staged.Failure.HttpStatus);
    }

    [Fact]
    public async Task Stage_rejects_a_file_without_a_name_column()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var staged = await StageAsync(Service(AllowAll), "title,price\nFries,200\n");

        Assert.False(staged.IsSuccess);
        Assert.Equal("catalog.import_unreadable", staged.Failure!.Code);
    }

    [Fact]
    public async Task Stage_rejects_a_file_over_the_byte_limit()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var csv = "name\n" + new string('x', 1_100_000) + "\n";

        var staged = await StageAsync(Service(AllowAll), csv);

        Assert.False(staged.IsSuccess);
        Assert.Equal("catalog.import_too_large", staged.Failure!.Code);
    }

    [Fact]
    public async Task Stage_enforces_the_staged_row_cap()
    {
        // ERR-3: the contract advertises 10,000 staged rows per session; the
        // parser must actually enforce it (the claim previously had no code
        // behind it and the failure branch in StageImportAsync was dead).
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var csv = "name\n" + string.Concat(Enumerable.Repeat("x\n", 10_001));

        var staged = await StageAsync(Service(AllowAll), csv);

        Assert.False(staged.IsSuccess);
        Assert.Equal("catalog.import_too_large", staged.Failure!.Code);
    }

    [Fact]
    public async Task Stage_stages_a_row_with_a_missing_name_and_its_error()
    {
        // ERR-9: a row whose name cell is empty is STAGED with its error for
        // the merchant to fix or skip — never silently dropped.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var staged = await StageAsync(Service(AllowAll), "name,price\n,300\nFries,200\n");

        Assert.True(staged.IsSuccess);
        Assert.Equal(2, staged.Value!.Rows.Count);
        var nameless = staged.Value.Rows[0];
        Assert.Equal(string.Empty, nameless.ProductName);
        Assert.Equal("The product name is missing.", nameless.Error);
        Assert.Null(staged.Value.Rows[1].Error);
    }

    [Fact]
    public async Task Stage_flags_an_unreadable_price_instead_of_silently_nulling_it()
    {
        // ERR-9: a price cell that cannot be read becomes a visible row
        // error, not a silent null the merchant never hears about.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var staged = await StageAsync(Service(AllowAll), "name,price\nFries,abc\n");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Null(row.Price);
        Assert.Equal("The price could not be read.", row.Error);
    }

    [Fact]
    public async Task Stage_flags_a_negative_price_as_a_row_error()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var staged = await StageAsync(Service(AllowAll), "name,price\nFries,-50\n");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal(-50m, row.Price);
        Assert.Equal("The price is negative.", row.Error);
    }

    [Fact]
    public async Task Stage_requires_the_manage_permission()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var viewOnly = new FakeCatalogPermissionChecker(allowed: new[] { CatalogPermissionNames.View });

        var staged = await StageAsync(Service(viewOnly), "name\nFries\n");

        Assert.False(staged.IsSuccess);
        Assert.Equal("catalog.forbidden", staged.Failure!.Code);
        Assert.Equal(403, staged.Failure.HttpStatus);
    }

    [Fact]
    public async Task GetImportSession_does_not_leak_across_stores()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        SetupTenant(tenantA);
        var staged = await StageAsync(Service(AllowAll), "name\nFries\n");
        Assert.True(staged.IsSuccess);

        SetupTenant(tenantB);
        var read = await Service(AllowAll).GetImportSessionAsync(staged.Value!.Session.Id);

        Assert.False(read.IsSuccess);
        Assert.Equal("catalog.not_found", read.Failure!.Code);
        Assert.Equal(404, read.Failure.HttpStatus);
    }

    // ------------------------------------------------------------------ edit / matching

    [Fact]
    public async Task Edit_re_resolves_the_match_from_the_edited_name()
    {
        var tenantId = Guid.NewGuid();
        var burger = await CreateProductAsync(tenantId, "Chicken Burger", 450m);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nMystery Item,300\n");
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Null(row.MatchedProductId);

        var edited = await service.UpdateImportRowAsync(staged.Value.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest("Foods", "chicken burger", null, 300m, CatalogImportRowResolution.Undecided, false));

        Assert.True(edited.IsSuccess);
        Assert.Equal(burger.Id, edited.Value!.MatchedProductId);
    }

    [Fact]
    public async Task Edit_does_not_repoint_a_row_away_from_its_staging_match()
    {
        // ERR-8: staging matches on the normalized name; the edit path used to
        // try an exact-name match FIRST, so with case-variant duplicates in
        // the store ("Fries" and "fries") a mere price edit silently moved
        // the row's match to the other product. One algorithm, both times:
        // the edit must keep the match staging chose for an unchanged name.
        var tenantId = Guid.NewGuid();
        await CreateProductAsync(tenantId, "Fries", 200m);
        await CreateProductAsync(tenantId, "fries", 210m);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nfries,300\n");
        var row = Assert.Single(staged.Value!.Rows);
        Assert.NotNull(row.MatchedProductId);

        var edited = await service.UpdateImportRowAsync(staged.Value.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest("Foods", "fries", null, 350m, CatalogImportRowResolution.Undecided, false));

        Assert.True(edited.IsSuccess);
        Assert.Equal(row.MatchedProductId, edited.Value!.MatchedProductId);
        Assert.Equal(350m, edited.Value.Price);
    }

    [Fact]
    public async Task Edit_clears_the_error_when_the_row_is_fixed()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nFries,-50\n");
        var row = Assert.Single(staged.Value!.Rows);
        Assert.NotNull(row.Error);

        var edited = await service.UpdateImportRowAsync(staged.Value.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest("Foods", "Fries", null, 150m, CatalogImportRowResolution.Undecided, false));

        Assert.True(edited.IsSuccess);
        Assert.Null(edited.Value!.Error);
        Assert.Equal(150m, edited.Value.Price);
    }

    // ------------------------------------------------------------------ confirm

    [Fact]
    public async Task Confirm_adds_new_products_and_places_them_on_the_default_menu()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service,
            "section,name,price\nBurgers,Zinger,550\nSides,Loaded Fries,300\n");
        Assert.True(staged.IsSuccess);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(confirmed.IsSuccess);
        Assert.Equal(2, confirmed.Value!.Applied);
        Assert.Equal(0, confirmed.Value.Skipped);
        var products = await _db.Products.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ToListAsync();
        Assert.Equal(2, products.Count);
        Assert.Contains(products, p => p.Name == "Zinger" && p.BasePrice == 550m);
        var menu = await _db.Menus.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(2, await _db.MenuItems.CountAsync(x => x.MenuId == menu.Id));
        Assert.Contains(await _db.MenuSections.Where(x => x.MenuId == menu.Id).ToListAsync(),
            s => s.Name == "Burgers");
        // Imports land in DRAFT only — nothing is published by a confirm.
        Assert.Null(menu.PublishedSnapshotId);
        var session = await service.GetImportSessionAsync(staged.Value.Session.Id);
        Assert.Equal(CatalogImportStatus.Confirmed, session.Value!.Session.Status);
        Assert.Equal(2, session.Value.Session.AppliedCount);
    }

    [Fact]
    public async Task Confirm_updates_the_matched_product_instead_of_duplicating_it()
    {
        var tenantId = Guid.NewGuid();
        await CreateProductAsync(tenantId, "Chicken Burger", 450m);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nChicken Burger,500\n");

        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(confirmed.IsSuccess);
        Assert.Equal(1, confirmed.Value!.Applied);
        var product = await _db.Products.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(500m, product.BasePrice);
    }

    [Fact]
    public async Task Confirm_is_blocked_by_a_row_error_and_applies_nothing()
    {
        // All-or-nothing (D-078/F-2): a row already known to be unapplyable
        // is answered BEFORE anything is written — the good row in the same
        // file must not slip in.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nGood Product,100\nBad Product,-5\n");

        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());

        Assert.False(confirmed.IsSuccess);
        Assert.Equal("catalog.import_rows_invalid", confirmed.Failure!.Code);
        Assert.Equal(422, confirmed.Failure.HttpStatus);
        Assert.Equal(0, await _db.Products.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId));
        var session = await service.GetImportSessionAsync(staged.Value.Session.Id);
        Assert.Equal(CatalogImportStatus.Staged, session.Value!.Session.Status);
    }

    [Fact]
    public async Task Confirm_skips_rows_the_merchant_resolved_to_skip()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nKeep Me,100\nSkip Me,200\n");
        var skipRow = staged.Value!.Rows.Single(r => r.ProductName == "Skip Me");
        var edited = await service.UpdateImportRowAsync(staged.Value.Session.Id, skipRow.Id,
            new UpdateCatalogImportRowRequest("Foods", "Skip Me", null, 200m, CatalogImportRowResolution.Skip, false));
        Assert.True(edited.IsSuccess);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(confirmed.IsSuccess);
        Assert.Equal(1, confirmed.Value!.Applied);
        Assert.Equal(1, confirmed.Value.Skipped);
        var names = await _db.Products.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Name).ToListAsync();
        Assert.Equal(new[] { "Keep Me" }, names);
    }

    [Fact]
    public async Task Confirm_succeeds_when_the_only_error_row_is_skipped()
    {
        // The ERR-9 interplay: an error row the merchant resolves Skip is
        // moot — it neither blocks the confirm nor applies.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nGood Product,100\nBad Product,-5\n");
        var badRow = staged.Value!.Rows.Single(r => r.ProductName == "Bad Product");
        Assert.NotNull(badRow.Error);
        var edited = await service.UpdateImportRowAsync(staged.Value.Session.Id, badRow.Id,
            new UpdateCatalogImportRowRequest("Foods", "Bad Product", null, -5m, CatalogImportRowResolution.Skip, false));
        Assert.True(edited.IsSuccess);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(confirmed.IsSuccess);
        Assert.Equal(1, confirmed.Value!.Applied);
        Assert.Equal(1, confirmed.Value.Skipped);
        var names = await _db.Products.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Name).ToListAsync();
        Assert.Equal(new[] { "Good Product" }, names);
    }

    [Fact]
    public async Task Confirm_replay_is_idempotent_and_reports_the_original_outcome()
    {
        // ERR-14: the replayed answer must report the ORIGINAL skipped count
        // (persisted at close-out), not a fabricated zero — and must never
        // re-apply anything.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nKeep Me,100\nSkip Me,200\n");
        var skipRow = staged.Value!.Rows.Single(r => r.ProductName == "Skip Me");
        await service.UpdateImportRowAsync(staged.Value.Session.Id, skipRow.Id,
            new UpdateCatalogImportRowRequest("Foods", "Skip Me", null, 200m, CatalogImportRowResolution.Skip, false));
        var first = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(first.IsSuccess);

        var replay = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(replay.IsSuccess);
        Assert.Equal(1, replay.Value!.Applied);
        Assert.Equal(1, replay.Value.Skipped);
        Assert.Equal(1, await _db.Products.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId));
    }

    [Fact]
    public async Task Confirm_two_rows_naming_the_same_new_product_create_one_product()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nDouble Deal,100\nDouble Deal,150\n");

        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(confirmed.IsSuccess);
        Assert.Equal(2, confirmed.Value!.Applied);
        var product = await _db.Products.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(150m, product.BasePrice);
    }

    [Fact]
    public async Task Confirm_creates_variants_only_when_the_merchant_accepts_them()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price,Large\nVeggie Burger,400,600\n");
        var row = Assert.Single(staged.Value!.Rows);
        var candidate = Assert.Single(row.VariantCandidates);
        Assert.Equal("Large", candidate.ColumnName);
        Assert.Equal(600m, candidate.Price);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(confirmed.IsSuccess);
        Assert.Equal(0, await _db.ProductVariants.CountAsync());
    }

    [Fact]
    public async Task Confirm_creates_the_accepted_variant_candidates()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price,Large\nVeggie Burger,400,600\n");
        var row = Assert.Single(staged.Value!.Rows);
        var edited = await service.UpdateImportRowAsync(staged.Value.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest("Foods", "Veggie Burger", null, 400m, CatalogImportRowResolution.Undecided, AcceptVariants: true));
        Assert.True(edited.IsSuccess);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(confirmed.IsSuccess);
        var variant = await _db.ProductVariants.SingleAsync();
        Assert.Equal("Large", variant.Name);
        Assert.Equal(600m, variant.Price);
    }

    [Fact]
    public async Task Confirm_of_a_discarded_session_is_refused()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name\nFries\n");
        var discarded = await service.DiscardImportAsync(staged.Value!.Session.Id);
        Assert.True(discarded.IsSuccess);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());

        Assert.False(confirmed.IsSuccess);
        Assert.Equal("catalog.import_not_staged", confirmed.Failure!.Code);
        Assert.Equal(409, confirmed.Failure.HttpStatus);
    }

    // ------------------------------------------------------------------ discard / claim gates

    [Fact]
    public async Task Discard_closes_the_session_and_is_idempotent()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name\nFries\n");

        var first = await service.DiscardImportAsync(staged.Value!.Session.Id);
        var second = await service.DiscardImportAsync(staged.Value.Session.Id);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        var session = await service.GetImportSessionAsync(staged.Value.Session.Id);
        Assert.Equal(CatalogImportStatus.Discarded, session.Value!.Session.Status);
        Assert.Equal(0, await _db.Products.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId));
    }

    [Fact]
    public async Task Discard_of_a_confirmed_session_is_refused()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nFries,150\n");
        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess);

        var discarded = await service.DiscardImportAsync(staged.Value.Session.Id);

        Assert.False(discarded.IsSuccess);
        Assert.Equal("catalog.import_not_staged", discarded.Failure!.Code);
    }

    [Fact]
    public async Task Edit_on_a_confirmed_session_is_refused()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nFries,150\n");
        var row = Assert.Single(staged.Value!.Rows);
        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess);

        var edited = await service.UpdateImportRowAsync(staged.Value.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest("Foods", "Fries", null, 175m, CatalogImportRowResolution.Undecided, false));

        Assert.False(edited.IsSuccess);
        Assert.Equal("catalog.import_not_staged", edited.Failure!.Code);
    }

    /// <summary>Simulates a confirm in flight: the claim key is set on a
    /// still-Staged session, exactly as the confirm transaction leaves it
    /// while it applies the rows.</summary>
    private async Task ClaimSessionAsync(Guid sessionId)
    {
        var session = await _db.ImportSessions.IgnoreQueryFilters().SingleAsync(x => x.Id == sessionId);
        session.ConfirmationKey = Guid.NewGuid();
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task Discard_is_refused_while_a_confirm_claim_is_outstanding()
    {
        // ERR-5: a discard landing mid-confirm must not close a session whose
        // rows are being applied by the claiming transaction.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name\nFries\n");
        await ClaimSessionAsync(staged.Value!.Session.Id);

        var discarded = await service.DiscardImportAsync(staged.Value.Session.Id);

        Assert.False(discarded.IsSuccess);
        Assert.Equal("catalog.import_confirm_in_progress", discarded.Failure!.Code);
        Assert.Equal(409, discarded.Failure.HttpStatus);
    }

    [Fact]
    public async Task Edit_is_refused_while_a_confirm_claim_is_outstanding()
    {
        // ERR-5: an edit landing mid-confirm must not rewrite rows the
        // claiming transaction is applying.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nFries,150\n");
        var row = Assert.Single(staged.Value!.Rows);
        await ClaimSessionAsync(staged.Value.Session.Id);

        var edited = await service.UpdateImportRowAsync(staged.Value.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest("Foods", "Fries", null, 175m, CatalogImportRowResolution.Undecided, false));

        Assert.False(edited.IsSuccess);
        Assert.Equal("catalog.import_confirm_in_progress", edited.Failure!.Code);
        Assert.Equal(409, edited.Failure.HttpStatus);
    }

    // ------------------------------------------------------------------ export

    /// <summary>Builds a one-product default menu (with a Large variant) and
    /// returns the service plus the product, for the export facts.</summary>
    private async Task<(CatalogService Service, CatalogProductDto Product)> BuildExportMenuAsync(
        Guid tenantId, string productName, string? description, decimal price)
    {
        var product = await CreateProductAsync(tenantId, productName, price, description);
        var service = Service(AllowAll);
        var variant = await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 650m));
        Assert.True(variant.IsSuccess);
        var menu = await service.GetDefaultMenuAsync();
        Assert.True(menu.IsSuccess);
        var section = await service.CreateSectionAsync(menu.Value!.Id,
            new CreateCatalogMenuSectionRequest("Burgers"));
        Assert.True(section.IsSuccess);
        // The description rides on the PLACEMENT, not the product: export
        // projects the menu item's description (CatalogMenuItemDto maps the
        // item row), so the scenario must set it there — an earlier draft of
        // this helper set it only on the product and both export facts would
        // have failed against correct production behaviour (independent
        // review, D-090).
        var item = await CatalogSeed.AddItemAsync(service, menu.Value.Id,
            new CreateCatalogMenuItemRequest(product.Id, section.Value!.Id, Description: description));
        Assert.True(item.IsSuccess);
        return (service, product);
    }

    [Fact]
    public async Task Export_neutralizes_formula_cells_and_keeps_numbers_bare()
    {
        var tenantId = Guid.NewGuid();
        var (service, _) = await BuildExportMenuAsync(
            tenantId, "Plain Fries", "=SUM(A1:A9) hacked", 200m);

        var exported = await service.ExportMenuCsvAsync(null);

        Assert.True(exported.IsSuccess);
        var csv = Encoding.UTF8.GetString(exported.Value!.Content);
        // The formula-leading text cell is quote-prefixed so a spreadsheet
        // renders it as text; the numeric price cell is never prefixed.
        Assert.Contains("'=SUM(A1:A9) hacked", csv);
        // The price cell itself: a bare number carrying the price. Its
        // rendered scale follows the stored value (prices are numeric(18,2),
        // so PostgreSQL renders 200.00 where SQLite text renders 200.0) —
        // the cell is parsed and compared numerically, not string-matched
        // to one provider's incidental rendering (D-094).
        var dataLine = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[1];
        var priceCell = dataLine.Split(',')[3]; // D-151: Urdu Name column removed
        Assert.Equal(200m, decimal.Parse(priceCell, CultureInfo.InvariantCulture));
        Assert.False(priceCell.StartsWith('\''));
        Assert.DoesNotContain("'200", csv);
    }

    [Fact]
    public async Task Export_requires_only_the_view_permission()
    {
        // 01 §4.4: the export carries only view-readable legs (no prep
        // notes), so a view-only role exports; no permission at all is
        // still refused.
        var tenantId = Guid.NewGuid();
        await BuildExportMenuAsync(tenantId, "Plain Fries", null, 200m);
        var viewOnly = new FakeCatalogPermissionChecker(allowed: new[] { CatalogPermissionNames.View });

        var exported = await Service(viewOnly).ExportMenuCsvAsync(null);

        Assert.True(exported.IsSuccess, exported.Failure?.Message);
        Assert.Contains("Plain Fries", Encoding.UTF8.GetString(exported.Value!.Content));

        var none = new FakeCatalogPermissionChecker(allowed: Array.Empty<string>());
        var denied = await Service(none).ExportMenuCsvAsync(null);
        Assert.False(denied.IsSuccess);
        Assert.Equal("catalog.forbidden", denied.Failure!.Code);
    }

    [Fact]
    public async Task Export_then_import_round_trips_the_menu()
    {
        // ERR-1 + ERR-2: the exporter's own file must stage back cleanly —
        // its "Product" header is a name header, its quoted multi-line
        // description survives as ONE field, and its variant column comes
        // back as a candidate carrying the variant's name and price.
        var tenantId = Guid.NewGuid();
        var (service, product) = await BuildExportMenuAsync(
            tenantId, "Chicken Burger", "Line one\nLine two", 450m);
        var exported = await service.ExportMenuCsvAsync(null);
        Assert.True(exported.IsSuccess);

        var staged = await service.StageImportAsync(
            new MemoryStream(exported.Value!.Content), exported.Value.FileName);

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Null(row.Error);
        Assert.Equal("Chicken Burger", row.ProductName);
        Assert.Equal(product.Id, row.MatchedProductId);
        Assert.Equal("Line one\nLine two", row.Description);
        Assert.Equal(450m, row.Price);
        Assert.Equal("Burgers", row.SectionName);
        var candidate = Assert.Single(row.VariantCandidates);
        Assert.Equal("Large", candidate.ColumnName);
        Assert.Equal(650m, candidate.Price);
    }

    [Fact]
    public async Task Export_then_import_round_trips_modifiers()
    {
        // D-146B: extras used to vanish on export. The Modifiers JSON column
        // stages back as the row's modifier-group spec.
        var tenantId = Guid.NewGuid();
        var (service, product) = await BuildExportMenuAsync(
            tenantId, "Chicken Burger", null, 450m);
        var group = await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2));
        Assert.True(group.IsSuccess);
        Assert.True((await service.CreateModifierAsync(product.Id, group.Value!.Id,
            new CreateCatalogModifierRequest("Extra Cheese", PriceDelta: 80m))).IsSuccess);
        Assert.True((await service.CreateModifierAsync(product.Id, group.Value.Id,
            new CreateCatalogModifierRequest("Extra Sauce", PriceDelta: 30m, DisplayOrder: 1))).IsSuccess);

        var exported = await service.ExportMenuCsvAsync(null);
        Assert.True(exported.IsSuccess);
        Assert.Contains("Modifiers", Encoding.UTF8.GetString(exported.Value!.Content));

        var staged = await service.StageImportAsync(
            new MemoryStream(exported.Value.Content), exported.Value.FileName);
        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Null(row.Error);
        var spec = Assert.Single(row.ModifierGroups!);
        Assert.Equal("Extras", spec.Name);
        Assert.Equal(2, spec.MaxSelections);
        Assert.Equal(new[] { "Extra Cheese", "Extra Sauce" },
            spec.Modifiers.Select(m => m.Name).ToArray());
        Assert.Equal(80m, spec.Modifiers[0].PriceDelta);
    }

    [Fact]
    public async Task Stage_flags_an_unreadable_modifiers_column_as_a_row_error()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var staged = await StageAsync(Service(AllowAll),
            "name,price,modifiers\nFries,100,not-json\n");
        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal("The modifiers column could not be read.", row.Error);
    }

    // ------------------------------------------------- money standard (D-100)

    [Fact]
    public async Task Stage_flags_an_over_range_price_as_a_row_error()
    {
        // DATA-02: a price beyond numeric(18,2) used to pass staging and fail
        // at the database on session save. It is now a staged row error and
        // the session is still created for review.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var staged = await StageAsync(Service(AllowAll),
            "name,price\nFries,10000000000000000.00\n");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal("The price is larger than the supported maximum.", row.Error);
    }

    [Fact]
    public async Task Stage_flags_a_price_with_more_than_two_decimal_places_as_a_row_error()
    {
        // The scale leg of the money standard (D-100): storage would silently
        // round 10.999 to 11.00 — the staged row must carry the error instead,
        // and the price is stored as NULL (storage faithfulness, D-100
        // addendum): numeric(18,2) cannot hold 10.999 faithfully, so the
        // row persists no price under its error. (The pre-fix assertion of
        // the raw 10.999 pinned the in-memory entity only — a fresh
        // PostgreSQL read would have returned the silently-rounded 11.00.)
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var staged = await StageAsync(Service(AllowAll), "name,price\nFries,10.999\n");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Null(row.Price);
        Assert.Equal("The price must have at most two decimal places.", row.Error);
    }

    [Fact]
    public async Task Stage_flags_an_over_range_variant_candidate_price_as_a_row_error()
    {
        // Candidate prices are validated with the row (D-100): at confirm an
        // invalid candidate would otherwise be silently skipped by variant
        // creation and the merchant would lose the variant without a word.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var staged = await StageAsync(Service(AllowAll),
            "name,price,Large\nVeggie Burger,400,10000000000000000.00\n");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal("The variant price in the 'Large' column is larger than the supported maximum.",
            row.Error);
    }

    [Fact]
    public async Task Stage_flags_a_variant_candidate_price_with_more_than_two_decimal_places()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var staged = await StageAsync(Service(AllowAll),
            "name,price,Large\nVeggie Burger,400,600.001\n");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal("The variant price in the 'Large' column must have at most two decimal places.",
            row.Error);
    }

    // --------------------------------------- structured-rows staging (D-100)

    private static StageCatalogImportRowDto JsonRow(string? productName, decimal? price,
        string? sectionName = "Foods", IReadOnlyList<CatalogImportVariantCandidateDto>? candidates = null)
        => new(null, sectionName, productName, null, price, false, candidates);

    [Fact]
    public async Task StageImportRows_stages_rows_suggests_matches_and_confirm_applies()
    {
        // The structured-rows entry (D-100): rows a client parsed and mapped
        // itself stage into the SAME session flow as a CSV upload — match
        // suggestion included — and confirm applies them unchanged.
        var tenantId = Guid.NewGuid();
        var burger = await CreateProductAsync(tenantId, "Chicken Burger", 450m);
        var service = Service(AllowAll);

        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(
            "menu.xlsx",
            new[]
            {
                JsonRow("Chicken Burger", 500m, "Mains"),
                JsonRow("Veggie Wrap", 250m, "Mains")
            }));

        Assert.True(staged.IsSuccess);
        var detail = staged.Value!;
        Assert.Equal("menu.xlsx", detail.Session.FileName);
        Assert.Equal(CatalogImportStatus.Staged, detail.Session.Status);
        Assert.Equal(2, detail.Session.RowCount);
        var matched = detail.Rows[0];
        Assert.Equal(1, matched.RowNumber);
        Assert.Equal("Sheet1", matched.SheetName);
        Assert.Equal(burger.Id, matched.MatchedProductId);
        Assert.Null(matched.Error);
        Assert.Null(detail.Rows[1].MatchedProductId);

        var confirmed = await service.ConfirmImportAsync(
            detail.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess);
        Assert.Equal(2, confirmed.Value!.Applied);

        var updated = await _db.Products.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId && x.Name == "Chicken Burger");
        Assert.Equal(500m, updated.BasePrice);
        var created = await _db.Products.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId && x.Name == "Veggie Wrap");
        Assert.Equal(250m, created.BasePrice);
    }

    [Fact]
    public async Task StageImportRows_stages_money_violations_as_row_errors_not_exceptions()
    {
        // The money standard at the JSON boundary (D-100): over-range and
        // over-scale prices stage as row errors — the request succeeds and
        // the session is created for review, exactly like the CSV path.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);

        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(
            null,
            new[]
            {
                JsonRow("Too Big", 10_000_000_000_000_000m),
                JsonRow("Too Precise", 10.999m),
                JsonRow("Bad Candidate", 100m, candidates: new[]
                {
                    new CatalogImportVariantCandidateDto("Large", 600.001m)
                })
            }));

        Assert.True(staged.IsSuccess);
        Assert.Equal("client-import", staged.Value!.Session.FileName);
        Assert.Equal("The price is larger than the supported maximum.", staged.Value.Rows[0].Error);
        Assert.Equal("The price must have at most two decimal places.", staged.Value.Rows[1].Error);
        Assert.Equal("The variant price in the 'Large' column must have at most two decimal places.",
            staged.Value.Rows[2].Error);
    }

    [Fact]
    public async Task StageImportRows_rejects_more_than_the_staged_row_cap()
    {
        // The 10,000-row cap is a request-level rejection on the JSON entry
        // (the CSV path enforces it inside the parser): no session is staged.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var rows = new List<StageCatalogImportRowDto>(10_001);
        for (var i = 0; i < 10_001; i++) rows.Add(JsonRow($"Item {i}", 100m));

        var staged = await service.StageImportRowsAsync(
            new StageCatalogImportRowsRequest(null, rows));

        Assert.False(staged.IsSuccess);
        Assert.Equal("catalog.import_too_large", staged.Failure!.Code);
        Assert.Equal(0, await _db.ImportSessions.IgnoreQueryFilters().CountAsync());
    }

    // -------------------------------- chunked staging (CTO-01)

    [Fact]
    public async Task AppendImportRows_continues_row_numbers_matches_and_confirm_applies_all_parts()
    {
        // A large list arrives in bounded parts: part one stages the
        // session, later parts append to it. Row numbers continue, name
        // matching runs per part, and confirm applies every part's rows.
        var tenantId = Guid.NewGuid();
        var burger = await CreateProductAsync(tenantId, "Chicken Burger", 450m);
        var service = Service(AllowAll);

        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(
            "menu.xlsx", new[] { JsonRow("Veggie Wrap", 250m, "Mains") }));
        Assert.True(staged.IsSuccess);

        var appended = await service.AppendImportRowsAsync(staged.Value!.Session.Id,
            new StageCatalogImportRowsRequest("menu.xlsx",
                new[] { JsonRow("Chicken Burger", 500m, "Mains"), JsonRow("Fries", 150m, "Sides") }));
        Assert.True(appended.IsSuccess);
        Assert.Equal(3, appended.Value!.RowCount);

        var detail = await service.GetImportSessionAsync(staged.Value.Session.Id);
        Assert.True(detail.IsSuccess);
        Assert.Equal(new[] { 1, 2, 3 },
            detail.Value!.Rows.OrderBy(r => r.RowNumber).Select(r => r.RowNumber).ToArray());
        Assert.Equal(burger.Id,
            detail.Value.Rows.Single(r => r.ProductName == "Chicken Burger").MatchedProductId);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess);
        Assert.Equal(3, confirmed.Value!.Applied);
    }

    [Fact]
    public async Task AppendImportRows_session_total_cap_cannot_be_bypassed_by_parts()
    {
        // The 10,000-row cap is on the session total: a part that would take
        // the session past it is refused whole, naming both counts, and the
        // already-staged rows are untouched.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var first = Enumerable.Range(0, 9_999).Select(i => JsonRow($"Item {i}", 100m)).ToArray();
        var staged = await service.StageImportRowsAsync(
            new StageCatalogImportRowsRequest(null, first));
        Assert.True(staged.IsSuccess);

        var appended = await service.AppendImportRowsAsync(staged.Value!.Session.Id,
            new StageCatalogImportRowsRequest(null,
                new[] { JsonRow("One Too Many A", 100m), JsonRow("One Too Many B", 100m) }));

        Assert.False(appended.IsSuccess);
        Assert.Equal("catalog.import_too_large", appended.Failure!.Code);
        Assert.Contains("9999", appended.Failure.Message);
        var detail = await service.GetImportSessionAsync(staged.Value.Session.Id);
        Assert.Equal(9_999, detail.Value!.Session.RowCount);
    }

    [Fact]
    public async Task AppendImportRows_refuses_closed_and_unknown_sessions()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(
            null, new[] { JsonRow("Fries", 150m) }));
        Assert.True(staged.IsSuccess);
        var discarded = await service.DiscardImportAsync(staged.Value!.Session.Id);
        Assert.True(discarded.IsSuccess);

        var closed = await service.AppendImportRowsAsync(staged.Value.Session.Id,
            new StageCatalogImportRowsRequest(null, new[] { JsonRow("More", 100m) }));
        Assert.False(closed.IsSuccess);
        Assert.Equal("catalog.import_not_staged", closed.Failure!.Code);

        var unknown = await service.AppendImportRowsAsync(Guid.NewGuid(),
            new StageCatalogImportRowsRequest(null, new[] { JsonRow("More", 100m) }));
        Assert.False(unknown.IsSuccess);
        Assert.Equal("catalog.not_found", unknown.Failure!.Code);
    }

    // -------------------------------- storage faithfulness (D-100 addendum)

    [Fact]
    public async Task Stage_clamps_an_over_length_section_name_for_storage_and_flags_the_row()
    {
        // The string twin of the over-range price (CI #225): an over-length
        // section name stages as a row error AND is clamped to the column
        // cap (120) for storage — on PostgreSQL the raw 200 characters would
        // fail the session save itself (22001), exactly as the over-range
        // price did (22003). The clamped value is what a fresh read returns.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var longSection = new string('S', 200);

        var staged = await StageAsync(service, $"name,price,section\nFries,100,{longSection}\n");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal("The section name is longer than 120 characters.", row.Error);
        Assert.Equal(longSection[..120], row.SectionName);

        var reread = await service.GetImportSessionAsync(staged.Value.Session.Id);
        Assert.True(reread.IsSuccess);
        var persisted = Assert.Single(reread.Value!.Rows);
        Assert.Equal("The section name is longer than 120 characters.", persisted.Error);
        Assert.Equal(120, persisted.SectionName!.Length);
        Assert.Equal(longSection[..120], persisted.SectionName);
    }

    [Fact]
    public async Task Stage_flags_a_description_over_100_characters_and_clamps_it_for_storage()
    {
        // Description bound is 100 (owner ruling 2026-12-15), product and
        // staging row alike: exactly 100 stages clean; 101 stages with the
        // plain row error and is clamped to the 100-character column cap
        // for storage, so the session save itself never fails.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var atBound = new string('D', 100);
        var overBound = new string('E', 101);

        var staged = await StageAsync(service,
            $"name,price,description\nFries,100,{atBound}\nBurger,200,{overBound}\n");

        Assert.True(staged.IsSuccess);
        Assert.Equal(2, staged.Value!.Rows.Count);
        var clean = staged.Value.Rows[0];
        Assert.Null(clean.Error);
        Assert.Equal(atBound, clean.Description);
        var flagged = staged.Value.Rows[1];
        Assert.Equal("The description is longer than 100 characters.", flagged.Error);
        Assert.Equal(overBound[..100], flagged.Description);

        var reread = await service.GetImportSessionAsync(staged.Value.Session.Id);
        Assert.True(reread.IsSuccess);
        var persisted = reread.Value!.Rows[1];
        Assert.Equal("The description is longer than 100 characters.", persisted.Error);
        Assert.Equal(100, persisted.Description!.Length);
    }

    [Fact]
    public async Task Edit_stores_an_over_range_price_as_null_under_its_error_and_recovers_on_correction()
    {
        // The edit path persists through the same storage-faithfulness rule
        // (CI #225): entering an over-range price must not fail the save —
        // the row carries the money error and stores NULL — and correcting
        // the price clears the error and stores the value.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var staged = await StageAsync(service, "name,price\nFries,100\n");
        var sessionId = staged.Value!.Session.Id;
        var row = Assert.Single(staged.Value.Rows);
        Assert.Null(row.Error);
        Assert.Equal(100m, row.Price);

        var broken = await service.UpdateImportRowAsync(sessionId, row.Id,
            new UpdateCatalogImportRowRequest("Foods", "Fries", null, 10_000_000_000_000_000m, CatalogImportRowResolution.Undecided, false));

        Assert.True(broken.IsSuccess);
        Assert.Null(broken.Value!.Price);
        Assert.Equal("The price is larger than the supported maximum.", broken.Value.Error);

        var corrected = await service.UpdateImportRowAsync(sessionId, row.Id,
            new UpdateCatalogImportRowRequest("Foods", "Fries", null, 150m, CatalogImportRowResolution.Undecided, false));

        Assert.True(corrected.IsSuccess);
        Assert.Equal(150m, corrected.Value!.Price);
        Assert.Null(corrected.Value.Error);
    }

    // -- Fix cycle 1 (independent review 06): priority 3, M-3/M-4. --------

    private static CatalogImportModifierGroupSpecDto ExtrasSpec(
        bool isRequired = false, int min = 0, int max = 2,
        params CatalogImportModifierSpecDto[] modifiers)
        => new("Extras", isRequired, min, max, 0,
            modifiers.Length > 0
                ? modifiers
                : new[] { new CatalogImportModifierSpecDto("Extra Cheese", 80m, 0) });

    private static StageCatalogImportRowDto SpecRow(
        string productName, CatalogImportModifierGroupSpecDto spec)
        // Price-less: a matched update keeps the product's own price and
        // placement, so no save intervenes between rows unless the group
        // apply itself flushes (the M-3 shape).
        => new(null, "Foods", productName, null, null, false, null,
            ModifierGroups: new[] { spec });

    private async Task PlaceBothAsync(
        CatalogService service, CatalogProductDto first, CatalogProductDto second)
    {
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        Assert.True((await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(first.Id))).IsSuccess);
        Assert.True((await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(second.Id))).IsSuccess);
    }

    [Fact]
    public async Task Confirm_two_placed_price_less_rows_share_one_new_group()
    {
        // M-3: both rows update-match already-placed foods with no price,
        // so placement saves nothing between them. The group the first
        // row creates must still be the group the second row reuses —
        // one group, two assignments, never two same-name groups.
        var tenantId = Guid.NewGuid();
        var burger = await CreateProductAsync(tenantId, "Burger", 500m);
        var pizza = await CreateProductAsync(tenantId, "Pizza", 900m);
        var service = Service(AllowAll);
        await PlaceBothAsync(service, burger, pizza);

        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(
            "menu.xlsx", new[] { SpecRow("Burger", ExtrasSpec()), SpecRow("Pizza", ExtrasSpec()) }));
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.Equal(2, confirmed.Value!.Applied);
        Assert.Contains(confirmed.Value.Details!,
            d => d.Contains("Pizza") && d.Contains("shared with this food"));

        var groups = await service.ListModifierGroupsAsync(null, null);
        var group = Assert.Single(groups.Value!);
        Assert.Equal("Extras", group.Name);
        Assert.Equal(2, group.AssignedProducts!.Count);
        Assert.Equal(2, await _db.ProductModifierGroups.CountAsync(
            x => x.GroupId == group.Id));
    }

    [Fact]
    public async Task Confirm_reuse_reports_rule_and_choice_differences()
    {
        // M-4: reuse by name never overwrites and never stays silent —
        // required/minimum, a missing choice, an extra choice and a price
        // change are each reported as not applied.
        var tenantId = Guid.NewGuid();
        var burger = await CreateProductAsync(tenantId, "Burger", 500m);
        var pizza = await CreateProductAsync(tenantId, "Pizza", 900m);
        var service = Service(AllowAll);
        await PlaceBothAsync(service, burger, pizza);
        var existing = (await service.CreateStoreModifierGroupAsync(
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2,
                Choices: new[]
                {
                    new CreateCatalogModifierRequest("Extra Cheese", 80m),
                    new CreateCatalogModifierRequest("Fries", 50m, 1)
                }))).Value!;
        await service.SetModifierGroupProductsAsync(existing.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id }));

        var spec = ExtrasSpec(isRequired: true, min: 2, max: 2, modifiers: new[]
        {
            new CatalogImportModifierSpecDto("Extra Cheese", 90m, 0),
            new CatalogImportModifierSpecDto("Extra Sauce", 30m, 1)
        });
        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(
            "menu.xlsx", new[] { SpecRow("Pizza", spec) }));
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        var details = confirmed.Value!.Details!;
        Assert.Contains(details, d => d.Contains("stays optional"));
        Assert.Contains(details, d => d.Contains("keeps its minimum of 0"));
        Assert.Contains(details, d => d.Contains("'Extra Sauce'") && d.Contains("was not added"));
        Assert.Contains(details, d => d.Contains("'Fries'") && d.Contains("it stays in the group"));
        Assert.Contains(details, d => d.Contains("'Extra Cheese'") && d.Contains("keeps its price"));

        // The shared group itself is unchanged and now serves Pizza too.
        var group = Assert.Single((await service.ListModifierGroupsAsync(null, null)).Value!);
        Assert.Equal(existing.Id, group.Id);
        Assert.False(group.IsRequired);
        Assert.Equal(0, group.MinSelections);
        Assert.Equal(2, group.Modifiers.Count);
        Assert.Equal(80m, group.Modifiers.Single(m => m.Name == "Extra Cheese").PriceDelta);
        Assert.Equal(2, group.AssignedProducts!.Count);
    }

    [Fact]
    public async Task Confirm_invalid_spec_is_skipped_not_satisfied_by_reuse()
    {
        // M-4 defensive leg: staging flags an invalid spec as a row
        // error, so this seeds the staged JSON directly (a row edited
        // around staging) — confirm must validate before reuse and skip
        // the group instead of assigning the existing "Extras".
        var tenantId = Guid.NewGuid();
        var pizza = await CreateProductAsync(tenantId, "Pizza", 900m);
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        Assert.True((await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(pizza.Id))).IsSuccess);
        var existing = (await service.CreateStoreModifierGroupAsync(
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2))).Value!;

        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(
            "menu.xlsx", new[] { SpecRow("Pizza", ExtrasSpec()) }));
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        var stagedRow = await _db.ImportRows.SingleAsync(
            x => x.SessionId == staged.Value!.Session.Id);
        stagedRow.ModifierGroupsJson = JsonSerializer.Serialize(new[]
        {
            ExtrasSpec(isRequired: true, min: 2, max: 1)
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.Contains(confirmed.Value!.Details!,
            d => d.Contains("modifier group 'Extras' was skipped"));
        Assert.Empty((await service.GetProductDetailAsync(pizza.Id))
            .Value!.ModifierGroups);
        var group = Assert.Single((await service.ListModifierGroupsAsync(null, null)).Value!);
        Assert.Equal(existing.Id, group.Id);
        Assert.Empty(group.AssignedProducts!);
    }

    [Fact]
    public async Task Export_then_import_reshares_the_group()
    {
        // Priority 3 round trip: a shared group exports on every food;
        // after unassigning it from Pizza, re-importing the export
        // shares the SAME group back instead of minting a second one.
        var tenantId = Guid.NewGuid();
        var burger = await CreateProductAsync(tenantId, "Burger", 500m);
        var pizza = await CreateProductAsync(tenantId, "Pizza", 900m);
        var service = Service(AllowAll);
        await PlaceBothAsync(service, burger, pizza);
        var group = (await service.CreateStoreModifierGroupAsync(
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2,
                Choices: new[] { new CreateCatalogModifierRequest("Extra Cheese", 80m) }))).Value!;
        await service.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id, pizza.Id }));

        var exported = await service.ExportMenuCsvAsync(null);
        Assert.True(exported.IsSuccess, exported.Failure?.Message);
        Assert.True((await service.DeleteModifierGroupAsync(pizza.Id, group.Id)).IsSuccess);
        Assert.Empty((await service.GetProductDetailAsync(pizza.Id))
            .Value!.ModifierGroups);

        var staged = await service.StageImportAsync(
            new MemoryStream(exported.Value!.Content), exported.Value.FileName);
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        Assert.All(staged.Value!.Rows, row => Assert.Null(row.Error));
        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.Contains(confirmed.Value!.Details!,
            d => d.Contains("Pizza") && d.Contains("shared with this food"));

        var groups = await service.ListModifierGroupsAsync(null, null);
        var reshared = Assert.Single(groups.Value!);
        Assert.Equal(group.Id, reshared.Id);
        Assert.Equal(2, reshared.AssignedProducts!.Count);
    }
}
