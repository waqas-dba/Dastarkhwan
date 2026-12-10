namespace CoreKit.Identity.Settings;

public sealed class IdentityPasswordResetOptions
{
    public const string SectionName = "Identity:PasswordReset";
    /// <summary>Reset-link lifetime. 24h, aligned with the email-verification
    /// token lifetime (owner direction 2026-12-10: 60 minutes was too short).</summary>
    public int TokenMinutes { get; set; } = 1440;

    /// <summary>Minimum seconds between reset emails for the same account (0 disables). Stops email bombing.</summary>
    public int RequestCooldownSeconds { get; set; } = 60;
}
