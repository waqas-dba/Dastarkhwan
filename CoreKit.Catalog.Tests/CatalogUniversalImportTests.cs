using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Universal importer entity coverage (CTO-02) + concurrent import
/// sessions/caps (CTO-03), 2026-12-17: standalone category, add-on group,
/// assignment, deal, discount and branch-override rows stage, review and
/// confirm through the same session flow as product rows, applied in
/// dependency order inside the one atomic confirm; references resolve by
/// name in this store or this file and refuse whole, named, when they do
/// not. CTO-03: staged-session cap, per-row caps as row errors, stage/
/// append idempotency keys, and the second-confirm duplicate guard.
/// Same provider-selectable harness as the import suite (D-062).
/// </summary>
public sealed class CatalogUniversalImportTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogUniversalImportTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service() => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
        new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
        branches: _stores, entitlements: new FakeEntitlementReader());

    private Guid SetupTenant()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        return tenantId;
    }

    private static StageCatalogImportRowDto ProductRow(string name, decimal price, string group = "Mains")
        => new("Foods", group, name, null, price, false, null);

    private static StageCatalogImportRowDto EntityRow(
        CatalogImportEntityKind kind, string? productName, string? sectionName = null,
        decimal? price = null, CatalogImportEntityPayloadDto? entity = null,
        IReadOnlyList<CatalogImportModifierGroupSpecDto>? groups = null,
        string sheet = "Sheet")
        => new(sheet, sectionName, productName, null, price, false, null,
            ModifierGroups: groups, EntityKind: kind, Entity: entity);

    private async Task<CatalogImportSessionDetailDto> StageAsync(
        CatalogService service, params StageCatalogImportRowDto[] rows)
    {
        var staged = await service.StageImportRowsAsync(
            new StageCatalogImportRowsRequest("menu.xlsx", rows));
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        return staged.Value!;
    }

    // ------------------------------------------------------------ CTO-02

    [Fact]
    public async Task Universal_file_applies_every_entity_kind_in_dependency_order()
    {
        var tenantId = SetupTenant();
        var store = _stores.AddStore(tenantId);
        var branch = _stores.AddBranch(tenantId, store.StoreId, code: "dha", name: "DHA Branch");
        var service = Service();

        // Deliberately sheet-ordered backwards: branch price first, foods
        // last. Confirm must still apply categories -> foods -> groups ->
        // assignments -> deals -> discounts -> branch overrides.
        var session = await StageAsync(service,
            EntityRow(CatalogImportEntityKind.BranchOverride, "Chicken Burger",
                price: 499m, sheet: "Branch prices",
                entity: new CatalogImportEntityPayloadDto(BranchCode: "dha", IsAvailable: true)),
            EntityRow(CatalogImportEntityKind.Discount, "Chicken Burger",
                sheet: "Discounts",
                entity: new CatalogImportEntityPayloadDto(
                    DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
                    DiscountValue: 10m)),
            EntityRow(CatalogImportEntityKind.Deal, "Burger Deal", sectionName: "Deals",
                price: 799m, sheet: "Deals",
                entity: new CatalogImportEntityPayloadDto(Components: new[]
                {
                    new CatalogImportDealComponentSpecDto("Chicken Burger", 1),
                    new CatalogImportDealComponentSpecDto("Fries", 2)
                })),
            EntityRow(CatalogImportEntityKind.AddOnAssignment, "Chicken Burger",
                sheet: "Assignments",
                entity: new CatalogImportEntityPayloadDto(GroupName: "Extras")),
            EntityRow(CatalogImportEntityKind.AddOnGroup, "Extras", sheet: "Extras",
                groups: new[]
                {
                    new CatalogImportModifierGroupSpecDto("Extras", false, 0, 3, 0, new[]
                    {
                        new CatalogImportModifierSpecDto("Extra cheese", 50m, 0),
                        new CatalogImportModifierSpecDto("Extra sauce", 30m, 1)
                    })
                }),
            EntityRow(CatalogImportEntityKind.Category, null, sectionName: "Deals",
                sheet: "Categories",
                entity: new CatalogImportEntityPayloadDto(DisplayOrder: 5)),
            ProductRow("Chicken Burger", 450m),
            ProductRow("Fries", 150m, "Sides"));

        Assert.All(session.Rows, r => Assert.Null(r.Error));

        var confirmed = await service.ConfirmImportAsync(
            session.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.Equal(8, confirmed.Value!.Applied);

        var burger = await _db.Products.SingleAsync(p => p.Name == "Chicken Burger");
        Assert.True(burger.DiscountEnabled);
        Assert.Equal(CatalogDiscountType.Percentage, burger.DiscountType);
        Assert.Equal(10m, burger.DiscountValue);

        var deal = await _db.Products.SingleAsync(p => p.Name == "Burger Deal");
        Assert.True(deal.IsDeal);
        var components = await _db.DealComponents
            .Where(c => c.DealProductId == deal.Id).ToListAsync();
        Assert.Equal(2, components.Count);
        Assert.Equal(3, components.Sum(c => c.Quantity));

        var group = await _db.ModifierGroups.Include(g => g.Modifiers)
            .SingleAsync(g => g.Name == "Extras");
        Assert.Null(group.ProductId);
        Assert.Equal(2, group.Modifiers.Count);
        Assert.True(await _db.ProductModifierGroups.AnyAsync(
            a => a.ProductId == burger.Id && a.GroupId == group.Id));

        var section = await _db.MenuSections.SingleAsync(s => s.Name == "Deals");
        Assert.Equal(5, section.DisplayOrder);
        Assert.True(await _db.MenuItems.AnyAsync(
            i => i.ProductId == deal.Id && i.SectionId == section.Id));

        var placement = await _db.MenuItems.SingleAsync(i => i.ProductId == burger.Id);
        var branchOverride = await _db.BranchItemOverrides.SingleAsync(
            o => o.MenuItemId == placement.Id && o.BranchId == branch.BranchId);
        Assert.Equal(499m, branchOverride.Price);
        Assert.True(branchOverride.IsAvailable);
    }

    [Fact]
    public async Task Entity_reference_that_resolves_nowhere_refuses_whole_confirm_named()
    {
        SetupTenant();
        var service = Service();
        var session = await StageAsync(service,
            ProductRow("Chicken Burger", 450m),
            EntityRow(CatalogImportEntityKind.Deal, "Ghost Deal", sectionName: "Deals",
                price: 999m, sheet: "Deals",
                entity: new CatalogImportEntityPayloadDto(Components: new[]
                {
                    new CatalogImportDealComponentSpecDto("Chicken Burger", 1),
                    new CatalogImportDealComponentSpecDto("No Such Food", 1)
                })));

        var confirmed = await service.ConfirmImportAsync(
            session.Session.Id, new ConfirmCatalogImportRequest());

        Assert.False(confirmed.IsSuccess);
        Assert.Equal("catalog.import_rows_invalid", confirmed.Failure!.Code);
        Assert.Contains("No Such Food", confirmed.Failure.Message);
        // Atomic: the good product row was not applied either, and the
        // session is still staged for a corrected retry.
        Assert.Equal(0, await _db.Products.CountAsync());
        var detail = await service.GetImportSessionAsync(session.Session.Id);
        Assert.Equal(CatalogImportStatus.Staged, detail.Value!.Session.Status);
    }

    [Fact]
    public async Task Deal_row_without_group_stages_with_category_mandatory_error()
    {
        SetupTenant();
        var service = Service();
        var session = await StageAsync(service,
            EntityRow(CatalogImportEntityKind.Deal, "Burger Deal", price: 799m,
                sheet: "Deals",
                entity: new CatalogImportEntityPayloadDto(Components: new[]
                {
                    new CatalogImportDealComponentSpecDto("Fries", 2)
                })));
        var row = Assert.Single(session.Rows);
        Assert.Contains("group is missing", row.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Existing_shared_group_is_reused_with_warning_and_missing_choices_added()
    {
        SetupTenant();
        var service = Service();
        var first = await StageAsync(service,
            ProductRow("Chicken Burger", 450m),
            EntityRow(CatalogImportEntityKind.AddOnGroup, "Extras", sheet: "Extras",
                groups: new[]
                {
                    new CatalogImportModifierGroupSpecDto("Extras", false, 0, 3, 0, new[]
                    {
                        new CatalogImportModifierSpecDto("Extra cheese", 50m, 0)
                    })
                }),
            EntityRow(CatalogImportEntityKind.AddOnAssignment, "Chicken Burger",
                sheet: "Assignments",
                entity: new CatalogImportEntityPayloadDto(GroupName: "Extras")));
        Assert.True((await service.ConfirmImportAsync(
            first.Session.Id, new ConfirmCatalogImportRequest())).IsSuccess);

        // Second file: same group, one existing choice at a DIFFERENT
        // price plus one new choice. The existing choice price must not
        // be overwritten; the new choice is added; both are reported.
        var second = await StageAsync(service,
            EntityRow(CatalogImportEntityKind.AddOnGroup, "Extras", sheet: "Extras",
                groups: new[]
                {
                    new CatalogImportModifierGroupSpecDto("Extras", false, 0, 3, 0, new[]
                    {
                        new CatalogImportModifierSpecDto("Extra cheese", 80m, 0),
                        new CatalogImportModifierSpecDto("Jalapenos", 40m, 1)
                    })
                }));
        var confirmed = await service.ConfirmImportAsync(
            second.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);

        var group = await _db.ModifierGroups.Include(g => g.Modifiers)
            .SingleAsync(g => g.Name == "Extras");
        Assert.Equal(50m, group.Modifiers.Single(m => m.Name == "Extra cheese").PriceDelta);
        Assert.Contains(group.Modifiers, m => m.Name == "Jalapenos");
        Assert.Contains(confirmed.Value!.Details!,
            d => d.Contains("shared by 1 food", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Category_row_can_turn_existing_group_off_and_discount_row_can_clear()
    {
        SetupTenant();
        var service = Service();
        var first = await StageAsync(service,
            ProductRow("Chicken Burger", 450m),
            EntityRow(CatalogImportEntityKind.Discount, "Chicken Burger", sheet: "Discounts",
                entity: new CatalogImportEntityPayloadDto(
                    DiscountEnabled: true, DiscountType: CatalogDiscountType.FixedAmount,
                    DiscountValue: 100m)));
        Assert.True((await service.ConfirmImportAsync(
            first.Session.Id, new ConfirmCatalogImportRequest())).IsSuccess);

        var second = await StageAsync(service,
            EntityRow(CatalogImportEntityKind.Category, null, sectionName: "Mains",
                sheet: "Categories",
                entity: new CatalogImportEntityPayloadDto(IsActive: false)),
            EntityRow(CatalogImportEntityKind.Discount, "Chicken Burger", sheet: "Discounts",
                entity: new CatalogImportEntityPayloadDto(DiscountEnabled: false)));
        var confirmed = await service.ConfirmImportAsync(
            second.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);

        Assert.False((await _db.MenuSections.SingleAsync(s => s.Name == "Mains")).IsActive);
        Assert.False((await _db.Products.SingleAsync(p => p.Name == "Chicken Burger")).DiscountEnabled);
    }

    // ------------------------------------------------------------ CTO-03

    [Fact]
    public async Task Staged_session_cap_refuses_plainly_and_frees_on_discard()
    {
        SetupTenant();
        var service = Service();
        var sessions = new List<Guid>();
        for (var i = 0; i < 5 /* MaxStagedSessionsPerStore */; i++)
            sessions.Add((await StageAsync(service, ProductRow($"Food {i}", 100m))).Session.Id);

        var refused = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(
            "menu.xlsx", new[] { ProductRow("One Too Many", 100m) }));
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.import_too_many_sessions", refused.Failure!.Code);
        Assert.Contains("throw it away", refused.Failure.Message);

        Assert.True((await service.DiscardImportAsync(sessions[0])).IsSuccess);
        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(
            "menu.xlsx", new[] { ProductRow("Fits Now", 100m) }));
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
    }

    [Fact]
    public async Task Stage_and_append_idempotency_keys_make_retries_no_ops()
    {
        SetupTenant();
        var service = Service();
        var request = new StageCatalogImportRowsRequest(
            "menu.xlsx", new[] { ProductRow("Fries", 150m, "Sides") }, PartKey: "send-1:0");
        var first = await service.StageImportRowsAsync(request);
        Assert.True(first.IsSuccess, first.Failure?.Message);
        var replay = await service.StageImportRowsAsync(request);
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Equal(first.Value!.Session.Id, replay.Value!.Session.Id);
        Assert.Equal(1, await _db.ImportSessions.CountAsync());

        var append = new StageCatalogImportRowsRequest(
            "menu.xlsx", new[] { ProductRow("Wings", 300m, "Sides") }, PartKey: "send-1:1");
        var appended = await service.AppendImportRowsAsync(first.Value.Session.Id, append);
        Assert.True(appended.IsSuccess, appended.Failure?.Message);
        Assert.Equal(2, appended.Value!.RowCount);
        var appendReplay = await service.AppendImportRowsAsync(first.Value.Session.Id, append);
        Assert.True(appendReplay.IsSuccess, appendReplay.Failure?.Message);
        Assert.Equal(2, appendReplay.Value!.RowCount);
        Assert.Equal(2, await _db.ImportRows.CountAsync());
    }

    [Fact]
    public async Task Second_confirm_cannot_silently_duplicate_undecided_rows_update()
    {
        SetupTenant();
        var service = Service();
        // Two lists staged while "Fries" does not exist; both undecided.
        var first = await StageAsync(service, ProductRow("Fries", 150m, "Sides"));
        var second = await StageAsync(service, ProductRow("Fries", 175m, "Sides"));

        Assert.True((await service.ConfirmImportAsync(
            first.Session.Id, new ConfirmCatalogImportRequest())).IsSuccess);
        var confirmed = await service.ConfirmImportAsync(
            second.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);

        var fries = await _db.Products.Where(p => p.Name == "Fries").ToListAsync();
        var only = Assert.Single(fries);
        Assert.Equal(175m, only.BasePrice);
        Assert.Contains(confirmed.Value!.Details!,
            d => d.Contains("instead of adding a second one", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Second_confirm_refuses_explicit_add_new_that_would_duplicate()
    {
        SetupTenant();
        var service = Service();
        var first = await StageAsync(service, ProductRow("Fries", 150m, "Sides"));
        var second = await StageAsync(service, ProductRow("Fries", 175m, "Sides"));
        var row = Assert.Single(second.Rows);
        var edited = await service.UpdateImportRowAsync(second.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest("Sides", "Fries", null, 175m,
                CatalogImportRowResolution.AddNew, false));
        Assert.True(edited.IsSuccess, edited.Failure?.Message);

        Assert.True((await service.ConfirmImportAsync(
            first.Session.Id, new ConfirmCatalogImportRequest())).IsSuccess);
        var refused = await service.ConfirmImportAsync(
            second.Session.Id, new ConfirmCatalogImportRequest());
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.import_duplicate_conflict", refused.Failure!.Code);
        Assert.Equal(1, await _db.Products.CountAsync(p => p.Name == "Fries"));

        // The row now shows its match; choosing update lets it through.
        var detail = await service.GetImportSessionAsync(second.Session.Id);
        Assert.NotNull(Assert.Single(detail.Value!.Rows).MatchedProductId);
        var fixedRow = await service.UpdateImportRowAsync(second.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest("Sides", "Fries", null, 175m,
                CatalogImportRowResolution.UpdateMatched, false));
        Assert.True(fixedRow.IsSuccess, fixedRow.Failure?.Message);
        Assert.True((await service.ConfirmImportAsync(
            second.Session.Id, new ConfirmCatalogImportRequest())).IsSuccess);
        Assert.Equal(1, await _db.Products.CountAsync(p => p.Name == "Fries"));
    }

    [Fact]
    public async Task Per_row_caps_stage_as_row_errors()
    {
        SetupTenant();
        var service = Service();
        var manySizes = Enumerable.Range(0, 20 /* MaxVariantCandidatesPerRow */ + 1)
            .Select(i => new CatalogImportVariantCandidateDto($"Size {i}", 100m + i))
            .ToArray();
        var manyChoices = Enumerable.Range(0, 50 /* MaxModifiersPerGroup */ + 1)
            .Select(i => new CatalogImportModifierSpecDto($"Choice {i}", 10m, i))
            .ToArray();
        var session = await StageAsync(service,
            new StageCatalogImportRowDto("Foods", "Mains", "Burger", null, 450m, false, manySizes),
            EntityRow(CatalogImportEntityKind.AddOnGroup, "Extras", sheet: "Extras",
                groups: new[]
                {
                    new CatalogImportModifierGroupSpecDto("Extras", false, 0, 3, 0, manyChoices)
                }),
            EntityRow(CatalogImportEntityKind.Deal, "Big Deal", sectionName: "Deals",
                price: 999m, sheet: "Deals",
                entity: new CatalogImportEntityPayloadDto(Components:
                    Enumerable.Range(0, 20 /* MaxDealComponentsPerRow */ + 1)
                        .Select(i => new CatalogImportDealComponentSpecDto($"Food {i}", 1))
                        .ToArray())));
        Assert.All(session.Rows, r => Assert.NotNull(r.Error));
        Assert.Contains(session.Rows, r => r.Error!.Contains("size columns"));
        Assert.Contains(session.Rows, r => r.Error!.Contains("choices"));
        Assert.Contains(session.Rows, r => r.Error!.Contains("different foods"));
    }
}
