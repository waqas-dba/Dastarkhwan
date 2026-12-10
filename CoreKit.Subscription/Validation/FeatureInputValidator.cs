using System.Text.RegularExpressions;
using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Child validator for a feature definition. Rules lifted verbatim from
/// SubscriptionService.CreateFeatureAsync (SubscriptionPlanOperations): the type
/// must be a defined EntitlementType, key and name are required, and the trimmed
/// key is limited to 100 characters and the trimmed name to 160. Key uniqueness
/// is a database check and stays in the service.
/// Lane D (2026-12-10) additions, all column/route truth the UI mirrors:
/// the key must be dot/underscore-style (letters, digits, '.', '_' or '-'
/// between segments — a key with spaces or symbols cannot be addressed by
/// the /features/{key}/active route or read as an entitlement key), the
/// unit fits its 40-character column and the description its
/// 1000-character column (both previously reached PostgreSQL and failed
/// as a 500 instead of a validation answer).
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

        RuleFor(input => input.Key)
            .Must(key => key is null || FeatureKeyPattern.IsMatch(key.Trim().ToLowerInvariant()))
            .WithMessage("Feature key must use letters, numbers, dots or underscores, for example ordering.delivery.");

        RuleFor(input => input.Unit)
            .Must(unit => unit is null || unit.Trim().Length <= 40)
            .WithMessage("Feature unit is limited to 40 characters.");

        RuleFor(input => input.Description)
            .Must(description => description is null || description.Trim().Length <= 1000)
            .WithMessage("Feature description is limited to 1000 characters.");

        RuleFor(input => input.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name))
            .WithMessage("Feature key and name are required.")
            .Must(name => name is null || name.Trim().Length <= 160)
            .WithMessage("Feature key and name are required and must be within their length limits.");
    }

    private static readonly Regex FeatureKeyPattern =
        new("^[a-z0-9]+([._-][a-z0-9]+)*$", RegexOptions.Compiled);
}
