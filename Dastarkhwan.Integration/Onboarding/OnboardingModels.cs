namespace Dastarkhwan.Integration.Onboarding;

public static class OnboardingStages
{
    public const string VerifyEmail = "verify_email";
    public const string CreateBusiness = "create_business";
    public const string Ready = "ready";
}

public sealed record OnboardingTenant(Guid Id, string Name, string Status, bool IsOwner);

/// <summary>Legacy stage fields are retained verbatim for compatibility;
/// Readiness (OB-03, additive) is the truthful per-requirement verdict —
/// stage "ready" alone never meant setup was complete.</summary>
public sealed record OnboardingStatus(
    string Stage,
    bool EmailConfirmed,
    Guid? PreferredTenantId,
    IReadOnlyList<OnboardingTenant> Tenants,
    OnboardingReadiness? Readiness = null);
