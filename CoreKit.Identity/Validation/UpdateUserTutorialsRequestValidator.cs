using CoreKit.Identity.Models;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>Shared UTC normalization for tutorial timestamps: an offset
/// input arrives as local time and is converted; a naive input is read as
/// UTC (clients send ISO-8601 UTC). Validator and service must agree, or
/// a remind time could pass validation and store shifted.</summary>
internal static class TutorialTime
{
    public static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}

/// <summary>
/// Validates the partial tutorial-state update (design 04 §3): language
/// en|ur, welcomeState unseen|remind|dismissed, and a remind time that is
/// in the future and at most 30 days out. Null means "leave unchanged"
/// for every field, except that a remind time on its own means "remind".
/// </summary>
public sealed class UpdateUserTutorialsRequestValidator : AbstractValidator<UpdateUserTutorialsRequest>
{
    public const int MaxRemindDays = 30;

    private readonly TimeProvider _time;

    // Optional so hand-built instances (service fallback, tests) keep
    // working; production composition supplies the registered clock.
    public UpdateUserTutorialsRequestValidator(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;

        RuleFor(request => request.Language)
            .Must(language => language is null or "en" or "ur")
            .WithMessage("Language must be \"en\" or \"ur\".");

        RuleFor(request => request.WelcomeState)
            .Must(state => state is null
                or TutorialWelcomeStates.Unseen
                or TutorialWelcomeStates.Remind
                or TutorialWelcomeStates.Dismissed)
            .WithMessage("Welcome state must be \"unseen\", \"remind\" or \"dismissed\".");

        RuleFor(request => request.WelcomeRemindAfterUtc)
            .Must(remind => remind is null || TutorialTime.NormalizeUtc(remind.Value) > Now())
            .WithMessage("The remind time must be in the future.")
            .Must(remind => remind is null
                || TutorialTime.NormalizeUtc(remind.Value) <= Now().AddDays(MaxRemindDays))
            .WithMessage($"The remind time must be within {MaxRemindDays} days.");

        RuleFor(request => request)
            .Must(request => request.WelcomeState != TutorialWelcomeStates.Remind
                || request.WelcomeRemindAfterUtc is not null)
            .WithMessage("A remind time is required when the welcome state is \"remind\".")
            .Must(request => request.WelcomeState is null or TutorialWelcomeStates.Remind
                || request.WelcomeRemindAfterUtc is null)
            .WithMessage("A remind time can only be sent with the \"remind\" welcome state.");
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
