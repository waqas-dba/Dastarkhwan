using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using CoreKit.Access.Extensions;
using CoreKit.Identity.Constants;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Outbox;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Outbox;
using Dastarkhwan.Integration.Authorization;
using Dastarkhwan.Integration.Identity;
using Dastarkhwan.Integration.Membership;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dastarkhwan.Integration;

public static class IntegrationServiceCollectionExtensions
{
    public static IServiceCollection AddDastarkhwanIntegration(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<IIdentityOutboxTransport>();
        services.AddScoped<IIdentityOutboxTransport, IdentityOutboxTransport>();
        services.Configure<IdentityOutboxOptions>(o => o.RequireConfiguredTransport = true);

        // FIX H3: the tenant outbox now has a real transport, a publisher loop and a retention job.
        services.RemoveAll<ITenantOutboxTransport>();
        services.AddScoped<ITenantOutboxTransport, TenantOutboxTransport>();
        services.AddTenantOutboxPublisher();
        services.AddTenantOutboxRetention();

        services.AddAccessPermissions(p =>
        {
            foreach (var permission in TenantPermissionNames.All)
            {
                var scope = permission.Name is TenantPermissionNames.Create
                    or TenantPermissionNames.ManageStatus or TenantPermissionNames.Delete or TenantPermissionNames.Platform
                    ? AccessPermissionScope.PlatformOnly
                    : permission.Name is TenantPermissionNames.Read or TenantPermissionNames.SettingsRead
                        or TenantPermissionNames.MembersRead or TenantPermissionNames.AuditRead
                        ? AccessPermissionScope.Both
                        : AccessPermissionScope.TenantOnly;
                var platformGrant = scope == AccessPermissionScope.PlatformOnly
                    || permission.Name is TenantPermissionNames.Read or TenantPermissionNames.SettingsRead
                        or TenantPermissionNames.MembersRead or TenantPermissionNames.AuditRead;
                p.Add(permission.Name, permission.Description, scope, platformAdministratorGrant: platformGrant);
            }
            foreach (var permission in IdentityAccessPermissionNames.All)
                p.Add(permission.Name, permission.Description, AccessPermissionScope.PlatformOnly, platformAdministratorGrant: true);

            p.AddRoleTemplate("Owner", "Tenant owner with full tenant management access",
                CoreKit.Access.Constants.AccessPermissionNames.RolesManage,
                CoreKit.Access.Constants.AccessPermissionNames.AuditRead,
                TenantPermissionNames.Read,
                TenantPermissionNames.Update,
                TenantPermissionNames.SettingsRead,
                TenantPermissionNames.SettingsUpdate,
                TenantPermissionNames.MembersRead,
                TenantPermissionNames.MembersManage,
                TenantPermissionNames.AuditRead);
        });

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IScopeMembershipProvider, TenantScopeMembershipProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorityPolicyContributor, PlatformSensitiveAuthorityContributor>());

        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberRemoved>, TenantMemberRemovedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberAdded>, TenantMemberAddedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberOwnershipChanged>, TenantMemberOwnershipChangedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantCreated>, TenantCreatedToAccessProvision>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantStatusChanged>, TenantActivatedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantDeleted>, TenantDeletedToAccessCleanup>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityEventHandler<IdentityUserDeleted>, IdentityUserDeletedToTenantCleanup>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityEventHandler<IdentityUserDeleted>, IdentityUserDeletedToAccessCleanup>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccessTokenClaimsContributor, TenantClaimsContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITokenClaimsContributor, AccessTokenClaimsContributorAdapter>());

        services.TryAddScoped<ITenantCurrentUser>(sp =>
            new TenantCurrentUserBridge(sp.GetRequiredService<IAccessCurrentUser>()));
        services.TryAddScoped<ITenantPermissionChecker>(sp =>
            new TenantPermissionCheckerBridge(sp.GetRequiredService<IPermissionChecker>()));
        services.TryAddScoped<CoreKit.Tenant.Abstractions.IOwnerUserValidator, IdentityOwnerUserValidator>();
        services.TryAddScoped<IAccessUserDirectory, IdentityAccessUserDirectory>();
        services.TryAddScoped<IUserDeletionGuard, UserDeletionGuard>();
        services.AddScoped<IIdentityAdminAuthorizer, PermissionBasedIdentityAdminAuthorizer>();
        services.AddScoped<AccessPlatformAdministratorProvider>();
        services.AddScoped<IPlatformAdministratorProvider>(sp => sp.GetRequiredService<AccessPlatformAdministratorProvider>());
        services.AddScoped<IPlatformMemberProvider>(sp => sp.GetRequiredService<AccessPlatformAdministratorProvider>());

        return services;
    }

    private sealed class TenantCurrentUserBridge : ITenantCurrentUser
    {
        private readonly IAccessCurrentUser _inner;
        public TenantCurrentUserBridge(IAccessCurrentUser inner) => _inner = inner;
        public Guid? UserId => _inner.UserId;
        public bool IsAuthenticated => _inner.IsAuthenticated;
    }

    private sealed class TenantPermissionCheckerBridge : ITenantPermissionChecker
    {
        private readonly IPermissionChecker _inner;
        public TenantPermissionCheckerBridge(IPermissionChecker inner) => _inner = inner;

        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPermissionAsync(permission, ct);

        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasFreshPermissionAsync(permission, ct);

        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPlatformPermissionAsync(permission, ct);
    }
}
