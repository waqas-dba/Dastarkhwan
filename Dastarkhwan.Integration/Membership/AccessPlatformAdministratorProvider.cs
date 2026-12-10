using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using CoreKit.Identity.Contracts;

namespace Dastarkhwan.Integration.Membership;

public sealed class AccessPlatformAdministratorProvider : IPlatformAdministratorProvider, IPlatformMemberProvider
{
    private readonly IAccessService _access;
    private readonly IPlatformMembershipService _members;
    private readonly IRlsSystemScope? _rls;

    public AccessPlatformAdministratorProvider(
        IAccessService access, IPlatformMembershipService members, IRlsSystemScope? rls = null)
    {
        _access = access;
        _members = members;
        _rls = rls;
    }

    // Platform sign-in is anonymous: no tenant/platform GUC can exist yet, so
    // under FORCE RLS the platform_isolation policy hid the caller's own
    // membership/assignment rows and every platform login (and MFA setup)
    // failed as "invalid credentials" even with the correct password. These
    // pre-scope reads enter the system scope (RLS plan §5), the same fix the
    // onboarding membership paths took. No-op while RLS is disabled.
    public async Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        return await _members.IsMemberAsync(userId, ct);
    }

    public async Task<IReadOnlyList<Guid>> GetPlatformAdministratorUserIdsAsync(CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var scope = AccessScope.ForPlatform(AccessScope.PlatformId);
        return await _access.ListUserIdsWithRoleAsync(scope, "Administrator", null, ct);
    }

    public async Task<bool> IsPlatformAdministratorAsync(Guid userId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var scope = AccessScope.ForPlatform(AccessScope.PlatformId);
        return await _access.UserHasRoleAsync(scope, userId, "Administrator", null, ct);
    }
}
