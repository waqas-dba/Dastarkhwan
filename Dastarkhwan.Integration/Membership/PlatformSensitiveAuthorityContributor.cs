using CoreKit.Access.Contracts;
using CoreKit.Identity.Constants;
using CoreKit.Tenant.Constants;

namespace Dastarkhwan.Integration.Membership;

public sealed class PlatformSensitiveAuthorityContributor : IAuthorityPolicyContributor
{
    public IEnumerable<string> GetFreshAuthorityPermissions()
    {
        yield return IdentityAccessPermissionNames.UsersCreate;
        yield return IdentityAccessPermissionNames.UsersUpdate;
        yield return IdentityAccessPermissionNames.UsersDelete;
        yield return TenantPermissionNames.Create;
        yield return TenantPermissionNames.Update;
        yield return TenantPermissionNames.ManageStatus;
        yield return TenantPermissionNames.Delete;
        yield return TenantPermissionNames.Platform;
    }
}
