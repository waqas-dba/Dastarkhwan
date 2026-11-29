using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using CoreKit.Access.Extensions;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Outbox;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Outbox;
using CoreKit.Tenant.Persistence;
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

        services.AddAccessPermissions(p =>
        {
            foreach (var permission in TenantPermissionNames.All)
                p.Add(permission.Name, permission.Description);
        });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorityPolicyContributor, PlatformSensitiveAuthorityContributor>());

        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberRemoved>, TenantMemberRemovedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberOwnershipChanged>, TenantMemberOwnershipChangedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantCreated>, TenantCreatedToAccessProvision>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantDeleted>, TenantDeletedToAccessCleanup>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityEventHandler<IdentityUserDeleted>, IdentityUserDeletedToTenantCleanup>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityEventHandler<IdentityUserDeleted>, IdentityUserDeletedToAccessCleanup>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccessTokenClaimsContributor, TenantClaimsContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccessTokenClaimsContributor, PlatformAdminClaimsContributor>());

        services.TryAddScoped<ITenantCurrentUser>(sp =>
        {
            var accessCurrentUser = sp.GetService<IAccessCurrentUser>();
            return accessCurrentUser is not null ? new TenantCurrentUserBridge(accessCurrentUser) : null!;
        });
        services.TryAddScoped<ITenantPermissionChecker>(sp =>
        {
            var permissionChecker = sp.GetService<IPermissionChecker>();
            return permissionChecker is not null ? new TenantPermissionCheckerBridge(permissionChecker) : null!;
        });
        services.TryAddScoped<CoreKit.Tenant.Abstractions.IOwnerUserValidator, IdentityOwnerUserValidator>();
        services.TryAddScoped<IUserDeletionGuard, UserDeletionGuard>();
        services.AddScoped<IPlatformAdministratorProvider, AccessPlatformAdministratorProvider>();

        // Platform-admin membership fallback for the Tenant module.
        services.TryAddEnumerable(
            ServiceDescriptor.Scoped<IPlatformAdminMembershipResolver, AccessPlatformAdminMembershipResolver>());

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
