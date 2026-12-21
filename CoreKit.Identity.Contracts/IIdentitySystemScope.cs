namespace CoreKit.Identity.Contracts;

/// <summary>
/// Review R3 (H-2): the seam for entering the RLS system scope from
/// Identity code that runs before tenant/platform context exists — the
/// platform-token revocation check inside JWT OnTokenValidated (during
/// UseAuthentication, before UseTenant/UseRls) and the logout write.
/// Identity_PlatformRevokedTokens carries FORCE RLS requiring
/// app.is_system or app.is_platform_admin; without this scope the rows
/// are invisible post-activation and a logged-out platform token works
/// again after restart. Identity may only reference Identity.Contracts
/// (module boundary), so the port lives here and Integration adapts it
/// over Access's IRlsSystemScope. Unregistered (partial composition only;
/// AddAccessRls registers the seam unconditionally) = null = no-op.
/// </summary>
public interface IIdentitySystemScope
{
    /// <summary>Enters the system scope until the returned scope is disposed.</summary>
    IDisposable EnterSystem();
}
