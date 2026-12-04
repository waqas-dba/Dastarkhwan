using CoreKit.Access.Contracts;
using CoreKit.Identity.Contracts;
using System.Security.Claims;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Adds a platform admin claim to the access token when the user is a platform administrator.
/// This allows ClaimsAccessScopeContext to determine platform scope without a blocking DB call.
/// Implements Identity's single token-claims contract directly (D-032); it never used the
/// roles/permissions parameters of the retired Access-side contract.
/// Registered in the composition per D-034 (owner decision): the claim selects the caller's
/// scope in ClaimsAccessScopeContext; it grants nothing by itself, because every permission
/// decision still reads database effective access per request.
/// </summary>
public sealed class PlatformAdminClaimsContributor : ITokenClaimsContributor
{
    private readonly IPlatformAdministratorProvider _platformAdminProvider;

    public PlatformAdminClaimsContributor(IPlatformAdministratorProvider platformAdminProvider)
        => _platformAdminProvider = platformAdminProvider;

    public async Task<IReadOnlyCollection<Claim>> GetClaimsAsync(
        Guid userId,
        CancellationToken ct = default)
    {
        // Targeted existence check for this user only (D-031): token issue happens on
        // every sign-in/refresh and must not materialize the full administrator list.
        // The list itself remains available for last-administrator protection.
        var isPlatformAdmin = await _platformAdminProvider.IsPlatformAdministratorAsync(userId, ct);

        return isPlatformAdmin
            ? new[] { new Claim(CoreKitClaimTypes.PlatformAdmin, "true") }
            : Array.Empty<Claim>();
    }
}
