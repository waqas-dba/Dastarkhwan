using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using ClosedXML.Excel;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Excel import/export (CAT-13/CAT-14, D-076 decision 10): staged parsing of
/// the spec layouts (header rows with synonyms, merged category cells,
/// worksheet-per-category, extra price columns as variant candidates, formula
/// prices flagged), the security rejects, the review/confirm workflow into
/// DRAFT (duplicates never silently overwritten, confirm idempotent), and the
/// export round trip + CSV formula-injection escaping.
/// COMPILE-VERIFIED ONLY in the authoring sandbox — first executed verdict is CI.
/// </summary>
public sealed class CatalogImportExportTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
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

    private CatalogService Service()
    {
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };
        accessor.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"));
        return new CatalogService(_db, _tenant, accessor, _time, _stores,
            new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus, branches: _stores);
    }

    private Guid SetupTenant()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        return tenantId;
    }

    private static byte[] Workbook(Action<XLWorkbook> build)
    {
        using var workbook = new XLWorkbook();
        build(workbook);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static byte[] HeaderWorkbook()
        => Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Menu");
            sheet.Cell(1, 1).Value = "Section";
            sheet.Cell(1, 2).Value = "Product";
            sheet.Cell(1, 3).Value = "Urdu Name";
            sheet.Cell(1, 4).Value = "Description";
            sheet.Cell(1, 5).Value = "Price";
            sheet.Cell(1, 6).Value = "Large";
            sheet.Cell(2, 1).Value = "Burgers";
            sheet.Cell(2, 2).Value = "Chicken Burger";
            sheet.Cell(2, 3).Value = "چکن برگر";
            sheet.Cell(2, 4).Value = "Grilled";
            sheet.Cell(2, 5).Value = 450;
            sheet.Cell(2, 6).Value = 650;
        });

    [Fact]
    public async Task Staging_reads_the_header_layout_and_stages_extra_price_columns_as_candidates()
    {
        SetupTenant();
        var service = Service();

        var staged = await service.StageImportAsync(new MemoryStream(HeaderWorkbook()), "menu.xlsx");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal("Burgers", row.SectionName);
        Assert.Equal("Chicken Burger", row.ProductName);
        Assert.Equal("چکن برگر", row.NameUrdu);
        Assert.Equal(450m, row.Price);
        Assert.False(row.PriceIsFormula);
        Assert.Null(row.Error);
        Assert.Null(row.MatchedProductId);
        var candidate = Assert.Single(row.VariantCandidates);
        Assert.Equal("Large", candidate.ColumnName);
        Assert.Equal(650m, candidate.Price);
        Assert.Equal(CatalogImportStatus.Staged, staged.Value.Session.Status);
    }

    [Fact]
    public async Task Staging_reads_merged_category_cells_and_worksheet_per_category_sheets()
    {
        SetupTenant();
        var service = Service();
        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Food");
            sheet.Cell(1, 1).Value = "Section";
            sheet.Cell(1, 2).Value = "Product";
            sheet.Cell(1, 3).Value = "Price";
            sheet.Cell(2, 1).Value = "Burgers";
            sheet.Cell(2, 2).Value = "Beef Burger";
            sheet.Cell(2, 3).Value = 550;
            sheet.Cell(3, 2).Value = "Chicken Burger";
            sheet.Cell(3, 3).Value = 450;
            sheet.Range(2, 1, 3, 1).Merge();
            var drinks = wb.Worksheets.Add("Drinks");
            drinks.Cell(1, 1).Value = "Cola";
            drinks.Cell(1, 2).Value = 60;
            drinks.Cell(2, 1).Value = "Fanta";
            drinks.Cell(2, 2).Value = 70;
        });

        var staged = await service.StageImportAsync(new MemoryStream(bytes), "menu.xlsx");

        Assert.True(staged.IsSuccess);
        Assert.Equal(4, staged.Value!.Rows.Count);
        // Both burger rows carry the merged section value.
        var burgers = staged.Value.Rows.Where(r => r.SheetName == "Food").ToArray();
        Assert.All(burgers, r => Assert.Equal("Burgers", r.SectionName));
        // The headerless sheet is its own category.
        var drinks = staged.Value.Rows.Where(r => r.SheetName == "Drinks").ToArray();
        Assert.All(drinks, r => Assert.Equal("Drinks", r.SectionName));
        Assert.Equal(60m, drinks[0].Price);
    }

    [Fact]
    public async Task A_formula_price_is_staged_as_its_cached_value_and_flagged()
    {
        SetupTenant();
        var service = Service();
        // ClosedXML cannot WRITE a formula's cached value (that is the
        // spreadsheet application's job), so the workbook is built with the
        // value and the formula is injected into the sheet XML afterwards —
        // exactly the shape a real Excel-saved file carries: <f> + cached <v>.
        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Menu");
            sheet.Cell(1, 1).Value = "Product";
            sheet.Cell(1, 2).Value = "Price";
            sheet.Cell(2, 1).Value = "Deal Burger";
            sheet.Cell(2, 2).Value = 450;
        });
        bytes = InjectFormula(bytes, "B2", "400+50", "450");

        var staged = await service.StageImportAsync(new MemoryStream(bytes), "menu.xlsx");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.True(row.PriceIsFormula);
        Assert.Equal(450m, row.Price);
    }

    /// <summary>Rewrites one numeric cell of the first worksheet into a formula
    /// cell carrying the given cached value, by patching the sheet XML inside
    /// the .xlsx ZIP — the on-disk shape Excel itself produces. The cell is
    /// located by PARSING the sheet XML and matching on the cell element's
    /// r attribute, never by substring matching: ClosedXML serializes every
    /// element under the spreadsheetml namespace prefix, so the cell element
    /// is &lt;x:c r="B2" s="0"&gt; and a literal "&lt;c r=…" needle can never
    /// match it (D-077).</summary>
    private static byte[] InjectFormula(byte[] xlsx, string cellRef, string formula, string cachedValue)
    {
        using var stream = new MemoryStream();
        stream.Write(xlsx, 0, xlsx.Length);
        stream.Position = 0;
        using (var zip = new System.IO.Compression.ZipArchive(
            stream, System.IO.Compression.ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.Entries.Single(e => e.FullName.EndsWith("worksheets/sheet1.xml", StringComparison.Ordinal));
            string xml;
            using (var reader = new StreamReader(entry.Open())) xml = reader.ReadToEnd();

            var document = XDocument.Parse(xml);
            // Match on local name so the lookup holds for both ClosedXML's
            // prefixed serialization and Excel's default-namespace files.
            var cell = document.Descendants().SingleOrDefault(
                e => e.Name.LocalName == "c" && (string?)e.Attribute("r") == cellRef);
            Assert.True(cell is not null, "cell not found in sheet xml");
            // A formula cell with a numeric cached value carries no t
            // attribute ("s"/"str" would change how readers interpret <v>).
            cell!.Attribute("t")?.Remove();
            var ns = cell.Name.Namespace;
            cell.ReplaceNodes(
                new XElement(ns + "f", formula),
                new XElement(ns + "v", cachedValue));

            byte[] patched;
            using (var buffer = new MemoryStream())
            {
                document.Save(buffer);
                patched = buffer.ToArray();
            }
            var fullName = entry.FullName;
            entry.Delete();
            var replacement = zip.CreateEntry(fullName);
            using var entryStream = replacement.Open();
            entryStream.Write(patched, 0, patched.Length);
        }
        return stream.ToArray();
    }

    [Fact]
    public async Task Staging_rejects_wrong_extensions_and_non_zip_content()
    {
        SetupTenant();
        var service = Service();

        var xls = await service.StageImportAsync(new MemoryStream(HeaderWorkbook()), "menu.xls");
        Assert.False(xls.IsSuccess);
        Assert.Equal("catalog.import_unsupported_file", xls.Failure!.Code);

        var fake = await service.StageImportAsync(
            new MemoryStream(Encoding.UTF8.GetBytes("this is not a workbook")), "menu.xlsx");
        Assert.False(fake.IsSuccess);
        Assert.Equal("catalog.import_unsupported_file", fake.Failure!.Code);
    }

    [Fact]
    public async Task Confirm_applies_new_and_matched_rows_into_the_draft_and_is_idempotent()
    {
        SetupTenant();
        var service = Service();
        // The matched product already exists at the OLD price.
        var existing = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 400m))).Value!;
        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Menu");
            sheet.Cell(1, 1).Value = "Section";
            sheet.Cell(1, 2).Value = "Product";
            sheet.Cell(1, 3).Value = "Price";
            sheet.Cell(2, 1).Value = "Burgers";
            sheet.Cell(2, 2).Value = "Chicken Burger";
            sheet.Cell(2, 3).Value = 450;
            sheet.Cell(3, 1).Value = "Burgers";
            sheet.Cell(3, 2).Value = "Fries";
            sheet.Cell(3, 3).Value = 200;
        });
        var staged = await service.StageImportAsync(new MemoryStream(bytes), "menu.xlsx");
        Assert.True(staged.IsSuccess);
        var matched = staged.Value!.Rows.Single(r => r.ProductName == "Chicken Burger");
        Assert.Equal(existing.Id, matched.MatchedProductId);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess);
        Assert.Equal(2, confirmed.Value!.Applied);
        Assert.Equal(0, confirmed.Value.Failed);

        // The match was UPDATED (not duplicated), the new product created, and
        // both are placed on the default menu under the staged section.
        var products = await service.ListProductsAsync(1, 20, null);
        Assert.Equal(2, products.TotalCount);
        var burger = products.Items.Single(p => p.Name == "Chicken Burger");
        Assert.Equal(450m, burger.BasePrice);
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var detail = await service.GetMenuAsync(menu.Id);
        Assert.Equal(2, detail.Value!.Items.Count);
        Assert.Contains(detail.Value.Sections, s => s.Name == "Burgers");

        // Idempotent: a second confirm reports the recorded outcome and the
        // catalog does not change.
        var again = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(again.IsSuccess);
        Assert.Equal(2, again.Value!.Applied);
        Assert.Equal(2, (await service.ListProductsAsync(1, 20, null)).TotalCount);
    }

    [Fact]
    public async Task Reimporting_a_price_list_updates_the_placement_price_of_a_preplaced_product()
    {
        // H-1 regression pin: the matched product is ALREADY placed with its
        // own placement price, and the merchant confirms without touching the
        // review (the Undecided → UpdateMatched default path). The placement
        // price must move to the staged price, not keep the stale one.
        SetupTenant();
        var service = Service();
        var existing = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 400m))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(existing.Id, Price: 425m));

        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Menu");
            sheet.Cell(1, 1).Value = "Product";
            sheet.Cell(1, 2).Value = "Price";
            sheet.Cell(2, 1).Value = "Chicken Burger";
            sheet.Cell(2, 2).Value = 450;
        });
        var staged = await service.StageImportAsync(new MemoryStream(bytes), "prices.xlsx");
        Assert.True(staged.IsSuccess);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess);
        Assert.Equal(1, confirmed.Value!.Applied);

        var detail = await service.GetMenuAsync(menu.Id);
        var item = Assert.Single(detail.Value!.Items);
        Assert.Equal(450m, item.Price);
        Assert.Equal(450m, item.ResolvedPrice);
    }

    [Fact]
    public async Task Two_rows_naming_the_same_new_product_create_it_once()
    {
        SetupTenant();
        var service = Service();
        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Menu");
            sheet.Cell(1, 1).Value = "Product";
            sheet.Cell(1, 2).Value = "Price";
            sheet.Cell(2, 1).Value = "Fries";
            sheet.Cell(2, 2).Value = 200;
            sheet.Cell(3, 1).Value = "Fries";
            sheet.Cell(3, 2).Value = 220;
        });
        var staged = await service.StageImportAsync(new MemoryStream(bytes), "menu.xlsx");
        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(confirmed.IsSuccess);
        Assert.Equal(2, confirmed.Value!.Applied);
        var products = await service.ListProductsAsync(1, 20, "Fries");
        var product = Assert.Single(products.Items);
        // The second row updated the product the first row created.
        Assert.Equal(220m, product.BasePrice);
    }

    [Fact]
    public async Task Error_rows_fail_at_confirm_until_the_merchant_fixes_them_in_review()
    {
        SetupTenant();
        var service = Service();
        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Menu");
            sheet.Cell(1, 1).Value = "Product";
            sheet.Cell(1, 2).Value = "Price";
            sheet.Cell(2, 1).Value = "Broken Dish";
            sheet.Cell(2, 2).Value = "abc";
        });
        var staged = await service.StageImportAsync(new MemoryStream(bytes), "menu.xlsx");
        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.NotNull(row.Error);
        Assert.Contains("not a number", row.Error, StringComparison.OrdinalIgnoreCase);

        // The merchant fixes the staged row in review: the error clears.
        var fixedRow = await service.UpdateImportRowAsync(staged.Value.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest(null, "Broken Dish", null, null, 300m,
                CatalogImportRowResolution.AddNew, false));
        Assert.True(fixedRow.IsSuccess);
        Assert.Null(fixedRow.Value!.Error);
        Assert.Equal(300m, fixedRow.Value.Price);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess);
        Assert.Equal(1, confirmed.Value!.Applied);
        Assert.Equal(300m, (await service.ListProductsAsync(1, 20, "Broken")).Items[0].BasePrice);
    }

    [Fact]
    public async Task A_skipped_row_is_never_applied_and_a_discarded_session_cannot_confirm()
    {
        SetupTenant();
        var service = Service();
        var staged = await service.StageImportAsync(new MemoryStream(HeaderWorkbook()), "menu.xlsx");
        var row = Assert.Single(staged.Value!.Rows);
        await service.UpdateImportRowAsync(staged.Value.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest("Burgers", "Chicken Burger", "چکن برگر", "Grilled",
                450m, CatalogImportRowResolution.Skip, false));

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess);
        Assert.Equal(0, confirmed.Value!.Applied);
        Assert.Equal(1, confirmed.Value.Skipped);
        Assert.Equal(0, (await service.ListProductsAsync(1, 20, null)).TotalCount);

        var staged2 = await service.StageImportAsync(new MemoryStream(HeaderWorkbook()), "menu2.xlsx");
        Assert.True((await service.DiscardImportAsync(staged2.Value!.Session.Id)).IsSuccess);
        var confirmDiscarded = await service.ConfirmImportAsync(
            staged2.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.False(confirmDiscarded.IsSuccess);
        Assert.Equal("catalog.import_not_staged", confirmDiscarded.Failure!.Code);
    }

    [Fact]
    public async Task Staging_detects_category_heading_rows_in_a_header_sheet()
    {
        // Layout B (D-078/F-4): in a headed sheet, a row whose only content
        // is a single text cell in the name column is a category HEADING —
        // it sections the products that follow it and never stages as a
        // phantom price-less product.
        SetupTenant();
        var service = Service();
        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Menu");
            sheet.Cell(1, 1).Value = "Product";
            sheet.Cell(1, 2).Value = "Price";
            sheet.Cell(2, 1).Value = "Burgers";
            sheet.Cell(3, 1).Value = "Chicken Burger";
            sheet.Cell(3, 2).Value = 450;
            sheet.Cell(4, 1).Value = "Beef Burger";
            sheet.Cell(4, 2).Value = 550;
            // A heading merged across both columns (the common styling).
            sheet.Cell(5, 1).Value = "Drinks";
            sheet.Range(5, 1, 5, 2).Merge();
            sheet.Cell(6, 1).Value = "Cola";
            sheet.Cell(6, 2).Value = 60;
        });

        var staged = await service.StageImportAsync(new MemoryStream(bytes), "menu.xlsx");

        Assert.True(staged.IsSuccess);
        Assert.Equal(3, staged.Value!.Rows.Count);
        Assert.DoesNotContain(staged.Value.Rows, r => r.ProductName is "Burgers" or "Drinks");
        var burger = staged.Value.Rows.Single(r => r.ProductName == "Chicken Burger");
        Assert.Equal("Burgers", burger.SectionName);
        Assert.Equal(450m, burger.Price);
        Assert.Equal("Burgers",
            staged.Value.Rows.Single(r => r.ProductName == "Beef Burger").SectionName);
        Assert.Equal("Drinks",
            staged.Value.Rows.Single(r => r.ProductName == "Cola").SectionName);
    }

    [Fact]
    public async Task Staging_detects_category_heading_rows_in_a_headerless_sheet()
    {
        // Layout B without a header row: headings replace the sheet-name
        // section for the rows that follow them.
        SetupTenant();
        var service = Service();
        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Food");
            sheet.Cell(1, 1).Value = "Burgers";
            sheet.Cell(2, 1).Value = "Chicken Burger";
            sheet.Cell(2, 2).Value = 450;
            sheet.Cell(3, 1).Value = "Drinks";
            sheet.Cell(4, 1).Value = "Cola";
            sheet.Cell(4, 2).Value = 60;
        });

        var staged = await service.StageImportAsync(new MemoryStream(bytes), "menu.xlsx");

        Assert.True(staged.IsSuccess);
        Assert.Equal(2, staged.Value!.Rows.Count);
        Assert.Equal("Burgers",
            staged.Value.Rows.Single(r => r.ProductName == "Chicken Burger").SectionName);
        Assert.Equal("Drinks",
            staged.Value.Rows.Single(r => r.ProductName == "Cola").SectionName);
    }

    [Fact]
    public async Task A_priceless_row_with_a_description_still_stages_as_a_product_not_a_heading()
    {
        // The heading rule's boundary: a price-less row carrying OTHER
        // content (a description) is a product with no price yet — not a
        // heading.
        SetupTenant();
        var service = Service();
        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Menu");
            sheet.Cell(1, 1).Value = "Product";
            sheet.Cell(1, 2).Value = "Description";
            sheet.Cell(1, 3).Value = "Price";
            sheet.Cell(2, 1).Value = "Chef Special";
            sheet.Cell(2, 2).Value = "Ask for today's price";
        });

        var staged = await service.StageImportAsync(new MemoryStream(bytes), "menu.xlsx");

        Assert.True(staged.IsSuccess);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal("Chef Special", row.ProductName);
        Assert.Null(row.Price);
        Assert.Equal("Ask for today's price", row.Description);
    }

    [Fact]
    public async Task Confirm_is_atomic_a_mid_confirm_failure_applies_nothing_and_the_session_stays_retryable()
    {
        // F-2 (D-078): confirm applies in ONE transaction. A row failing
        // PARTWAY through rolls the whole confirm back — even the rows that
        // applied cleanly before it — and the session stays Staged so the
        // merchant can fix the problem and confirm again.
        SetupTenant();
        var service = Service();
        var bytes = Workbook(wb =>
        {
            var sheet = wb.Worksheets.Add("Menu");
            sheet.Cell(1, 1).Value = "Product";
            sheet.Cell(1, 2).Value = "Price";
            sheet.Cell(2, 1).Value = "Fries";
            sheet.Cell(2, 2).Value = 200;
            sheet.Cell(3, 1).Value = "Ghost Dish";
            sheet.Cell(3, 2).Value = 150;
        });
        var staged = await service.StageImportAsync(new MemoryStream(bytes), "menu.xlsx");
        Assert.True(staged.IsSuccess);
        var sessionId = staged.Value!.Session.Id;

        // Inject the mid-confirm failure: the second row is re-pointed at a
        // product that does not exist, as an explicit UpdateMatched — the
        // first row applies cleanly, the second fails partway through.
        var ghost = _db.ImportRows.Single(
            r => r.SessionId == sessionId && r.ProductName == "Ghost Dish");
        ghost.MatchedProductId = Guid.NewGuid();
        ghost.Resolution = CatalogImportRowResolution.UpdateMatched;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var failed = await service.ConfirmImportAsync(sessionId, new ConfirmCatalogImportRequest());
        Assert.False(failed.IsSuccess);
        Assert.Equal("catalog.import_confirm_failed", failed.Failure!.Code);

        // NOTHING was applied — not even the clean first row — and the
        // session is still Staged, its claim rolled back with the rest.
        Assert.Equal(0, (await service.ListProductsAsync(1, 20, null)).TotalCount);
        var session = await service.GetImportSessionAsync(sessionId);
        Assert.Equal(CatalogImportStatus.Staged, session.Value!.Session.Status);

        // Retryable through the merchant's own path: fix the row in review
        // (make it a new product) and confirm again — now everything applies.
        var ghostRow = session.Value.Rows.Single(r => r.ProductName == "Ghost Dish");
        var fixedRow = await service.UpdateImportRowAsync(sessionId, ghostRow.Id,
            new UpdateCatalogImportRowRequest(null, "Ghost Dish", null, null, 150m,
                CatalogImportRowResolution.AddNew, false));
        Assert.True(fixedRow.IsSuccess);
        var confirmed = await service.ConfirmImportAsync(sessionId, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess);
        Assert.Equal(2, confirmed.Value!.Applied);
        Assert.Equal(2, (await service.ListProductsAsync(1, 20, null)).TotalCount);
    }

    [Fact]
    public async Task A_session_claimed_by_another_confirm_answers_in_progress_and_applies_nothing()
    {
        // F-3 (D-078): the confirm claim is atomic. A session another confirm
        // has claimed (its ConfirmationKey is set, its transaction not yet
        // committed) cannot be applied by this confirm — exactly one confirm
        // ever applies a session. (Sequential proxy for the concurrent race,
        // per the harness's limits: two live transactions cannot interleave
        // on one in-memory connection, so the claim state is set directly.)
        SetupTenant();
        var service = Service();
        var staged = await service.StageImportAsync(new MemoryStream(HeaderWorkbook()), "menu.xlsx");
        Assert.True(staged.IsSuccess);
        var sessionId = staged.Value!.Session.Id;

        var sessionRow = _db.ImportSessions.Single(x => x.Id == sessionId);
        sessionRow.ConfirmationKey = Guid.NewGuid();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var confirm = await service.ConfirmImportAsync(sessionId, new ConfirmCatalogImportRequest());
        Assert.False(confirm.IsSuccess);
        Assert.Equal("catalog.import_confirm_in_progress", confirm.Failure!.Code);
        Assert.Equal(0, (await service.ListProductsAsync(1, 20, null)).TotalCount);

        // The other claim is untouched (not stolen, not cleared) and the
        // session is still staged: a further confirm attempt answers the
        // same way.
        var after = await service.GetImportSessionAsync(sessionId);
        Assert.Equal(CatalogImportStatus.Staged, after.Value!.Session.Status);
        var again = await service.ConfirmImportAsync(sessionId, new ConfirmCatalogImportRequest());
        Assert.False(again.IsSuccess);
        Assert.Equal("catalog.import_confirm_in_progress", again.Failure!.Code);
    }

    [Fact]
    public async Task Export_round_trips_through_staging_and_csv_escapes_formula_cells()
    {
        SetupTenant();
        var service = Service();
        var product = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 450m))).Value!;
        await service.CreateVariantAsync(product.Id, new CreateCatalogVariantRequest("Large", Price: 650m));
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id, section.Id));
        // A product whose name is a spreadsheet formula when exported raw.
        var evil = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("=SUM(A1:A2)", BasePrice: 10m))).Value!;
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(evil.Id));

        var xlsx = await service.ExportMenuXlsxAsync(null, null);
        Assert.True(xlsx.IsSuccess);
        Assert.EndsWith(".xlsx", xlsx.Value!.FileName);

        using (var exportedStream = new MemoryStream(xlsx.Value.Content))
        using (var exportedWorkbook = new XLWorkbook(exportedStream))
        {
            var exportedCells = exportedWorkbook.Worksheet("Menu").CellsUsed()
                .Select(c => c.GetString()).ToArray();
            Assert.Contains("'=SUM(A1:A2)", exportedCells);
        }

        // Round trip: the export stages back with the price and the variant
        // candidate column intact.
        var restaged = await service.StageImportAsync(
            new MemoryStream(xlsx.Value.Content), xlsx.Value.FileName);
        Assert.True(restaged.IsSuccess);
        var burgerRow = restaged.Value!.Rows.Single(r => r.ProductName == "Chicken Burger");
        Assert.Equal(450m, burgerRow.Price);
        Assert.Equal(product.Id, burgerRow.MatchedProductId);
        var candidate = Assert.Single(burgerRow.VariantCandidates);
        Assert.Equal("Large", candidate.ColumnName);
        Assert.Equal(650m, candidate.Price);

        var csv = await service.ExportMenuCsvAsync(null);
        Assert.True(csv.IsSuccess);
        var text = Encoding.UTF8.GetString(csv.Value!.Content);
        Assert.Contains("'=SUM(A1:A2)", text, StringComparison.Ordinal);
    }
}
