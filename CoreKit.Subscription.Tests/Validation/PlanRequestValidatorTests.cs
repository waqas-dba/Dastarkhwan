using Xunit;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Validation;

namespace CoreKit.Subscription.Tests.Validation;

// Validator unit tests for the plan/feature request shapes (FluentValidation
// Stage 4). The limits asserted here are the ones lifted verbatim from the
// Subscription service operation files — plan code 80, name 160, category 40,
// feature key 100, feature name 160, the D-100 money standard — never invented.
public sealed class PlanRequestValidatorTests
{
    private readonly CreatePlanRequestValidator _createPlan = new();
    private readonly UpdateDraftPlanRequestValidator _updateDraft = new();

    private static CreatePlanRequest ValidCreatePlan() => new(
        "STANDARD", "Standard plan", null, "Standard", PlanVisibility.Public, 1, false,
        1000m, 10000m, "PKR", 14, 7,
        new[] { new EntitlementInput("digital_menu", true), new EntitlementInput("staff_limit", NumericValue: 10) });

    private static UpdateDraftPlanRequest ValidUpdateDraft() => new(
        "Standard plan", null, "Standard", PlanVisibility.Public, 1, false,
        1000m, 10000m, "PKR", 14, 7,
        new[] { new EntitlementInput("digital_menu", true) });

    [Fact]
    public void CreatePlan_Valid_Passes()
        => Assert.True(_createPlan.Validate(ValidCreatePlan()).IsValid);

