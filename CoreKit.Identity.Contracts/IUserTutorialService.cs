using CoreKit.Identity.Common;
using CoreKit.Identity.Models;

namespace CoreKit.Identity.Interfaces;

/// <summary>
/// The signed-in user's own tutorial state (bilingual tutorials Phase B,
/// design 04 §3). Plane-agnostic: the tenant and platform /me/tutorials
/// routes call this same service. Own-account only — the user id always
/// comes from the sub claim, never from the body or route; a missing or
/// inactive account answers NotAuthenticated (401), like GetCurrentUser.
/// No audit rows: this is high-frequency UX state, not account security.
/// </summary>
public interface IUserTutorialService
{
    Task<IdentityResult<UserTutorialsDto>> GetMyTutorialsAsync(CancellationToken ct = default);

    Task<IdentityResult<UserTutorialsDto>> UpdateMyTutorialsAsync(
        UpdateUserTutorialsRequest request, CancellationToken ct = default);

    Task<IdentityResult<UserTutorialProgressDto>> UpdateMyTutorialProgressAsync(
        string tutorialKey, UpdateUserTutorialProgressRequest request, CancellationToken ct = default);
}
