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
    Task<CoreKit.Identity.Common.IdentityResult> ResetMfaAsync(Guid targetUserId, CancellationToken ct = default);
    Task<CoreKit.Identity.Common.IdentityResult> RevokePlatformTokenAsync(CancellationToken ct = default);
}
