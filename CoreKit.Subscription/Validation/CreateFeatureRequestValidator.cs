using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a feature-creation request: the feature payload must be
/// present (SubscriptionService.CreateFeatureAsync: "Feature details are
/// required.") and satisfy FeatureInputValidator. Feature-key uniqueness stays
/// in the service (subscription.feature_duplicate).
/// </summary>
public sealed class CreateFeatureRequestValidator : AbstractValidator<CreateFeatureRequest>
{
    public CreateFeatureRequestValidator()
    {
        RuleFor(request => request.Feature)
            .Must(feature => feature is not null)
            .WithMessage("Feature details are required.");

        RuleFor(request => request.Feature)
            .SetValidator(new FeatureInputValidator());
    }
}
