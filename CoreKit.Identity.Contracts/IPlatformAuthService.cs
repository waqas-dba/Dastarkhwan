using CoreKit.Identity.Common;
using CoreKit.Identity.Models;

namespace CoreKit.Identity.Interfaces;

public interface IPlatformAuthService
{
    Task<IdentityResult<PlatformAuthResponse>> BeginMfaEnrollmentAsync(PlatformAuthRequest request, CancellationToken ct = default);

    /// <summary>
    /// Begin MFA enrollment requires a single-use enrollment token (admin-issued
    /// or platform-session-initiated). The password alone is insufficient.
    /// </summary>
    Task<IdentityResult<PlatformAuthResponse>> BeginMfaEnrollmentWithTokenAsync(PlatformAuthRequest request, string enrollmentToken, CancellationToken ct = default);

    /// <summary>
    /// Issue a single-use enrollment token for a platform member (admin action,
    /// gated exactly like an MFA reset). Only the token's hash is stored; the
    /// raw token is returned here, once, and shown to the member out of band.
    /// </summary>
    Task<IdentityResult<string>> IssueEnrollmentTokenAsync(Guid targetUserId, CancellationToken ct = default);

    /// <summary>
    /// Revoke a pending enrollment token (admin action or expiry).
    /// </summary>
    Task<CoreKit.Identity.Common.IdentityResult> RevokeEnrollmentTokenAsync(string enrollmentToken, CancellationToken ct = default);

    Task<IdentityResult<PlatformAuthResponse>> ConfirmMfaEnrollmentAsync(PlatformAuthRequest request, CancellationToken ct = default);
    Task<IdentityResult<PlatformAuthResponse>> LoginAsync(PlatformAuthRequest request, CancellationToken ct = default);

    /// <summary>
    /// Rotates a platform-purpose refresh family (T5 remember-me) and
    /// mints a fresh platform access token. The raw token comes only
    /// from the HttpOnly dk_platform_refresh cookie (the endpoint
    /// enforces the CSRF header); it is never accepted from or returned
    /// in a JSON body. Refuses tenant-purpose tokens, inactive users,
    /// non-members and MFA-posture violations (D-145).
    /// </summary>
    Task<IdentityResult<PlatformAuthResponse>> RefreshAsync(string? refreshToken, CancellationToken ct = default);

    /// <summary>
    /// Revokes the platform-purpose refresh family a cookie token
    /// belongs to (platform logout, T5). Unknown, absent or
    /// tenant-purpose tokens are a no-op success — a tenant family is
    /// never revoked through the platform surface.
    /// </summary>
    Task<CoreKit.Identity.Common.IdentityResult> RevokePlatformRefreshFamilyAsync(string? refreshToken, CancellationToken ct = default);

    Task<CoreKit.Identity.Common.IdentityResult> ResetMfaAsync(Guid targetUserId, CancellationToken ct = default);
    Task<CoreKit.Identity.Common.IdentityResult> RevokePlatformTokenAsync(CancellationToken ct = default);
}
