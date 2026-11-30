namespace CoreKit.Identity.Settings;

public sealed class IdentityRegistrationOptions
{
    public const string SectionName = "Identity:Registration";

    /// <summary>
    /// Kill switch for public self-registration. Only meaningful when the host called
    /// AddIdentityRegistration(); when false the endpoint answers as if it does not exist.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
