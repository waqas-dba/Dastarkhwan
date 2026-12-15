using Xunit;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Validation;

namespace CoreKit.Catalog.Tests.Validation;

// Validator unit tests for the product/menu/section/item/variant/modifier
// request shapes (FluentValidation Stage 4). The limits asserted here are
// the ones lifted verbatim from CatalogService and its partials (product
// name 160, menu name 160, section name 120, named-price name 120, Urdu
// names 160, descriptions 100/100/100 (owner ruling 2026-12-15), prep notes
// 1000, the D-100 money standard) — never invented. Most validators delegate to the service's own
// lifted Validate* helpers, so these tests pin the helper behaviour through
// the validator surface.
public sealed class CatalogRequestValidatorTests
{
    private readonly CreateCatalogProductRequestValidator _createProduct = new();
    private readonly UpdateCatalogProductRequestValidator _updateProduct = new();
    private readonly CreateCatalogMenuRequestValidator _createMenu = new();
    private readonly UpdateCatalogMenuRequestValidator _updateMenu = new();
    private readonly CreateCatalogMenuSectionRequestValidator _createSection = new();
    private readonly UpdateCatalogMenuSectionRequestValidator _updateSection = new();
    private readonly CreateCatalogMenuItemRequestValidator _createItem = new();
    private readonly UpdateCatalogMenuItemRequestValidator _updateItem = new();
    private readonly CreateCatalogVariantRequestValidator _createVariant = new();
    private readonly UpdateCatalogVariantRequestValidator _updateVariant = new();
    private readonly CreateCatalogModifierGroupRequestValidator _createGroup = new();
    private readonly UpdateCatalogModifierGroupRequestValidator _updateGroup = new();
    private readonly CreateCatalogModifierRequestValidator _createModifier = new();
    private readonly UpdateCatalogModifierRequestValidator _updateModifier = new();
    private readonly SetCatalogBranchOverrideRequestValidator _setOverride = new();
    private readonly SetCatalogMenuBranchesRequestValidator _setBranches = new();

    // --- Products -----------------------------------------------------------

