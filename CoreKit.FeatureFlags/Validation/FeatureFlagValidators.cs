using System.Text.RegularExpressions;
using CoreKit.FeatureFlags.Contracts;
using FluentValidation;

namespace CoreKit.FeatureFlags.Validation;

/// <summary>Shared shape rules for flag writes. Column caps are
/// restated here so an over-long value answers validation, never a
/// database error (the D-172 parity rule).</summary>
public static partial class FeatureFlagShape
{
    /// <summary>Dotted lowercase key, at least two segments
    /// (e.g. "reports.advanced").</summary>
    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}(\\.[a-z][a-z0-9_]{0,39})+$")]
    public static partial Regex KeyPattern();

    public static bool IsValidKey(string? key)
        => key is not null && key.Length <= 100 && KeyPattern().IsMatch(key);

    /// <summary>Owning-module allowlist. Identity/Access/Tenant are
    /// deliberately absent: flags must never gate authentication, RLS,
    /// permission checks or tenant lifecycle (VER-02 governance).</summary>
    public static readonly IReadOnlyList<string> OwningModules = new[]
    {
        "Catalog", "Orders", "Delivery", "Payments", "Printing",
        "Store", "Subscription", "FeatureFlags", "Platform",
    };

    public static bool IsValidEnvironment(string? environment)
        => environment is not null
           && (environment == "*"
               || (environment.Length is >= 1 and <= 40
                   && environment.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')));
}

public sealed class CreateFeatureFlagRequestValidator : AbstractValidator<CreateFeatureFlagRequest>
{
    public CreateFeatureFlagRequestValidator()
    {
        RuleFor(r => r.Key).Must(FeatureFlagShape.IsValidKey)
            .WithMessage("The flag key must be dotted lowercase, for example reports.advanced.");
        RuleFor(r => r.Name).NotEmpty().MaximumLength(160);
        RuleFor(r => r.Description).MaximumLength(1000);
        RuleFor(r => r.OwningModule)
            .Must(m => FeatureFlagShape.OwningModules.Contains(m, StringComparer.Ordinal))
            .WithMessage("The owning module is not a module a flag may gate.");
        RuleFor(r => r.Lifecycle).IsInEnum();
        RuleFor(r => r.Environments).NotNull()
            .Must(envs => envs is not null && envs.Count >= 1
                && envs.All(FeatureFlagShape.IsValidEnvironment))
            .WithMessage("Name at least one environment (or * for every environment).");
        RuleFor(r => r.EntitlementKeyDependency).MaximumLength(100);
        RuleFor(r => r.IntroducedInRelease).MaximumLength(40);
        RuleFor(r => r.Reason).MaximumLength(500);
    }
}

public sealed class UpdateFeatureFlagRequestValidator : AbstractValidator<UpdateFeatureFlagRequest>
{
    public UpdateFeatureFlagRequestValidator()
    {
        RuleFor(r => r.Name).NotEmpty().MaximumLength(160);
        RuleFor(r => r.Description).MaximumLength(1000);
        RuleFor(r => r.Lifecycle).IsInEnum();
        RuleFor(r => r.Environments).NotNull()
            .Must(envs => envs is not null && envs.Count >= 1
                && envs.All(FeatureFlagShape.IsValidEnvironment))
            .WithMessage("Name at least one environment (or * for every environment).");
        RuleFor(r => r.EntitlementKeyDependency).MaximumLength(100);
        RuleFor(r => r.IntroducedInRelease).MaximumLength(40);
        RuleFor(r => r.Reason).MaximumLength(500);
        // Engaging the emergency stop without saying why is refused:
        // the audit row is the incident record.
        RuleFor(r => r.Reason).NotEmpty()
            .When(r => r.KillSwitch)
            .WithMessage("Give a reason when engaging the kill switch.");
    }
}

public sealed class SetTenantOverrideRequestValidator : AbstractValidator<SetTenantOverrideRequest>
{
    public SetTenantOverrideRequestValidator()
    {
        RuleFor(r => r.State).IsInEnum();
        RuleFor(r => r.Reason).MaximumLength(500);
    }
}
