using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Child validator for one entitlement input. The only pure shape rule that exists
/// for an entitlement input today is the feature-key requirement, checked in the
/// entitlement/override routines of SubscriptionPlanOperations and
/// SubscriptionTenantOperations ("Entitlement feature key is required."). Whether
/// the feature exists and is active, whether the key is duplicated and whether the
/// value fits the feature's type are database/business checks — they stay in the
/// services under their existing subscription.invalid_entitlement /
/// subscription.invalid_override results, and this validator must never grow them.
/// The four-decimal cap below is only a shape bound; the real value rule
/// (registry key, kind match, whole-number counts — T6-02/T6-05) is
/// ValidateEntitlementValue in the service, which also covers overrides
/// and publish, paths this validator never sees.
/// </summary>
public sealed class EntitlementInputValidator : AbstractValidator<EntitlementInput>
{
    public EntitlementInputValidator()
    {
        RuleFor(input => input.FeatureKey)
            .Must(key => !string.IsNullOrWhiteSpace(key))
            .WithMessage("Entitlement feature key is required.");
        RuleFor(input => input.NumericValue)
            .Must(v => v is null || decimal.Round(v.Value, 4) == v.Value)
            .WithMessage("Entitlement numeric values must have at most four decimal places.");
    }
}
