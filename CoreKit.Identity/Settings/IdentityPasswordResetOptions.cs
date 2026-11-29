namespace CoreKit.Identity.Settings;

public sealed class IdentityPasswordResetOptions
{
    public const string SectionName = "Identity:PasswordReset";
    public int TokenMinutes { get; set; } = 60;

    /// <summary>Minimum seconds between reset emails for the same account (0 disables). Stops email bombing.</summary>
    public int RequestCooldownSeconds { get; set; } = 60;
}
