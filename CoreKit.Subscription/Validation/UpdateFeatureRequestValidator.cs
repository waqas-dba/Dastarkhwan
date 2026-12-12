using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>E-09: feature edits previously had no request validator (a
/// D-135 exception). Caps mirror the stored column limits so an over-long
/// edit is a validation refusal, never silent truncation (B-15).</summary>
public sealed class UpdateFeatureRequestValidator : AbstractValidator<UpdateFeatureRequest>
{
    public UpdateFeatureRequestValidator()
    {
        RuleFor(request => request.Name)
            .NotEmpty().MaximumLength(160)
            .WithMessage("A feature name of at most 160 characters is required.");
        RuleFor(request => request.Description).MaximumLength(1000);
        RuleFor(request => request.Unit).MaximumLength(40);
    }
}
