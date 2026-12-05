namespace CoreKit.Identity.Settings;

public sealed class IdentityEmailVerificationOptions
{
    public const string SectionName = "Identity:EmailVerification";

    /// <summary>
    /// When true, a user whose email is not confirmed cannot sign in or refresh a session.
    /// On by default (SEC-6, D-067): the code default now matches the Production
    /// posture, so a deployment that forgets the setting fails secure instead of
    /// silently admitting unconfirmed accounts. Turn it off explicitly only where
    /// an administrator creates the accounts.
    /// </summary>
    public bool RequireConfirmedEmail { get; set; } = true;

    /// <summary>How long a verification token stays valid.</summary>
    public int TokenHours { get; set; } = 24;

    /// <summary>Minimum wait before the same user may ask for another email.</summary>
    public int ResendCooldownSeconds { get; set; } = 60;
}