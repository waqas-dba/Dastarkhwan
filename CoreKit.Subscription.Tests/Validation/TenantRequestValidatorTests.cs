using Xunit;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Validation;

namespace CoreKit.Subscription.Tests.Validation;

// Validator unit tests for the tenant/agreement request shapes (FluentValidation
// Stage 4): assignment, plan selection/change, grace extension and the rule-free
// change/cancellation payloads. Limits lifted verbatim from
// SubscriptionTenantOperations (trial 0–365, grace days 1–90, reason ≤500, the
// agreed price's D-100 money standard).
public sealed class TenantRequestValidatorTests
{
    private readonly AssignSubscriptionRequestValidator _assign = new();
    private readonly TenantPlanRequestValidator _tenantPlan = new();
    private readonly ChangePlanRequestValidator _changePlan = new();
    private readonly ExtendGracePeriodRequestValidator _grace = new();

    private static AssignSubscriptionRequest ValidAssign() => new(
        Guid.NewGuid(), Guid.NewGuid(), BillingCycle.Monthly);

    [Fact]
    public void Assign_Valid_Passes()
        => Assert.True(_assign.Validate(ValidAssign()).IsValid);

    [Fact]
    public void Assign_EmptyTenantId_Fails()
    {
        var result = _assign.Validate(ValidAssign() with { TenantId = Guid.Empty });
        Assert.False(result.IsValid);
        Assert.Equal("Tenant id is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Assign_InvalidBillingCycle_Fails()
    {
        var result = _assign.Validate(ValidAssign() with { BillingCycle = (BillingCycle)99 });
        Assert.False(result.IsValid);
        Assert.Equal("Billing cycle is invalid.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Assign_EmptyPlanVersionId_Fails()
        => Assert.False(_assign.Validate(ValidAssign() with { PlanVersionId = Guid.Empty }).IsValid);

    [Fact]
    public void Assign_AgreedPriceScale_FailsWithAssignmentMessage()
    {
        var result = _assign.Validate(ValidAssign() with { AgreedPrice = 999.999m });
        Assert.False(result.IsValid);
        Assert.Equal("The agreed price must have at most two decimal places.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Assign_NegativeAgreedPrice_FailsWithRangeMessage()
    {
        var result = _assign.Validate(ValidAssign() with { AgreedPrice = -1m });
        Assert.False(result.IsValid);
        Assert.Equal("Agreed price is outside the supported currency range.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Assign_NoAgreedPrice_Passes()
        => Assert.True(_assign.Validate(ValidAssign() with { AgreedPrice = null }).IsValid);

    [Theory]
    [InlineData(0)]
    [InlineData(365)]
    public void Assign_TrialDaysAtBounds_Pass(int trialDays)
        => Assert.True(_assign.Validate(ValidAssign() with { TrialDays = trialDays }).IsValid);

    [Theory]
    [InlineData(-1)]
    [InlineData(366)]
    public void Assign_TrialDaysOutOfRange_Fails(int trialDays)
    {
        var result = _assign.Validate(ValidAssign() with { TrialDays = trialDays });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Trial duration must be between 0 and 365 days.");
    }

    [Fact]
    public void Assign_OverrideWithBlankKey_FailsViaChildValidator()
    {
        var result = _assign.Validate(ValidAssign() with
        {
            Overrides = new[] { new EntitlementInput("", true) }
        });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Entitlement feature key is required.");
    }

    [Fact]
    public void TenantPlan_Valid_Passes()
        => Assert.True(_tenantPlan.Validate(new TenantPlanRequest(Guid.NewGuid(), BillingCycle.Annual)).IsValid);

    [Fact]
    public void TenantPlan_InvalidBillingCycle_FailsFirst()
    {
        var result = _tenantPlan.Validate(new TenantPlanRequest(Guid.NewGuid(), (BillingCycle)7));
        Assert.False(result.IsValid);
        Assert.Equal("Billing cycle is invalid.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void TenantPlan_EmptyPlanVersionId_Fails()
        => Assert.False(_tenantPlan.Validate(new TenantPlanRequest(Guid.Empty, BillingCycle.Monthly)).IsValid);

    [Fact]
    public void ChangePlan_Valid_Passes()
        => Assert.True(_changePlan.Validate(new ChangePlanRequest(Guid.NewGuid(), BillingCycle.Monthly)).IsValid);

    [Fact]
    public void ChangePlan_InvalidBillingCycle_Fails()
        => Assert.False(_changePlan.Validate(new ChangePlanRequest(Guid.NewGuid(), (BillingCycle)(-1))).IsValid);

    [Fact]
    public void ChangePlan_EmptyPlanVersionId_Fails()
        => Assert.False(_changePlan.Validate(new ChangePlanRequest(Guid.Empty, BillingCycle.Monthly)).IsValid);

    [Theory]
    [InlineData(1)]
    [InlineData(90)]
    public void Grace_DaysAtBounds_Pass(int days)
        => Assert.True(_grace.Validate(new ExtendGracePeriodRequest(days, "Reason.")).IsValid);

    [Theory]
    [InlineData(0)]
    [InlineData(91)]
    [InlineData(-5)]
    public void Grace_DaysOutOfRange_FailOnAdditionalDays(int days)
    {
        var result = _grace.Validate(new ExtendGracePeriodRequest(days, "Reason."));
        Assert.False(result.IsValid);
        Assert.Equal(nameof(ExtendGracePeriodRequest.AdditionalDays), result.Errors[0].PropertyName);
        Assert.Equal("Grace extension must be from 1 to 90 days.", result.Errors[0].ErrorMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Grace_ReasonMissing_FailsOnReason(string reason)
    {
        var result = _grace.Validate(new ExtendGracePeriodRequest(10, reason));
        Assert.False(result.IsValid);
        Assert.Equal(nameof(ExtendGracePeriodRequest.Reason), result.Errors[0].PropertyName);
        Assert.Equal("A reason for the grace extension is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Grace_ReasonLengthBoundary_500Passes_501Fails()
    {
        Assert.True(_grace.Validate(new ExtendGracePeriodRequest(10, new string('x', 500))).IsValid);
        var over = _grace.Validate(new ExtendGracePeriodRequest(10, new string('x', 501)));
        Assert.False(over.IsValid);
        Assert.Equal("The grace extension reason must be 500 characters or fewer.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Cancel_AnyPayload_Passes_ShapeIsRuleFreeByDesign()
        => Assert.True(new CancelSubscriptionRequestValidator().Validate(
            new CancelSubscriptionRequest(false, new string('r', 5000))).IsValid);

    [Fact]
    public void Change_AnyPayload_Passes_ShapeIsRuleFreeByDesign()
        => Assert.True(new ChangeSubscriptionRequestValidator().Validate(
            new ChangeSubscriptionRequest(new string('r', 5000))).IsValid);
}
