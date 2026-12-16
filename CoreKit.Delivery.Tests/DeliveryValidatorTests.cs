using CoreKit.Delivery.Contracts;
using CoreKit.Delivery.Validation;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>Request-shape validators (moved from Store/Orders validator
/// suites): fee money rule, radius bounds, transition reason cap.</summary>
public sealed class DeliveryValidatorTests
{
    private readonly UpdateDeliverySettingsRequestValidator _settings = new();
    private readonly DeliveryTransitionRequestValidator _transition = new();
    private readonly AssignDeliveryRiderRequestValidator _assign = new();
    private readonly DeliveryCheckRequestValidator _check = new();

    [Fact]
    public void Settings_valid_passes()
    {
        Assert.True(_settings.Validate(new UpdateDeliverySettingsRequest(false, 0m, null)).IsValid);
        // Shape only: the radius cap is config (service-side), so a
        // large-but-well-formed radius passes the validator.
        Assert.True(_settings.Validate(new UpdateDeliverySettingsRequest(true, 250m, 20000m)).IsValid);
    }

    [Fact]
    public void Settings_fee_money_rule()
    {
        Assert.Equal("The delivery fee must be between zero and the supported maximum.",
            _settings.Validate(new UpdateDeliverySettingsRequest(true, -1m, null)).Errors[0].ErrorMessage);
        Assert.Equal("The delivery fee must have at most two decimal places.",
            _settings.Validate(new UpdateDeliverySettingsRequest(true, 10.999m, null)).Errors[0].ErrorMessage);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(5.555)]
    public void Settings_radius_invalid_fails(decimal radius)
    {
        var result = _settings.Validate(new UpdateDeliverySettingsRequest(true, 100m, radius));
        Assert.False(result.IsValid);
        Assert.Equal("The delivery radius must be a positive number of kilometres with at most two decimal places.",
            result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Transition_reason_cap_and_assign_rule_free()
    {
        Assert.True(_transition.Validate(
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched)).IsValid);
        Assert.False(_transition.Validate(
            new DeliveryTransitionRequest(DeliveryStatus.DeliveryFailed, new string('r', 501))).IsValid);
        Assert.True(_assign.Validate(new AssignDeliveryRiderRequest(null)).IsValid);
        Assert.True(_assign.Validate(new AssignDeliveryRiderRequest(Guid.NewGuid())).IsValid);
        Assert.True(_check.Validate(new DeliveryCheckRequest(null, null)).IsValid);
    }
}
