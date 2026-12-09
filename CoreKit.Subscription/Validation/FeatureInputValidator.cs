using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Child validator for a feature definition. Rules lifted verbatim from
/// SubscriptionService.CreateFeatureAsync (SubscriptionPlanOperations): the type
/// must be a defined EntitlementType, key and name are required, and the trimmed
/// key is limited to 100 characters and the trimmed name to 160. Key uniqueness
/// is a database check and stays in the service.
/// </summary>
public sealed class FeatureInputValidator : AbstractValidator<FeatureInput>
{
    public FeatureInputValidator()
    {
        RuleFor(input => input.Type)
            .Must(type => Enum.IsDefined(type))
            .WithMessage("Feature type is invalid.");

        RuleFor(input => input.Key)
            .Must(key => !string.IsNullOrWhiteSpace(key))
            .WithMessage("Feature key and name are required.")
            .Must(key => key is null || key.Trim().Length <= 100)
            .WithMessage("Feature key and name are required and must be within their length limits.");

        RuleFor(input => input.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name))
            .WithMessage("Feature key and name are required.")
            .Must(name => name is null || name.Trim().Length <= 160)
            .WithMessage("Feature key and name are required and must be within their length limits.");
    }
}