    [Fact]
    public void CreateProduct_Valid_Passes()
        => Assert.True(_createProduct.Validate(new CreateCatalogProductRequest(
            "Burger", BasePrice: 250m)).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CreateProduct_NameMissing_Fails(string name)
    {
        var result = _createProduct.Validate(new CreateCatalogProductRequest(name));
        Assert.False(result.IsValid);
        Assert.Equal("A product name of at most 160 characters is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateProduct_NameLengthBoundary_160Passes_161Fails()
    {
        Assert.True(_createProduct.Validate(new CreateCatalogProductRequest(new string('N', 160))).IsValid);
        Assert.False(_createProduct.Validate(new CreateCatalogProductRequest(new string('N', 161))).IsValid);
    }

    [Fact]
    public void CreateProduct_OptionalFieldLengths_Enforced()
    {
        // Description bound is 100 (owner ruling 2026-12-15): 100 passes, 101 fails.
        Assert.True(_createProduct.Validate(new CreateCatalogProductRequest("Burger",
            Description: new string('D', 100))).IsValid);
        Assert.Equal("The description must be at most 100 characters.",
            _createProduct.Validate(new CreateCatalogProductRequest("Burger",
                Description: new string('D', 101))).Errors[0].ErrorMessage);
        Assert.Equal("The prep notes must be at most 1000 characters.",
            _createProduct.Validate(new CreateCatalogProductRequest("Burger",
                PrepNotes: new string('P', 1001))).Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateProduct_ImageUrl_MustBeAbsoluteHttpOrRelativeFree()
    {
        Assert.True(_createProduct.Validate(new CreateCatalogProductRequest("Burger", ImageUrl: null)).IsValid);
        Assert.True(_createProduct.Validate(new CreateCatalogProductRequest("Burger",
            ImageUrl: "https://example.com/burger.png")).IsValid);
        var result = _createProduct.Validate(new CreateCatalogProductRequest("Burger", ImageUrl: "burger.png"));
        Assert.False(result.IsValid);
        Assert.Equal("The product image must be this tenant's uploaded media URL or an absolute https URL.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateProduct_BasePrice_MoneyStandard()
    {
        Assert.True(_createProduct.Validate(new CreateCatalogProductRequest("Burger", BasePrice: null)).IsValid);
        Assert.True(_createProduct.Validate(new CreateCatalogProductRequest("Burger", BasePrice: 0m)).IsValid);
        Assert.Equal("The base price must be between zero and the supported maximum.",
            _createProduct.Validate(new CreateCatalogProductRequest("Burger", BasePrice: -1m)).Errors[0].ErrorMessage);
        Assert.Equal("The base price must have at most two decimal places.",
            _createProduct.Validate(new CreateCatalogProductRequest("Burger", BasePrice: 10.999m)).Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateProduct_Currency_ThreeLetterSupportedOnly()
    {
        Assert.True(_createProduct.Validate(new CreateCatalogProductRequest("Burger", Currency: null)).IsValid);
        Assert.True(_createProduct.Validate(new CreateCatalogProductRequest("Burger", Currency: "pkr")).IsValid);
        Assert.Equal("The currency must be a three-letter currency code.",
            _createProduct.Validate(new CreateCatalogProductRequest("Burger", Currency: "PK")).Errors[0].ErrorMessage);
        Assert.Equal("That currency is not supported by the platform yet.",
            _createProduct.Validate(new CreateCatalogProductRequest("Burger", Currency: "USD")).Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateProduct_SameRulesAsCreate()
    {
        Assert.True(_updateProduct.Validate(new UpdateCatalogProductRequest("Burger", null, null, 100m, null)).IsValid);
        var result = _updateProduct.Validate(new UpdateCatalogProductRequest("", null, null, null, null));
        Assert.False(result.IsValid);
        Assert.Equal("A product name of at most 160 characters is required.", result.Errors[0].ErrorMessage);
    }

    // --- Menus --------------------------------------------------------------

    [Fact]
    public void CreateMenu_Valid_AndBoundaries()
    {
        Assert.True(_createMenu.Validate(new CreateCatalogMenuRequest("Main Menu")).IsValid);
        Assert.True(_createMenu.Validate(new CreateCatalogMenuRequest(new string('M', 160))).IsValid);
        var result = _createMenu.Validate(new CreateCatalogMenuRequest(new string('M', 161)));
        Assert.False(result.IsValid);
        Assert.Equal("A menu name of at most 160 characters is required.", result.Errors[0].ErrorMessage);
        Assert.True(_createMenu.Validate(new CreateCatalogMenuRequest("Main",
            Description: new string('D', 100))).IsValid);
        Assert.Equal("The description must be at most 100 characters.",
            _createMenu.Validate(new CreateCatalogMenuRequest("Main",
                Description: new string('D', 101))).Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateMenu_SameRulesAsCreate()
    {
        Assert.True(_updateMenu.Validate(new UpdateCatalogMenuRequest("Main", null, 0)).IsValid);
        Assert.False(_updateMenu.Validate(new UpdateCatalogMenuRequest(" ", null, 0)).IsValid);
    }

    // --- Sections -------------------------------------------------------------

    [Fact]
    public void CreateSection_NameBoundary_120Passes_121Fails()
    {
        Assert.True(_createSection.Validate(new CreateCatalogMenuSectionRequest(new string('S', 120))).IsValid);
        var result = _createSection.Validate(new CreateCatalogMenuSectionRequest(new string('S', 121)));
        Assert.False(result.IsValid);
        Assert.Equal("A section name of at most 120 characters is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateSection_SameRulesAsCreate()
    {
        Assert.True(_updateSection.Validate(new UpdateCatalogMenuSectionRequest("Burgers", 1)).IsValid);
        Assert.False(_updateSection.Validate(new UpdateCatalogMenuSectionRequest("", 1)).IsValid);
    }

    // --- Menu items -----------------------------------------------------------

    [Fact]
    public void CreateItem_Valid_Passes()
        => Assert.True(_createItem.Validate(new CreateCatalogMenuItemRequest(
            Guid.NewGuid(), Price: 300m)).IsValid);

    [Fact]
    public void CreateItem_PriceAndDescriptionRules()
    {
        Assert.True(_createItem.Validate(new CreateCatalogMenuItemRequest(Guid.NewGuid(), Price: null)).IsValid);
        Assert.Equal("The price must be between zero and the supported maximum.",
            _createItem.Validate(new CreateCatalogMenuItemRequest(Guid.NewGuid(), Price: -5m)).Errors[0].ErrorMessage);
        Assert.True(_createItem.Validate(new CreateCatalogMenuItemRequest(Guid.NewGuid(),
            Description: new string('D', 100))).IsValid);
        Assert.Equal("The description must be at most 100 characters.",
            _createItem.Validate(new CreateCatalogMenuItemRequest(Guid.NewGuid(),
                Description: new string('D', 101))).Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateItem_SameRulesAsCreate()
    {
        Assert.True(_updateItem.Validate(new UpdateCatalogMenuItemRequest(null, 100m, null, 0, true, true, true, true, true)).IsValid);
        Assert.False(_updateItem.Validate(new UpdateCatalogMenuItemRequest(null, 1.005m, null, 0, true, true, true, true, true)).IsValid);
    }

    // --- Variants ---------------------------------------------------------------

    [Fact]
    public void CreateVariant_NameAndPriceRules()
    {
        Assert.True(_createVariant.Validate(new CreateCatalogVariantRequest("Large", Price: 400m)).IsValid);
        Assert.True(_createVariant.Validate(new CreateCatalogVariantRequest(new string('V', 120), Price: 0m)).IsValid);
        var result = _createVariant.Validate(new CreateCatalogVariantRequest(new string('V', 121), Price: 0m));
        Assert.False(result.IsValid);
        Assert.Equal("A name of at most 120 characters is required.", result.Errors[0].ErrorMessage);
        Assert.Equal("The price must be between zero and the supported maximum.",
            _createVariant.Validate(new CreateCatalogVariantRequest("Large", Price: -1m)).Errors[0].ErrorMessage);
        Assert.Equal("The price must have at most two decimal places.",
            _createVariant.Validate(new CreateCatalogVariantRequest("Large", Price: 10.999m)).Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateVariant_SameRulesAsCreate()
    {
        Assert.True(_updateVariant.Validate(new UpdateCatalogVariantRequest("Large", 400m, 0)).IsValid);
        Assert.False(_updateVariant.Validate(new UpdateCatalogVariantRequest("", 400m, 0)).IsValid);
    }

    // --- Modifier groups ----------------------------------------------------------

    private const string SelectionMessage =
        "Selection rules are invalid: minimum cannot be negative, maximum must be at least one, minimum cannot exceed maximum, and a required group needs a minimum of at least one.";

    [Fact]
    public void CreateGroup_ValidCombinations_Pass()
    {
        Assert.True(_createGroup.Validate(new CreateCatalogModifierGroupRequest("Extras", false, 0, 3)).IsValid);
        Assert.True(_createGroup.Validate(new CreateCatalogModifierGroupRequest("Size", true, 1, 1)).IsValid);
    }

    [Theory]
    [InlineData(false, -1, 2)]  // negative minimum
    [InlineData(false, 0, 0)]   // maximum below one
    [InlineData(false, 3, 2)]   // minimum above maximum
    [InlineData(true, 0, 2)]    // required but minimum zero
    public void CreateGroup_InvalidSelectionRules_Fail(bool required, int min, int max)
    {
        var result = _createGroup.Validate(new CreateCatalogModifierGroupRequest("G", required, min, max));
        Assert.False(result.IsValid);
        Assert.Equal(SelectionMessage, result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateGroup_NameRules()
    {
        var result = _createGroup.Validate(new CreateCatalogModifierGroupRequest("", false, 0, 1));
        Assert.False(result.IsValid);
        Assert.Equal("A group name of at most 120 characters is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateGroup_SameRulesAsCreate()
    {
        Assert.True(_updateGroup.Validate(new UpdateCatalogModifierGroupRequest("G", true, 1, 2, 0)).IsValid);
        Assert.False(_updateGroup.Validate(new UpdateCatalogModifierGroupRequest("G", true, 0, 2, 0)).IsValid);
    }

    // --- Modifiers ------------------------------------------------------------------

    [Fact]
    public void CreateModifier_NameAndDeltaRules()
    {
        Assert.True(_createModifier.Validate(new CreateCatalogModifierRequest("Extra Cheese", PriceDelta: 50m)).IsValid);
        Assert.Equal("The price must be between zero and the supported maximum.",
            _createModifier.Validate(new CreateCatalogModifierRequest("Extra Cheese", PriceDelta: -10m)).Errors[0].ErrorMessage);
        Assert.False(_createModifier.Validate(new CreateCatalogModifierRequest(" ", PriceDelta: 0m)).IsValid);
    }

    [Fact]
    public void UpdateModifier_SameRulesAsCreate()
    {
        Assert.True(_updateModifier.Validate(new UpdateCatalogModifierRequest("Extra Cheese", 50m, 0)).IsValid);
        Assert.False(_updateModifier.Validate(new UpdateCatalogModifierRequest("Extra Cheese", 1.001m, 0)).IsValid);
    }

    // --- Branch override --------------------------------------------------------------

    [Fact]
    public void SetBranchOverride_NullPriceValid_MoneyRulesOtherwise()
    {
        Assert.True(_setOverride.Validate(new SetCatalogBranchOverrideRequest(null)).IsValid);
        Assert.True(_setOverride.Validate(new SetCatalogBranchOverrideRequest(150m)).IsValid);
        Assert.Equal("The override price must be between zero and the supported maximum.",
            _setOverride.Validate(new SetCatalogBranchOverrideRequest(-1m)).Errors[0].ErrorMessage);
        Assert.Equal("The override price must have at most two decimal places.",
            _setOverride.Validate(new SetCatalogBranchOverrideRequest(10.999m)).Errors[0].ErrorMessage);
    }

    // --- Menu branch assignment -----------------------------------------------------------

    [Fact]
    public void SetMenuBranches_NullListFails_EmptyListValid()
    {
        var result = _setBranches.Validate(new SetCatalogMenuBranchesRequest(null!));
        Assert.False(result.IsValid);
        Assert.Equal("The branch assignment is required.", result.Errors[0].ErrorMessage);
        // An empty set means "all branches" by design (CAT-10) — valid.
        Assert.True(_setBranches.Validate(new SetCatalogMenuBranchesRequest(Array.Empty<Guid>())).IsValid);
        Assert.True(_setBranches.Validate(new SetCatalogMenuBranchesRequest(new[] { Guid.NewGuid() })).IsValid);
    }
}
