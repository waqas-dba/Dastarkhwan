using CoreKit.Identity.Models;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates one progress upsert (design 04 §3): the client-owned key is
/// a bounded lowercase slug (unknown keys are accepted — the client owns
/// the catalogue, the backend must not need a deploy per tutorial) and
/// the step stays inside the same 0..200 bounds the table enforces.
/// </summary>
public sealed class UpdateUserTutorialProgressRequestValidator
    : AbstractValidator<UpdateUserTutorialProgressRequest>
{
    public const string TutorialKeyPattern = "^[a-z0-9][a-z0-9._-]{0,63}$";
    public const int MaxCurrentStep = 200;

    public UpdateUserTutorialProgressRequestValidator()
    {
        RuleFor(request => request.TutorialKey)
            .NotEmpty()
            .Matches(TutorialKeyPattern)
            .WithMessage("Tutorial key must be lowercase letters, digits, dots, underscores or hyphens, at most 64 characters.");

        RuleFor(request => request.CurrentStep)
            .InclusiveBetween(0, MaxCurrentStep)
            .WithMessage($"Current step must be between 0 and {MaxCurrentStep}.");
    }
}
