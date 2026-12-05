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
    /// false (the default) = conceal it exactly like a duplicate e-mail: the registration
    ///         answers 202 silently and creates no account, so the response cannot be used
    ///         to probe which mobile numbers are registered (SEC-2/BL-1, owner ruling F-1,
    ///         D-054). A mobile number is a login identifier, so revealing its registration
    ///         status by default would be an account-enumeration oracle.
    /// true  = explicit opt-in only: the person is told with a 409 conflict (better for real
    ///         users who mistyped, but it lets anyone probe which mobiles are registered).
    ///         Set this only deliberately, never as a shipped default.
    /// </summary>
    public bool RevealMobileConflict { get; set; } = false;
}
