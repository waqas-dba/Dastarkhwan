namespace CoreKit.Identity.Settings;

public sealed class IdentityRegistrationOptions
{
    public const string SectionName = "Identity:Registration";

    /// <summary>
    /// Kill switch for public self-registration. Only meaningful when the host called
    /// AddIdentityRegistration(); when false the endpoint answers as if it does not exist.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// When the e-mail is new but the mobile number already belongs to an account, say so.
    /// true  = the person is told (better for real users, lets someone probe which mobiles are registered)
    /// false = treat it like a duplicate e-mail and answer 202 silently (the old behaviour)
    /// </summary>
    public bool RevealMobileConflict { get; set; } = true;
}
