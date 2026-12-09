using FluentValidation;

namespace CoreKit.Access.Validation;

/// <summary>
/// Validates the shape of an add-platform-member request. The single rule
/// is lifted verbatim from PlatformMembershipService.AddMemberAsync, which
/// previously rejected an empty user id before its authorization guard
/// with the same message ("A user id is required.", kind Validation, code
/// "validation.failed"); the service still executes this validator at
/// exactly that position. Whether the user exists and is active is a
/// directory lookup and stays in the service.
/// </summary>
public sealed class AddPlatformMemberRequestValidator : AbstractValidator<AddPlatformMemberRequest>
{
    public AddPlatformMemberRequestValidator()
    {
        RuleFor(request => request.UserId)
            .Must(userId => userId != Guid.Empty)
            .WithMessage("A user id is required.");
    }
}
