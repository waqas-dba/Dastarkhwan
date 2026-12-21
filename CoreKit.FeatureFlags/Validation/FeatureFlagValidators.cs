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
    /// (e.g. "printing.enabled").</summary>
    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}(\\.[a-z][a-z0-9_]{0,39})+$")]
    public static partial Regex KeyPattern();

    /// <summary>Keys that can never be registered: "registry" and
    /// "audit" are literal route segments under
    /// /platform/feature-flags (GET .../registry, GET .../audit), so
    /// a flag with either key would be shadowed by — and shadow —
    /// those reads at /{key}. Refused explicitly here (validation and
    /// registry synchronization share this shape), not merely by the
    /// dotted-key pattern happening to exclude single words today.</summary>
    public static readonly IReadOnlyList<string> ReservedKeys = new[]
    {
        "registry", "audit",
    };

    public static bool IsReservedKey(string? key)
        => key is not null && ReservedKeys.Contains(key.Trim(), StringComparer.OrdinalIgnoreCase);

    public static bool IsValidKey(string? key)
        => key is not null && key.Length <= 100 && !IsReservedKey(key)
           && KeyPattern().IsMatch(key);

    /// <summary>Owning-module allowlist. Access/Tenant are
    /// deliberately absent: flags must never gate RLS, permission
    /// checks or tenant lifecycle (VER-02 governance). Identity
    /// joins for exactly one owner-approved exception
    /// (2026-12-21): identity.google_sign_in gates the OPTIONAL
    /// Google sign-in method only — password authentication itself
    /// is never flag-gated, and unlink/status stay available while
    /// the flag is off.</summary>
    public static readonly IReadOnlyList<string> OwningModules = new[]
    {
        "Catalog", "Orders", "Delivery", "Payments", "Printing",
        "Store", "Subscription", "FeatureFlags", "Platform",
        "Notifications", "Identity",
    };

    public static bool IsValidEnvironment(string? environment)
        => environment is not null
           && (environment == "*"
               || (environment.Length is >= 1 and <= 40
                   && environment.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')));

    /// <summary>Release-train id YYYY.MM.DD.N (docs/release/
    /// deployment-rollback.md): a real calendar date plus the nth
    /// release that day (N &gt;= 1, no leading-zero padding games
    /// beyond the fixed-width date). RetiredInRelease must take this
    /// shape when set; IntroducedInRelease keeps its historical
    /// free-form bound (registry entries predate the train).</summary>
    [GeneratedRegex(@"^(\d{4})\.(\d{2})\.(\d{2})\.(\d{1,3})$")]
    public static partial Regex ReleaseIdPattern();

    public static bool IsValidReleaseId(string? release)
    {
        if (release is null || release.Length > 40) return false;
        var match = ReleaseIdPattern().Match(release);
        if (!match.Success) return false;
        return int.TryParse(match.Groups[4].Value, out var sequence) && sequence >= 1
            && DateOnly.TryParseExact(
                $"{match.Groups[1].Value}-{match.Groups[2].Value}-{match.Groups[3].Value}",
                "yyyy-MM-dd", out _);
    }

    /// <summary>Ordering leg, applied only when BOTH values parse as
    /// release ids: a flag cannot be retired in an earlier release
    /// than the one that introduced it.</summary>
    public static bool ReleaseOrderValid(string? introduced, string? retired)
    {
        if (!IsValidReleaseId(introduced) || !IsValidReleaseId(retired)) return true;
        return CompareReleaseIds(introduced!, retired!) <= 0;
    }

    private static int CompareReleaseIds(string left, string right)
    {
        var l = left.Split('.').Select(int.Parse).ToArray();
        var r = right.Split('.').Select(int.Parse).ToArray();
        for (var i = 0; i < l.Length; i++)
            if (l[i] != r[i]) return l[i].CompareTo(r[i]);
        return 0;
    }
}

public sealed class CreateFeatureFlagRequestValidator : AbstractValidator<CreateFeatureFlagRequest>
{
    public CreateFeatureFlagRequestValidator()
    {
        RuleFor(r => r.Key).Must(FeatureFlagShape.IsValidKey)
            .WithMessage("The flag key must be dotted lowercase, for example printing.enabled. The keys registry and audit are reserved.");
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
        RuleFor(r => r.RetiredInRelease).MaximumLength(40)
            .Must(r => string.IsNullOrWhiteSpace(r) || FeatureFlagShape.IsValidReleaseId(r.Trim()))
            .WithMessage("The retired-in release must be a release id like 2026.12.20.1.");
        RuleFor(r => r.Reason).MaximumLength(500);
    }
}

public sealed class UpdateFeatureFlagRequestValidator : AbstractValidator<UpdateFeatureFlagRequest>
{
    public UpdateFeatureFlagRequestValidator()
    {
        // Registry identity echoes are optional on update (absent =
        // keep the registry value); shape rules apply only when one
        // is actually sent. A present-but-mismatching echo is the
        // service's definition_immutable refusal, not shape.
        RuleFor(r => r.Name).NotEmpty().MaximumLength(160)
            .When(r => r.Name is not null);
        RuleFor(r => r.Description).MaximumLength(1000);
        RuleFor(r => r.OwningModule).MaximumLength(60);
        RuleFor(r => r.Lifecycle).IsInEnum();
        // Environments may be omitted/null on update: the stored
        // allowlist is then preserved exactly (the emergency-stop
        // path must not round-trip environments, and must keep
        // working when a registry change shrank the effective list
        // to empty). A list that IS provided keeps the historical
        // shape rule — at least one valid environment name.
        RuleFor(r => r.Environments)
            .Must(envs => envs is null || (envs.Count >= 1
                && envs.All(FeatureFlagShape.IsValidEnvironment)))
            .WithMessage("Name at least one environment (or * for every environment), or omit environments to keep the saved list.");
        RuleFor(r => r.EntitlementKeyDependency).MaximumLength(100);
        RuleFor(r => r.IntroducedInRelease).MaximumLength(40);
        RuleFor(r => r.RetiredInRelease).MaximumLength(40)
            .Must(r => string.IsNullOrWhiteSpace(r) || FeatureFlagShape.IsValidReleaseId(r.Trim()))
            .WithMessage("The retired-in release must be a release id like 2026.12.20.1.");
        RuleFor(r => r.Reason).MaximumLength(500);
        // The stamp is required on update: an unstamped write could
        // silently overwrite a concurrent operator's change. A stale
        // (non-empty) stamp is the service's 409, checked against the
        // loaded row; emptiness is shape and refused here.
        RuleFor(r => r.ConcurrencyStamp).NotEmpty()
            .WithMessage("Reload the feature flag and try again (concurrency stamp is required).");
        // Reason-on-engage / reason-on-turn-on are TRANSITION rules
        // (they need the stored before-state), so the service owns
        // them; a validator rule on KillSwitch alone would demand a
        // reason for every edit made while the switch stays engaged.
    }
}

public sealed class SetTenantOverrideRequestValidator : AbstractValidator<SetTenantOverrideRequest>
{
    public SetTenantOverrideRequestValidator()
    {
        RuleFor(r => r.State).IsInEnum();
        RuleFor(r => r.Reason).MaximumLength(500);
        // Turning one business on is never anonymous: Allow needs a
        // reason for the audit row. Block stays optional (emergency
        // exclusion must not wait on prose).
        RuleFor(r => r.Reason).NotEmpty()
            .When(r => r.State == TenantOverrideState.Allow)
            .WithMessage("Give a reason when turning this feature on for a business.");
    }
}
