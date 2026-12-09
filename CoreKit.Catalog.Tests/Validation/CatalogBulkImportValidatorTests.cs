using Xunit;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Validation;

namespace CoreKit.Catalog.Tests.Validation;

// Validator unit tests for the bulk-edit and import-envelope request shapes
// (FluentValidation Stage 4). Caps and ranges are the service's own lifted
// constants: the bulk batch cap is CatalogService.MaxBulkBatchSize (200,
// de-duplicated before counting) and the staged-row cap is
// CatalogService.MaxStagedRows (10,000). Import ROW content is deliberately
// absent here — it stays staged per-row by ValidateImportRow, by design.
public sealed class CatalogBulkImportValidatorTests
{
    private readonly BulkAvailabilityRequestValidator _bulkAvailability = new();
    private readonly BulkPriceRequestValidator _bulkPrice = new();
    private readonly StageCatalogImportRowsRequestValidator _stageRows = new();
    private readonly UpdateCatalogImportRowRequestValidator _updateRow = new();
    private readonly ConfirmCatalogImportRequestValidator _confirm = new();

    private static Guid[] Ids(int count)
        => Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();

    // --- Bulk availability ----------------------------------------------------

    [Fact]
    public void BulkAvailability_Valid_Passes()
        => Assert.True(_bulkAvailability.Validate(new BulkAvailabilityRequest(
            Guid.NewGuid(), Ids(3), BulkAvailabilityTarget.Overall, false)).IsValid);

