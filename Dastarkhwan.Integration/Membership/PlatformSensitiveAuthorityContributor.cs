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
        yield return TenantPermissionNames.MembersManage;
        yield return TenantPermissionNames.SettingsUpdate;
        // Money-moving and membership-moving operations must never be authorized from the
        // 30-second access cache: a revoked operator loses them immediately (SEC-04). These
        // names are the same literals the subscription endpoints require.
        yield return "platform.subscriptions.manage";
        // BILL-03: commission rate authority is money authority —
        // fresh (uncached) check on every commission write (§10.2).
        yield return "platform.commission.manage";
        yield return "platform.subscriptions.audit";
        yield return "subscription.manage";
        yield return "subscription.payments.submit";
        // Audit A-11: irreversible customer-data erasure must re-check
        // authority fresh, never from the access cache.
        yield return "platform.orders.data_erasure";
    }
}
