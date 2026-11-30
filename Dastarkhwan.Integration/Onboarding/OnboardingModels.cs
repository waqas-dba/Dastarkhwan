namespace Dastarkhwan.Integration.Onboarding;

public static class OnboardingStages
{
    public const string VerifyEmail = "verify_email";
    public const string CreateBusiness = "create_business";
    public const string Ready = "ready";
}

public sealed record OnboardingTenant(Guid Id, string Slug, string Name, string Status, bool IsOwner);

public sealed record OnboardingStatus(
    string Stage,
    bool EmailConfirmed,
    Guid? PreferredTenantId,
    IReadOnlyList<OnboardingTenant> Tenants);