    [Fact]
    public void BulkAvailability_UndefinedTarget_Fails()
    {
        var result = _bulkAvailability.Validate(new BulkAvailabilityRequest(
            Guid.NewGuid(), Ids(1), (BulkAvailabilityTarget)99, true));
        Assert.False(result.IsValid);
        Assert.Equal("The bulk availability target is not recognized.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void BulkAvailability_BranchId_RequiredForBranchOverrideOnly()
    {
        var missing = _bulkAvailability.Validate(new BulkAvailabilityRequest(
            Guid.NewGuid(), Ids(1), BulkAvailabilityTarget.BranchOverride, true));
        Assert.False(missing.IsValid);
        Assert.Equal("A branch is required for a branch-override bulk edit.", missing.Errors[0].ErrorMessage);

        Assert.True(_bulkAvailability.Validate(new BulkAvailabilityRequest(
            Guid.NewGuid(), Ids(1), BulkAvailabilityTarget.BranchOverride, true, Guid.NewGuid())).IsValid);

        var forbidden = _bulkAvailability.Validate(new BulkAvailabilityRequest(
            Guid.NewGuid(), Ids(1), BulkAvailabilityTarget.DineIn, true, Guid.NewGuid()));
        Assert.False(forbidden.IsValid);
        Assert.Equal("A branch may only be named for a branch-override bulk edit.", forbidden.Errors[0].ErrorMessage);
    }

    [Fact]
    public void BulkAvailability_IdList_EmptyAndCap()
    {
        var empty = _bulkAvailability.Validate(new BulkAvailabilityRequest(
            Guid.NewGuid(), Array.Empty<Guid>(), BulkAvailabilityTarget.Overall, true));
        Assert.False(empty.IsValid);
        Assert.Equal("At least one menu item must be selected.", empty.Errors[0].ErrorMessage);

        Assert.True(_bulkAvailability.Validate(new BulkAvailabilityRequest(
            Guid.NewGuid(), Ids(200), BulkAvailabilityTarget.Overall, true)).IsValid);

        var over = _bulkAvailability.Validate(new BulkAvailabilityRequest(
            Guid.NewGuid(), Ids(201), BulkAvailabilityTarget.Overall, true));
        Assert.False(over.IsValid);
        Assert.Equal("A bulk edit is limited to 200 menu items per request.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void BulkAvailability_DuplicatesDeDuplicatedBeforeCap()
    {
        // 201 entries naming only 200 distinct ids is one batch of 200.
        var ids = Ids(200).Concat(new[] { Guid.Empty }).ToArray();
        ids[200] = ids[0];
        Assert.True(_bulkAvailability.Validate(new BulkAvailabilityRequest(
            Guid.NewGuid(), ids, BulkAvailabilityTarget.Overall, true)).IsValid);
    }

    // --- Bulk prices --------------------------------------------------------------

    [Fact]
    public void BulkPrice_Valid_Passes()
        => Assert.True(_bulkPrice.Validate(new BulkPriceRequest(
            Guid.NewGuid(), Ids(2), BulkPriceTarget.MenuItemPrice, BulkPriceMode.SetFixed, 100m)).IsValid);

    [Fact]
    public void BulkPrice_UndefinedTargetOrMode_Fails()
    {
        var result = _bulkPrice.Validate(new BulkPriceRequest(
            Guid.NewGuid(), Ids(1), (BulkPriceTarget)99, BulkPriceMode.SetFixed, 1m));
        Assert.False(result.IsValid);
        Assert.Equal("The bulk price target or mode is not recognized.", result.Errors[0].ErrorMessage);

        result = _bulkPrice.Validate(new BulkPriceRequest(
            Guid.NewGuid(), Ids(1), BulkPriceTarget.MenuItemPrice, (BulkPriceMode)99, 1m));
        Assert.False(result.IsValid);
        Assert.Equal("The bulk price target or mode is not recognized.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void BulkPrice_BranchId_RequiredForBranchOverridePriceOnly()
    {
        var missing = _bulkPrice.Validate(new BulkPriceRequest(
            Guid.NewGuid(), Ids(1), BulkPriceTarget.BranchOverridePrice, BulkPriceMode.SetFixed, 1m));
        Assert.False(missing.IsValid);
        Assert.Equal("A branch is required for a branch-override price edit.", missing.Errors[0].ErrorMessage);

        var forbidden = _bulkPrice.Validate(new BulkPriceRequest(
            Guid.NewGuid(), Ids(1), BulkPriceTarget.ProductBasePrice, BulkPriceMode.SetFixed, 1m, Guid.NewGuid()));
        Assert.False(forbidden.IsValid);
        Assert.Equal("A branch may only be named for a branch-override price edit.", forbidden.Errors[0].ErrorMessage);
    }

    [Theory]
    [InlineData(-100, false)]   // must be GREATER than -100
    [InlineData(-99.99, true)]
    [InlineData(1000, true)]    // at most 1000
    [InlineData(1000.01, false)]
    public void BulkPrice_PercentRange_OnlyForPercentMode(double value, bool valid)
    {
        var result = _bulkPrice.Validate(new BulkPriceRequest(
            Guid.NewGuid(), Ids(1), BulkPriceTarget.MenuItemPrice, BulkPriceMode.PercentDelta, (decimal)value));
        Assert.Equal(valid, result.IsValid);
        if (!valid)
            Assert.Equal("The percent adjustment must be greater than -100 and at most 1000.",
                result.Errors[0].ErrorMessage);
        // The same value under a non-percent mode is not range-checked here:
        // the computed per-item result is money-validated in the service.
        Assert.True(_bulkPrice.Validate(new BulkPriceRequest(
            Guid.NewGuid(), Ids(1), BulkPriceTarget.MenuItemPrice, BulkPriceMode.FixedDelta, (decimal)value)).IsValid);
    }

    [Fact]
    public void BulkPrice_IdList_EmptyAndCap()
    {
        var empty = _bulkPrice.Validate(new BulkPriceRequest(
            Guid.NewGuid(), Array.Empty<Guid>(), BulkPriceTarget.MenuItemPrice, BulkPriceMode.SetFixed, 1m));
        Assert.False(empty.IsValid);
        Assert.Equal("At least one menu item must be selected.", empty.Errors[0].ErrorMessage);

        var over = _bulkPrice.Validate(new BulkPriceRequest(
            Guid.NewGuid(), Ids(201), BulkPriceTarget.MenuItemPrice, BulkPriceMode.SetFixed, 1m));
        Assert.False(over.IsValid);
        Assert.Equal("A bulk edit is limited to 200 menu items per request.", over.Errors[0].ErrorMessage);
    }

    // --- Stage import rows: the ENVELOPE only -----------------------------------------

    private static StageCatalogImportRowDto Row(string? name = "Burger", decimal? price = 100m)
        => new(null, null, name, null, null, price, false, null);

    [Fact]
    public void StageRows_Valid_Passes()
        => Assert.True(_stageRows.Validate(new StageCatalogImportRowsRequest(
            "menu.csv", new[] { Row() })).IsValid);

    [Fact]
    public void StageRows_NoRows_FailsWithImportUnreadableCode()
    {
        var result = _stageRows.Validate(new StageCatalogImportRowsRequest(null, Array.Empty<StageCatalogImportRowDto>()));
        Assert.False(result.IsValid);
        Assert.Equal("The import contained no rows.", result.Errors[0].ErrorMessage);
        Assert.Equal("catalog.import_unreadable", result.Errors[0].ErrorCode);

        result = _stageRows.Validate(new StageCatalogImportRowsRequest(null, null!));
        Assert.False(result.IsValid);
        Assert.Equal("catalog.import_unreadable", result.Errors[0].ErrorCode);
    }

    [Fact]
    public void StageRows_CapBoundary_10000Passes_10001Fails()
    {
        var atCap = Enumerable.Range(0, 10_000).Select(_ => Row()).ToArray();
        Assert.True(_stageRows.Validate(new StageCatalogImportRowsRequest(null, atCap)).IsValid);

        var overCap = Enumerable.Range(0, 10_001).Select(_ => Row()).ToArray();
        var result = _stageRows.Validate(new StageCatalogImportRowsRequest(null, overCap));
        Assert.False(result.IsValid);
        Assert.Equal("The import exceeds the import limits (10,000 staged rows).", result.Errors[0].ErrorMessage);
        Assert.Equal("catalog.import_too_large", result.Errors[0].ErrorCode);
    }

    [Fact]
    public void StageRows_NullElement_FailsWithValidationCode()
    {
        var result = _stageRows.Validate(new StageCatalogImportRowsRequest(
            null, new StageCatalogImportRowDto[] { Row(), null! }));
        Assert.False(result.IsValid);
        Assert.Equal("The import rows must not contain a null row.", result.Errors[0].ErrorMessage);
        Assert.Equal("catalog.validation", result.Errors[0].ErrorCode);
    }

    [Fact]
    public void StageRows_RowContent_IsNotRejectedHere_ByDesign()
    {
        // Row content (missing name, negative price, an invalid modifier
        // spec) is staged per-row with a visible error by ValidateImportRow
        // — the envelope validator must NOT reject the request for it.
        var badContent = new StageCatalogImportRowDto(
            null, null, null, null, null, -50m, false, null,
            ImageUrl: "not-a-url",
            ModifierGroups: new[]
            {
                new CatalogImportModifierGroupSpecDto("G", null, true, 0, 0, 0,
                    Array.Empty<CatalogImportModifierSpecDto>())
            });
        Assert.True(_stageRows.Validate(new StageCatalogImportRowsRequest(null, new[] { badContent })).IsValid);
    }

    // --- Rule-free by design -----------------------------------------------------------

    [Fact]
    public void UpdateImportRow_RuleFree_RowErrorsStayStaged()
    {
        // Even a row edit whose content ValidateImportRow would flag passes
        // this validator: the service stores the recomputed error ON the row
        // instead of rejecting the edit.
        var request = new UpdateCatalogImportRowRequest(
            null, "", null, null, -1m, CatalogImportRowResolution.Undecided, false);
        Assert.True(_updateRow.Validate(request).IsValid);
    }

    [Fact]
    public void ConfirmImport_RuleFree_TargetIsResolutionNotShape()
    {
        Assert.True(_confirm.Validate(new ConfirmCatalogImportRequest()).IsValid);
        Assert.True(_confirm.Validate(new ConfirmCatalogImportRequest(Guid.NewGuid())).IsValid);
    }
}
