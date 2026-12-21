using CoreKit.Notifications.Contracts;
using FluentValidation;

namespace CoreKit.Notifications.Validation;

/// <summary>Device registration shape. The identifier is opaque
/// (fid/token, or the web client's "fcm-web" registration token);
/// only presence, kind vocabulary and length caps are judged —
/// never its structure. PlatformHint is display-only
/// (ios-web/android-web/desktop-web from the web client).</summary>
public sealed class RegisterDeviceRequestValidator : AbstractValidator<RegisterDeviceRequest>
{
    public RegisterDeviceRequestValidator()
    {
        RuleFor(x => x.Identifier)
            .NotEmpty().WithMessage("A device identifier is required.")
            .MaximumLength(1024).WithMessage("The device identifier is too long.");
        RuleFor(x => x.Kind)
            .Must(kind => kind is not null
                && (kind.Trim().Equals("fid", StringComparison.OrdinalIgnoreCase)
                    || kind.Trim().Equals("token", StringComparison.OrdinalIgnoreCase)
                    || kind.Trim().Equals("fcm-web", StringComparison.OrdinalIgnoreCase)))
            .WithMessage("The identifier kind must be fid, token or fcm-web.");
        RuleFor(x => x.PlatformHint)
            .MaximumLength(32).WithMessage("The platform hint is too long.");
    }
}

/// <summary>Preference toggle shape: closed category vocabulary.
/// Security passes shape validation and is refused in the service
/// with the mandatory-category message; unknown categories fail
/// here, ineligible ones fail closed in the service.</summary>
public sealed class UpdatePreferenceRequestValidator : AbstractValidator<UpdatePreferenceRequest>
{
    public UpdatePreferenceRequestValidator()
    {
        RuleFor(x => x.Category)
            .Must(category => NotificationCategories.IsKnown(
                category?.Trim().ToLowerInvariant()))
            .WithMessage("Choose a valid alert type.");
    }
}