    [Fact]
    public void UpdateDraft_Valid_Passes()
        => Assert.True(_updateDraft.Validate(ValidUpdateDraft()).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CreatePlan_CodeMissing_Fails(string code)
    {
        var result = _createPlan.Validate(ValidCreatePlan() with { Code = code });
        Assert.False(result.IsValid);
        Assert.Equal("Plan code is required and limited to 80 characters.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreatePlan_CodeLengthBoundary_80Passes_81Fails()
    {
        Assert.True(_createPlan.Validate(ValidCreatePlan() with { Code = new string('C', 80) }).IsValid);
        var over = _createPlan.Validate(ValidCreatePlan() with { Code = new string('C', 81) });
        Assert.False(over.IsValid);
        Assert.Equal("Plan code is required and limited to 80 characters.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreatePlan_NameLengthBoundary_160Passes_161Fails()
    {
        Assert.True(_createPlan.Validate(ValidCreatePlan() with { Name = new string('N', 160) }).IsValid);
        var over = _createPlan.Validate(ValidCreatePlan() with { Name = new string('N', 161) });
        Assert.False(over.IsValid);
        Assert.Equal("Plan name is required and limited to 160 characters.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreatePlan_CategoryLengthBoundary_40Passes_41Fails()
    {
        Assert.True(_createPlan.Validate(ValidCreatePlan() with { Category = new string('K', 40) }).IsValid);
        Assert.False(_createPlan.Validate(ValidCreatePlan() with { Category = new string('K', 41) }).IsValid);
    }

    [Fact]
    public void CreatePlan_NameMissing_Fails()
        => Assert.False(_createPlan.Validate(ValidCreatePlan() with { Name = " " }).IsValid);

    [Fact]
    public void CreatePlan_InvalidVisibility_FailsFirst()
    {
        var result = _createPlan.Validate(ValidCreatePlan() with { Visibility = (PlanVisibility)99 });
        Assert.False(result.IsValid);
        Assert.Equal("Plan visibility is invalid.", result.Errors[0].ErrorMessage);
    }

    [Theory]
    [InlineData("PK")]
    [InlineData("PKRX")]
    [InlineData("P1R")]
    [InlineData("")]
    public void CreatePlan_CurrencyNotThreeLetters_Fails(string currency)
    {
        var result = _createPlan.Validate(ValidCreatePlan() with { Currency = currency });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Currency must be a three-letter code.");
    }

    [Fact]
    public void CreatePlan_CurrencyLowercase_Passes_ServiceNormalizesIt()
        => Assert.True(_createPlan.Validate(ValidCreatePlan() with { Currency = "pkr" }).IsValid);

    [Theory]
    [InlineData(-1, 7)]
    [InlineData(366, 7)]
    [InlineData(14, -1)]
    [InlineData(14, 91)]
    public void CreatePlan_TrialOrGraceOutOfRange_Fails(int trialDays, int graceDays)
    {
        var result = _createPlan.Validate(ValidCreatePlan() with { TrialDays = trialDays, GracePeriodDays = graceDays });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Trial and grace periods are outside the supported range.");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(365, 90)]
    public void CreatePlan_TrialAndGraceAtBounds_Pass(int trialDays, int graceDays)
        => Assert.True(_createPlan.Validate(ValidCreatePlan() with { TrialDays = trialDays, GracePeriodDays = graceDays }).IsValid);

    [Fact]
    public void CreatePlan_PriceScale_OverTwoDecimalPlaces_FailsWithMoneyStandardMessage()
    {
        var result = _createPlan.Validate(ValidCreatePlan() with { MonthlyPrice = 1000.001m });
        Assert.False(result.IsValid);
        Assert.Equal("Prices must have at most two decimal places.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreatePlan_NegativePrice_FailsWithRangeMessage()
    {
        var result = _createPlan.Validate(ValidCreatePlan() with { AnnualPrice = -1m });
        Assert.False(result.IsValid);
        Assert.Equal("Prices must fit the supported non-negative currency range.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreatePlan_ZeroPrices_Pass()
        => Assert.True(_createPlan.Validate(ValidCreatePlan() with { MonthlyPrice = 0m, AnnualPrice = 0m }).IsValid);

    [Fact]
    public void CreatePlan_NullEntitlements_Fails()
    {
        var result = _createPlan.Validate(ValidCreatePlan() with { Entitlements = null! });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Entitlements are required.");
    }

    [Fact]
    public void CreatePlan_EntitlementWithBlankKey_FailsViaChildValidator()
    {
        var result = _createPlan.Validate(ValidCreatePlan() with
        {
            Entitlements = new[] { new EntitlementInput("  ", true) }
        });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Entitlement feature key is required.");
    }

    [Fact]
    public void UpdateDraft_PriceScale_FailsWithMoneyStandardMessage()
    {
        var result = _updateDraft.Validate(ValidUpdateDraft() with { MonthlyPrice = 1500.001m });
        Assert.False(result.IsValid);
        Assert.Equal("Prices must have at most two decimal places.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateDraft_InvalidVisibility_FailsFirst()
    {
        var result = _updateDraft.Validate(ValidUpdateDraft() with { Visibility = (PlanVisibility)42 });
        Assert.False(result.IsValid);
        Assert.Equal("Plan visibility is invalid.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateDraft_NameLengthBoundary_160Passes_161Fails()
    {
        Assert.True(_updateDraft.Validate(ValidUpdateDraft() with { Name = new string('N', 160) }).IsValid);
        Assert.False(_updateDraft.Validate(ValidUpdateDraft() with { Name = new string('N', 161) }).IsValid);
    }
}

public sealed class FeatureRequestValidatorTests
{
    private readonly CreateFeatureRequestValidator _validator = new();
    private readonly FeatureInputValidator _feature = new();
    private readonly EntitlementInputValidator _entitlement = new();

    private static FeatureInput ValidFeature() => new("digital_menu", "Digital menu", null, EntitlementType.Boolean);

    [Fact]
    public void CreateFeature_Valid_Passes()
        => Assert.True(_validator.Validate(new CreateFeatureRequest(ValidFeature())).IsValid);

    [Fact]
    public void CreateFeature_NullFeature_Fails()
    {
        var result = _validator.Validate(new CreateFeatureRequest(null!));
        Assert.False(result.IsValid);
        Assert.Equal("Feature details are required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Feature_InvalidType_Fails()
    {
        var result = _feature.Validate(ValidFeature() with { Type = (EntitlementType)99 });
        Assert.False(result.IsValid);
        Assert.Equal("Feature type is invalid.", result.Errors[0].ErrorMessage);
    }

    [Theory]
    [InlineData("", "Name")]
    [InlineData("key", "  ")]
    public void Feature_KeyOrNameMissing_Fails(string key, string name)
    {
        var result = _feature.Validate(ValidFeature() with { Key = key, Name = name });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Feature key and name are required.");
    }

    [Fact]
    public void Feature_KeyLengthBoundary_100Passes_101Fails()
    {
        Assert.True(_feature.Validate(ValidFeature() with { Key = new string('k', 100) }).IsValid);
        var over = _feature.Validate(ValidFeature() with { Key = new string('k', 101) });
        Assert.False(over.IsValid);
        Assert.Contains(over.Errors, e => e.ErrorMessage
            == "Feature key and name are required and must be within their length limits.");
    }

    [Fact]
    public void Feature_NameLengthBoundary_160Passes_161Fails()
    {
        Assert.True(_feature.Validate(ValidFeature() with { Name = new string('n', 160) }).IsValid);
        Assert.False(_feature.Validate(ValidFeature() with { Name = new string('n', 161) }).IsValid);
    }

    [Fact]
    public void Entitlement_KeyPresent_Passes_BlankKey_Fails()
    {
        Assert.True(_entitlement.Validate(new EntitlementInput("staff_limit", NumericValue: 5)).IsValid);
        var blank = _entitlement.Validate(new EntitlementInput(" ", true));
        Assert.False(blank.IsValid);
        Assert.Equal("Entitlement feature key is required.", blank.Errors[0].ErrorMessage);
    }

    [Fact]
    public void PublishPlan_AnyEffectiveDate_Passes_ClockRuleStaysInService()
        => Assert.True(new PublishPlanRequestValidator().Validate(
            new PublishPlanRequest(DateTime.UtcNow.AddYears(-1))).IsValid);
}
