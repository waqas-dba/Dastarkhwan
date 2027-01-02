using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using CoreKit.Access.Extensions;
using CoreKit.Identity.Constants;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Outbox;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Outbox;
using CoreKit.Catalog.Contracts;
using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Payments.Contracts;
using CoreKit.Printing.Contracts;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using Microsoft.Extensions.Configuration;
using Dastarkhwan.Integration.Authorization;
using Dastarkhwan.Integration.Business;
using Dastarkhwan.Integration.Identity;
using Dastarkhwan.Integration.Membership;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Dastarkhwan.Integration.Validation;
using FluentValidation;

namespace Dastarkhwan.Integration;

public static class IntegrationServiceCollectionExtensions
{
    public static IServiceCollection AddDastarkhwanIntegration(this IServiceCollection services, IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Subscription is NOT registered here (D-058, ARCH-1): the module registers
        // first-class from the Web composition root (AddSubscription in
        // ServiceComposition.AddCoreKitModules), the same shape Store always had.
        // Integration contributes only Subscription's permission-checker bridge
        // below, its permission declarations and its endpoint mapping. The
        // configuration parameter is retained for signature compatibility; this
        // composition no longer consumes it.
        // Request-shape validators for Integration's OWN three request DTOs
        // (FluentValidation Stage 4) — onboarding, tenant switching and the
        // table-QR shape. Integration deliberately registers NO validators
        // for other modules' DTOs: its Store/Catalog/Orders references are
        // Contracts-only, and those modules' validators live in (and are
        // registered by) their own implementation projects.
        services.AddValidatorsFromAssemblyContaining<CreateOnboardingBusinessRequestValidator>();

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

            p.Add("subscription.view", "View subscription plans, current status and billing history", AccessPermissionScope.Both, platformAdministratorGrant: true);
            p.Add("subscription.manage", "Request subscription changes and renewals", AccessPermissionScope.TenantOnly);
            p.Add("subscription.payments.submit", "Submit a manual subscription payment", AccessPermissionScope.TenantOnly);
            p.Add("platform.subscriptions.manage", "Manage subscription plans and tenant agreements", AccessPermissionScope.PlatformOnly, platformAdministratorGrant: true);
            // BILL-03 (D-174): commission rate authority, separate from
            // subscriptions management so a support/settlement operator
            // can hold one without the other (SoD, BILL-02 §10.1).
            // platformAdministratorGrant follows every existing platform
            // key — a false grant risks locking the solo owner out of
            // rate configuration entirely; the administrator holding
            // both is the recorded residual risk, carried by audit.
            p.Add("platform.commission.manage", "Manage commission rates charged to businesses", AccessPermissionScope.PlatformOnly, platformAdministratorGrant: true);
            // Orders erasure (B-21(a), D-128): a platform-scope name like the
            // subscriptions one — declared here because it is platform-only,
            // not part of the tenant-facing orders.* set the Web host
            // pre-registers.
            p.Add("platform.orders.data_erasure", "Erase a tenant's customer-identifying order data", AccessPermissionScope.PlatformOnly, platformAdministratorGrant: true);
            p.Add("platform.subscriptions.audit", "View subscription administrative audit history", AccessPermissionScope.PlatformOnly, platformAdministratorGrant: true);
            // Platform support reads (D-127, B-17/B-20): read-only cross-tenant
            // visibility for support and operations. PlatformOnly and granted
            // ONLY through the platform-administrator template — the same
            // declaration shape as the other platform.* permissions.
            p.Add("platform.support.read", "Read tenant, store and order details for platform support (read-only)", AccessPermissionScope.PlatformOnly, platformAdministratorGrant: true);
            // Feature flags (VER-02): platform-only release management
            // (create/edit/kill switch/tenant overrides). Same
            // declaration shape as the other platform.* permissions;
            // tenants hold no flag write path at all.
            p.Add("platform.feature_flags.manage", "Manage feature flags, kill switches and tenant flag overrides", AccessPermissionScope.PlatformOnly, platformAdministratorGrant: true);

            // Store (D-048): declared here like the subscription permissions; the module
            // itself is registered first-class by the Web host (AddStore), NOT from this
            // composition — Integration contributes only these declarations, the
            // permission bridge below and the endpoint mapping.
            p.Add("store.view", "View the tenant's store profile and audit history", AccessPermissionScope.Both, platformAdministratorGrant: true);
            p.Add("store.manage", "Create and manage the tenant's store", AccessPermissionScope.TenantOnly);

            // Catalog (D-076): declared here like the store permissions; the module
            // itself is registered first-class by the Web host (AddCatalog), NOT from
            // this composition — Integration contributes only these declarations, the
            // permission bridge below and the endpoint mapping. Publish and
            // import/export fold under catalog.manage for the MVP (decision 9).
            p.Add("catalog.view", "View the tenant's products, menus and catalog audit history", AccessPermissionScope.Both, platformAdministratorGrant: true);
            p.Add("catalog.manage", "Manage the tenant's products, menus, prices, variants, modifiers, publication and import/export", AccessPermissionScope.TenantOnly);

            // Orders: NO permission declarations here — unlike store/catalog,
            // the orders.* / kitchen.* / payments.confirm names were
            // pre-registered by the Web host's product catalog
            // (AddProductPermissions) ahead of the module, so declaring them
            // again here would duplicate the registration. Integration
            // contributes only the permission bridge below and the endpoint
            // mapping.

            // No role templates are defined here (D-045): the "Owner" template is defined
            // ONCE, by the Web host's product catalog (AddProductPermissions), which grants
            // the tenant-management and subscription permissions declared above alongside
            // the business permissions. This contribution declares permissions only, so
            // the effective Owner template is a single definition, not the merge of two.
        });

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IScopeMembershipProvider, TenantScopeMembershipProvider>());
        // D-153 branch scope: provider + validator over Store/Tenant public readers.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IScopeMembershipProvider, BranchScopeMembershipProvider>());
        services.TryAddScoped<IBranchScopeValidator, BranchScopeValidator>();
        // Business tab unified shop+menu activity composer (owner-only).
        services.TryAddScoped<BusinessActivityService>();
        // D-154 seat limit port for Access assignment core (narrow
        // readers only; optional legs fail closed inside the port).
        services.TryAddScoped<IBranchEmployeeLimitPort, BranchEmployeeLimitPort>();
        // Review M5: activation redemption enforces tenant binding +
        // live membership; removal on any path revokes links.
        services.TryAddScoped<IEmployeeActivationMembershipGuard, EmployeeActivationMembershipGuard>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberRemoved>, TenantMemberRemovedToActivationRevoke>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorityPolicyContributor, PlatformSensitiveAuthorityContributor>());

        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberRemoved>, TenantMemberRemovedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberAdded>, TenantMemberAddedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberOwnershipChanged>, TenantMemberOwnershipChangedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantCreated>, TenantCreatedToAccessProvision>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantStatusChanged>, TenantActivatedToAccessMaintenance>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantDeleted>, TenantDeletedToAccessCleanup>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantDeleted>, TenantDeletedToModulePurge>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityEventHandler<IdentityUserDeleted>, IdentityUserDeletedToTenantCleanup>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityEventHandler<IdentityUserDeleted>, IdentityUserDeletedToAccessCleanup>());
        // Single token-claims contract (D-032): contributors implement Identity's
        // ITokenClaimsContributor directly; the Access-side contract and its adapter are retired.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITokenClaimsContributor, TenantClaimsContributor>());
        // Registered per D-034 (owner decision): the platform-admin claim now reaches issued
        // tokens, so ClaimsAccessScopeContext can resolve platform scope from the claim as it
        // was designed to. The claim only selects the scope — every permission decision still
        // reads database effective access per request.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITokenClaimsContributor, PlatformAdminClaimsContributor>());

        services.TryAddScoped<ITenantCurrentUser>(sp =>
            new TenantCurrentUserBridge(sp.GetRequiredService<IAccessCurrentUser>()));
        services.TryAddScoped<ITenantPermissionChecker>(sp =>
            new TenantPermissionCheckerBridge(
                sp.GetRequiredService<IPermissionChecker>(),
                sp.GetService<IBranchAccessGuard>(),
                sp.GetService<IAccessScopeContext>()));
        services.TryAddScoped<ISubscriptionPermissionChecker>(sp =>
            new SubscriptionPermissionCheckerBridge(sp.GetRequiredService<IPermissionChecker>()));
        services.TryAddScoped<IStorePermissionChecker>(sp =>
            new StorePermissionCheckerBridge(sp.GetRequiredService<IPermissionChecker>()));
        services.TryAddScoped<IStoreTenantStatusChecker>(sp =>
            new StoreTenantStatusCheckerBridge(sp.GetService<ITenantInfoProvider>()));
        services.TryAddScoped<ICatalogPermissionChecker>(sp =>
            new CatalogPermissionCheckerBridge(sp.GetRequiredService<IPermissionChecker>()));
        services.TryAddScoped<ICatalogTenantStatusChecker>(sp =>
            new CatalogTenantStatusCheckerBridge(sp.GetService<ITenantInfoProvider>()));
        services.TryAddScoped<IOrdersPermissionChecker>(sp =>
            new OrdersPermissionCheckerBridge(sp.GetRequiredService<IPermissionChecker>()));
        services.TryAddScoped<IOrdersTenantStatusChecker>(sp =>
            new OrdersTenantStatusCheckerBridge(sp.GetService<ITenantInfoProvider>()));
        services.TryAddScoped<IOrdersStaffMembershipChecker>(sp =>
            new OrdersStaffMembershipCheckerBridge(
                sp.GetRequiredService<ITenantMembershipReader>(),
                sp.GetService<IAccessService>()));
        // Delivery module ports (extraction): permission/tenant-status
        // bridges in the same shape as Store/Orders, plus the branch,
        // order, membership and entitlement adapters over the owning
        // modules' contracts. Delivery references none of them.
        services.TryAddScoped<IDeliveryPermissionChecker>(sp =>
            new DeliveryPermissionCheckerBridge(sp.GetRequiredService<IPermissionChecker>()));
        services.TryAddScoped<IDeliveryTenantStatusChecker>(sp =>
            new DeliveryTenantStatusCheckerBridge(sp.GetService<ITenantInfoProvider>()));
        services.TryAddScoped<IDeliveryMembershipPort>(sp =>
            new DeliveryMembershipBridge(
                sp.GetRequiredService<ITenantMembershipReader>(),
                sp.GetService<IAccessService>()));
        services.TryAddScoped<IDeliveryBranchPort>(sp =>
            new DeliveryBranchBridge(sp.GetRequiredService<IStoreBranchFactsReader>()));
        services.TryAddScoped<IDeliveryOrderPort>(sp =>
            new DeliveryOrderBridge(sp.GetRequiredService<IOrderDeliveryFactsReader>()));
        services.TryAddScoped<IDeliveryEntitlementPort>(sp =>
            new DeliveryEntitlementBridge(sp.GetService<ISubscriptionEntitlementReader>()));
        // D-149 Payments ports + Orders' COD lifecycle view + B-10 usage.
        services.TryAddScoped<IPaymentsPermissionChecker>(sp =>
            new PaymentsPermissionCheckerBridge(sp.GetRequiredService<IPermissionChecker>()));
        services.TryAddScoped<IPaymentsTenantStatusChecker>(sp =>
            new PaymentsTenantStatusCheckerBridge(sp.GetService<ITenantInfoProvider>()));
        services.TryAddScoped<IPaymentsOrderPort>(sp =>
            new PaymentsOrderBridge(sp.GetRequiredService<IOrderPaymentFactsReader>()));
        services.TryAddScoped<IOrderCodLifecyclePort>(sp =>
            new OrderCodLifecycleBridge(sp.GetService<IPaymentsService>()));
        // M-1: Delivery's Delivered gate reads COD state from Payments.
        services.TryAddScoped<IDeliveryCodPort>(sp =>
            new DeliveryCodBridge(sp.GetService<IPaymentsService>()));
        // MVP-15: Delivery/Payments inbox raises bridge onto Orders' raiser.
        services.TryAddScoped<IDeliveryNotificationPort>(sp =>
            new DeliveryNotificationBridge(sp.GetService<IOrderNotificationRaiser>()));
        services.TryAddScoped<IPaymentsNotificationPort>(sp =>
            new PaymentsNotificationBridge(sp.GetService<IOrderNotificationRaiser>()));
        // D-173 Printing module ports: permission/tenant-status bridges
        // in the same shape as Delivery, the branch-facts + receipt-
        // identity adapter over Store's contracts, and the order
        // snapshot adapter over Orders' trusted print reader. Printing
        // references neither module's contracts.
        services.TryAddScoped<IPrintingPermissionChecker>(sp =>
            new PrintingPermissionCheckerBridge(sp.GetRequiredService<IPermissionChecker>()));
        services.TryAddScoped<IPrintingTenantStatusChecker>(sp =>
            new PrintingTenantStatusCheckerBridge(sp.GetService<ITenantInfoProvider>()));
        services.TryAddScoped<IPrintingBranchPort>(sp =>
            new PrintingBranchBridge(
                sp.GetRequiredService<IStoreBranchFactsReader>(),
                sp.GetService<IBranchResolver>()));
        services.TryAddScoped<IPrintingOrderPort>(sp =>
            new PrintingOrderBridge(sp.GetRequiredService<IOrderPrintSnapshotReader>()));
        // VER-02 FeatureFlags permission bridge (platform scope only).
        services.TryAddScoped<IFeatureFlagPermissionChecker>(sp =>
            new FeatureFlagPermissionCheckerBridge(sp.GetRequiredService<IPermissionChecker>()));
        // Notifications ports: inbox scan seam over Orders/Subscription
        // trusted readers + Store branch names, tenant-open check, and
        // lifecycle revocation (member removed / user deleted or
        // deactivated). Notifications references none of those
        // modules' contracts.
        services.TryAddScoped<IPushSourceReader>(sp =>
            new NotificationsPushSourceBridge(
                sp.GetService<IOrderNotificationScanReader>(),
                sp.GetService<ITenantAlertScanReader>(),
                sp.GetService<IStoreBranchFactsReader>()));
        services.TryAddScoped<INotificationsTenantStatusChecker>(sp =>
            new NotificationsTenantStatusBridge(sp.GetService<ITenantInfoProvider>()));
        // Plan/billing Phase 4: payment-submitted raise (existing
        // ManualPaymentSubmitted kind, born-dark delivery).
        services.TryAddScoped<IPlatformPaymentSubmittedNotifier>(sp =>
            new PaymentSubmittedNotificationBridge(
                sp.GetService<INotificationEventRaiser>()));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantIntegrationEventHandler<TenantMemberRemoved>, TenantMemberRemovedToNotificationsRevoke>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityEventHandler<IdentityUserDeleted>, IdentityUserGoneToNotificationsRevoke>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityEventHandler<IdentityUserDeactivated>, IdentityUserGoneToNotificationsRevoke>());
        // BILL-03: commission scope-existence port over Tenant's lookup
        // + Store's branch-scope reader (bool only; missing legs fail
        // closed as 503 inside CommissionRateService).
        services.TryAddScoped<ICommissionScopeDirectory>(sp =>
            new CommissionScopeDirectory(
                sp.GetService<ITenantIdLookup>(),
                sp.GetService<IStoreBranchScopeReader>(),
                sp.GetService<IStoreBranchFactsReader>()));
        // BILL-11 branch directory (id + name only) over the
        // same Store readers, for either-key branch-rate work.
        services.TryAddScoped<ICommissionBranchDirectory>(sp =>
            new CommissionScopeDirectory(
                sp.GetService<ITenantIdLookup>(),
                sp.GetService<IStoreBranchScopeReader>(),
                sp.GetService<IStoreBranchFactsReader>()));
        // BILL-04: commission order-facts port (Subscription ->
        // Orders reader) + completion notifier (Orders ->
        // Subscription accrual processor), both entering RLS system
        // scope for the cross-tenant read / accrual write. Missing
        // legs fail closed inside the bridges/services.
        services.TryAddScoped<ICommissionOrderFactsPort>(sp =>
            new CommissionOrderFactsBridge(
                sp.GetService<IOrderCommissionFactsReader>(),
                sp.GetService<IRlsSystemScope>(),
                sp.GetService<IOrderCommissionRefundReader>()));
        // BILL-05: refund-facts port over the same bridge class +
        // refund notifier (Orders -> Subscription reversal leg).
        services.TryAddScoped<ICommissionRefundFactsPort>(sp =>
            new CommissionOrderFactsBridge(
                sp.GetService<IOrderCommissionFactsReader>(),
                sp.GetService<IRlsSystemScope>(),
                sp.GetService<IOrderCommissionRefundReader>()));
        services.TryAddScoped<IOrderCompletionNotifier>(sp =>
            new OrderCompletionNotifierBridge(
                sp.GetService<ICommissionAccrualProcessor>(),
                sp.GetService<IRlsSystemScope>()));
        services.TryAddScoped<IOrderRefundNotifier>(sp =>
            new OrderRefundNotifierBridge(
                sp.GetService<ICommissionAccrualProcessor>(),
                sp.GetService<IRlsSystemScope>()));
        services.TryAddScoped<ISubscriptionUsagePort>(sp =>
            new SubscriptionUsageBridge(sp.GetService<IStoreUsageReader>(),
                sp.GetService<ICatalogUsageReader>(),
                sp.GetService<IBranchResolver>(),
                sp.GetService<IAccessService>(),
                sp.GetService<ITenantMembershipReader>(),
                sp.GetService<ITenantInfoProvider>()));
        // H-2: Identity's revocation read/write enters RLS system scope
        // through this adapter (Identity cannot reference Access.Contracts).
        services.TryAddSingleton<IIdentitySystemScope>(sp =>
            new IdentitySystemScopeBridge(sp.GetService<IRlsSystemScope>()));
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
        private readonly IBranchAccessGuard? _branchGuard;
        private readonly IAccessScopeContext? _scopeContext;
        public TenantPermissionCheckerBridge(
            IPermissionChecker inner, IBranchAccessGuard? branchGuard = null,
            IAccessScopeContext? scopeContext = null)
        {
            _inner = inner;
            _branchGuard = branchGuard;
            _scopeContext = scopeContext;
        }

        // D-153: tenant surfaces are tenant-scope only — a branch grant
        // (tenants.members.read is branch-allowable for the branch staff
        // list) must never unlock the tenant member list. Platform-scope
        // callers keep the platform check.
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => _branchGuard is not null
               && _scopeContext?.Current is { Type: AccessScope.TenantType }
                ? _branchGuard.HasTenantPermissionAsync(permission, fresh: false, ct)
                : _inner.HasPermissionAsync(permission, ct);

        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => _branchGuard is not null
               && _scopeContext?.Current is { Type: AccessScope.TenantType }
                ? _branchGuard.HasTenantPermissionAsync(permission, fresh: true, ct)
                : _inner.HasFreshPermissionAsync(permission, ct);

        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPlatformPermissionAsync(permission, ct);
    }

    // Same bridge shape as TenantPermissionCheckerBridge: Access's IPermissionChecker is the
    // one authority; this adapter only gives the Subscription module its own port (D-030).
    private sealed class SubscriptionPermissionCheckerBridge : ISubscriptionPermissionChecker
    {
        private readonly IPermissionChecker _inner;
        public SubscriptionPermissionCheckerBridge(IPermissionChecker inner) => _inner = inner;

        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPermissionAsync(permission, ct);

        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasFreshPermissionAsync(permission, ct);

        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPlatformPermissionAsync(permission, ct);
    }

    // Tenant is the authority for tenant status; this adapter only gives the Store
    // module its own port for the T-3 suspended-tenant rule (STR-SEC-009, ST-03).
    // Fail closed: no provider wired, an unknown tenant, or a non-Active status all
    // answer "not active" — the Store service treats that as store.tenant_suspended.
    private sealed class StoreTenantStatusCheckerBridge : IStoreTenantStatusChecker
    {
        private readonly ITenantInfoProvider? _tenants;
        public StoreTenantStatusCheckerBridge(ITenantInfoProvider? tenants) => _tenants = tenants;

        public async Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
            => _tenants is not null
               && (await _tenants.GetByIdAsync(tenantId, ct))?.Status == TenantStatus.Active;
    }

    // Same bridge shape as SubscriptionPermissionCheckerBridge: Access's IPermissionChecker
    // is the one authority; this adapter only gives the Store module its own port (D-048).
    private sealed class StorePermissionCheckerBridge : IStorePermissionChecker
    {
        private readonly IPermissionChecker _inner;
        public StorePermissionCheckerBridge(IPermissionChecker inner) => _inner = inner;

        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPermissionAsync(permission, ct);

        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasFreshPermissionAsync(permission, ct);

        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPlatformPermissionAsync(permission, ct);
    }

    // Tenant is the authority for tenant status; this adapter only gives the Catalog
    // module its own port for the T-3 suspended-tenant rule (D-076). Fail closed,
    // exactly like the Store bridge: no provider wired, an unknown tenant, or a
    // non-Active status all answer "not active" — the Catalog service treats that
    // as catalog.tenant_suspended.
    private sealed class CatalogTenantStatusCheckerBridge : ICatalogTenantStatusChecker
    {
        private readonly ITenantInfoProvider? _tenants;
        public CatalogTenantStatusCheckerBridge(ITenantInfoProvider? tenants) => _tenants = tenants;

        public async Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
            => _tenants is not null
               && (await _tenants.GetByIdAsync(tenantId, ct))?.Status == TenantStatus.Active;
    }

    // Tenant is the authority for tenant status; this adapter only gives the
    // Orders module its own port for the T-3 suspended-tenant rule. Fail
    // closed, exactly like the Store/Catalog bridges: no provider wired, an
    // unknown tenant, or a non-Active status all answer "not active" — the
    // Orders service treats that as orders.tenant_suspended.
    private sealed class OrdersTenantStatusCheckerBridge : IOrdersTenantStatusChecker
    {
        private readonly ITenantInfoProvider? _tenants;
        public OrdersTenantStatusCheckerBridge(ITenantInfoProvider? tenants) => _tenants = tenants;

        public async Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
            => _tenants is not null
               && (await _tenants.GetByIdAsync(tenantId, ct))?.Status == TenantStatus.Active;
    }

    // Same bridge shape as StorePermissionCheckerBridge: Access's IPermissionChecker
    // is the one authority; this adapter only gives the Orders module its own
    // port.
    private sealed class OrdersPermissionCheckerBridge : IOrdersPermissionChecker
    {
        private readonly IPermissionChecker _inner;
        public OrdersPermissionCheckerBridge(IPermissionChecker inner) => _inner = inner;

        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPermissionAsync(permission, ct);

        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasFreshPermissionAsync(permission, ct);

        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPlatformPermissionAsync(permission, ct);
    }

    // Tenant is the authority for membership; this adapter only gives the
    // Orders module its own port for rider assignment (D-120, F4), mirroring
    // TenantScopeMembershipProvider exactly: the FRESH (cache-bypassing)
    // read decides, a non-member answers false, and any failure to answer
    // fails closed to false — a rider is never assigned on an unverified
    // membership.
    private sealed class OrdersStaffMembershipCheckerBridge : IOrdersStaffMembershipChecker
    {
        private readonly ITenantMembershipReader _reader;
        private readonly IAccessService? _access;
        public OrdersStaffMembershipCheckerBridge(ITenantMembershipReader reader, IAccessService? access = null)
        {
            _reader = reader;
            _access = access;
        }

        public async Task<bool> IsTenantMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        {
            try { return await _reader.FindFreshAsync(tenantId, userId, ct) is not null; }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }

        // Q-06 (L5-09): waiter assignment is branch-true. Tenant staff
        // who serve every branch (owner, or any tenant-scope role)
        // pass; branch-only staff pass only for a branch they hold an
        // assignment in (Access GetBranchAccessAsync, fresh). No
        // Access composed = partial composition, tenant leg only.
        public async Task<bool> IsBranchStaffAsync(Guid tenantId, Guid branchId, Guid userId, CancellationToken ct = default)
        {
            if (!await IsTenantMemberAsync(tenantId, userId, ct)) return false;
            if (_access is null) return true;
            try
            {
                var tenantAccess = await _access.GetFreshAccessAsync(
                    userId, AccessScope.ForTenant(tenantId), ct);
                if (tenantAccess.IsOwner || tenantAccess.Roles.Count > 0) return true;
                var branches = await _access.GetBranchAccessAsync(userId, ct);
                return branches.Any(b => b.BranchId == branchId);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }
    }

    // Same bridge shape as StorePermissionCheckerBridge: Access's IPermissionChecker
    // is the one authority; this adapter only gives the Catalog module its own
    // port (D-076).
    private sealed class CatalogPermissionCheckerBridge : ICatalogPermissionChecker
    {
        private readonly IPermissionChecker _inner;
        public CatalogPermissionCheckerBridge(IPermissionChecker inner) => _inner = inner;

        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPermissionAsync(permission, ct);

        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasFreshPermissionAsync(permission, ct);

        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPlatformPermissionAsync(permission, ct);
    }

    private sealed class DeliveryPermissionCheckerBridge : IDeliveryPermissionChecker
    {
        private readonly IPermissionChecker _inner;
        public DeliveryPermissionCheckerBridge(IPermissionChecker inner) => _inner = inner;
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPermissionAsync(permission, ct);
        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasFreshPermissionAsync(permission, ct);
    }

    private sealed class DeliveryTenantStatusCheckerBridge : IDeliveryTenantStatusChecker
    {
        private readonly ITenantInfoProvider? _tenants;
        public DeliveryTenantStatusCheckerBridge(ITenantInfoProvider? tenants) => _tenants = tenants;
        public async Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
            => _tenants is not null
               && (await _tenants.GetByIdAsync(tenantId, ct))?.Status == TenantStatus.Active;
    }

    // Oracle-free membership, mirroring the Orders rider bridge exactly.
    private sealed class DeliveryMembershipBridge : IDeliveryMembershipPort
    {
        private readonly ITenantMembershipReader _reader;
        private readonly IAccessService? _access;
        public DeliveryMembershipBridge(ITenantMembershipReader reader, IAccessService? access = null)
        {
            _reader = reader;
            _access = access;
        }
        public async Task<bool> IsTenantMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        {
            try { return await _reader.FindFreshAsync(tenantId, userId, ct) is not null; }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }

        // MVP-10: tenant-wide orders.view, or a branch assignment at this
        // branch carrying orders.view. Fail closed on any doubt.
        public async Task<bool> IsEligibleRiderAsync(
            Guid tenantId, Guid branchId, Guid userId, CancellationToken ct = default)
        {
            try
            {
                if (!await IsTenantMemberAsync(tenantId, userId, ct)) return false;
                if (_access is null) return false;
                if (await _access.HasPermissionAsync(
                        userId, new AccessScope(AccessScope.TenantType, tenantId),
                        "orders.view", ct))
                    return true;
                var branches = await _access.GetBranchAccessAsync(userId, ct);
                return branches.Any(b => b.BranchId == branchId
                    && b.Permissions.Contains("orders.view"));
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }
    }

    private sealed class DeliveryBranchBridge : IDeliveryBranchPort
    {
        private readonly IStoreBranchFactsReader _reader;
        public DeliveryBranchBridge(IStoreBranchFactsReader reader) => _reader = reader;
        public async Task<DeliveryBranchFactsDto?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        {
            var facts = await _reader.GetBranchFactsAsync(tenantId, branchId, ct);
            return facts is null ? null : new DeliveryBranchFactsDto(
                facts.BranchId, facts.Name, facts.Latitude, facts.Longitude,
                facts.IsStoreClosed, facts.IsBranchClosed,
                facts.IsBranchActive, facts.HasOtherChannel, facts.CashOnDeliveryEnabled, facts.DeliveryPaused);
        }
        public async Task<IReadOnlyList<DeliveryBranchFactsDto>> GetBranchesAsync(
            Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct = default)
            => (await _reader.GetBranchFactsAsync(tenantId, branchIds, ct))
                .Select(facts => new DeliveryBranchFactsDto(
                    facts.BranchId, facts.Name, facts.Latitude, facts.Longitude,
                    facts.IsStoreClosed, facts.IsBranchClosed,
                    facts.IsBranchActive, facts.HasOtherChannel, facts.CashOnDeliveryEnabled, facts.DeliveryPaused)).ToArray();
    }

    private sealed class DeliveryNotificationBridge : IDeliveryNotificationPort
    {
        private readonly IOrderNotificationRaiser? _raiser;
        public DeliveryNotificationBridge(IOrderNotificationRaiser? raiser) => _raiser = raiser;
        public Task RiderAssignedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
            => _raiser?.RaiseOrderNotificationAsync(tenantId, orderId,
                OrderNotificationKind.RiderAssigned, ct) ?? Task.CompletedTask;
    }

    private sealed class PaymentsNotificationBridge : IPaymentsNotificationPort
    {
        private readonly IOrderNotificationRaiser? _raiser;
        public PaymentsNotificationBridge(IOrderNotificationRaiser? raiser) => _raiser = raiser;
        public Task CodFailedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default,
            DateTime? episodeStartedAtUtc = null)
            => _raiser?.RaiseOrderNotificationAsync(tenantId, orderId,
                OrderNotificationKind.CodFailed, ct, episodeStartedAtUtc) ?? Task.CompletedTask;
    }

    private sealed class DeliveryOrderBridge : IDeliveryOrderPort
    {
        private readonly IOrderDeliveryFactsReader _reader;
        public DeliveryOrderBridge(IOrderDeliveryFactsReader reader) => _reader = reader;

        private static DeliveryOrderFactsDto Map(OrderDeliveryFactsDto o) => new(
            o.OrderId, o.TenantId, o.BranchId, o.OrderNumber,
            o.OrderType.ToString(), o.OrderStatus.ToString(),
            o.OrderStatus is OrderStatus.Completed or OrderStatus.Rejected or OrderStatus.Cancelled,
            o.CustomerName, o.CustomerPhone, o.DeliveryAddress, o.DeliveryInstructions,
            o.DeliveryLatitude, o.DeliveryLongitude, o.Total, o.Currency,
            o.DeliveryCharge, o.CreatedAtUtc, o.DeliveryZoneName);

        public async Task<DeliveryOrderFactsDto?> GetOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        {
            var facts = await _reader.GetOrderFactsAsync(tenantId, orderId, ct);
            return facts is null ? null : Map(facts);
        }

        public async Task<DeliveryBoardFactsDto> ListDeliveryOrdersAsync(
            Guid tenantId, Guid? branchId, CancellationToken ct = default)
        {
            var facts = await _reader.ListDeliveryOrderFactsAsync(tenantId, branchId, ct);
            return new DeliveryBoardFactsDto(
                facts.Items.Select(Map).ToArray(), facts.TotalActive, facts.Truncated);
        }
    }

    // Fail-closed boolean entitlement: only a configured Boolean true
    // grants; absent/mis-typed/throwing denies (the Store gate's rule).
    private sealed class DeliveryEntitlementBridge : IDeliveryEntitlementPort
    {
        private readonly ISubscriptionEntitlementReader? _reader;
        public DeliveryEntitlementBridge(ISubscriptionEntitlementReader? reader) => _reader = reader;
        public async Task<bool> HasDeliveryEntitlementAsync(Guid tenantId, CancellationToken ct = default)
        {
            if (_reader is null) return false;
            try
            {
                var dto = await _reader.GetEntitlementAsync(tenantId, DeliveryFeatureKeys.Delivery, ct);
                return dto is { Configured: true, Type: EntitlementType.Boolean, BooleanValue: true };
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }

        // delivery.max_zones_per_branch: Configured/Unlimited/Value read
        // explicitly (never the numeric-limit convenience). Absent,
        // mis-typed or unavailable = not configured (no new zones; saved
        // zones keep working in Delivery's eligibility).
        public async Task<DeliveryZoneLimitDto> GetZoneLimitAsync(Guid tenantId, CancellationToken ct = default)
        {
            if (_reader is null) return DeliveryZoneLimitDto.NotConfigured;
            try
            {
                var dto = await _reader.GetEntitlementAsync(
                    tenantId, DeliveryFeatureKeys.MaxZonesPerBranch, ct);
                if (dto is not { Configured: true, Type: EntitlementType.Numeric })
                    return DeliveryZoneLimitDto.NotConfigured;
                if (dto.Unlimited) return new DeliveryZoneLimitDto(true, true, 0);
                if (dto.NumericValue is not { } value)
                    return DeliveryZoneLimitDto.NotConfigured;
                var floored = Math.Floor(value);
                return new DeliveryZoneLimitDto(true, false,
                    floored <= 0 ? 0 : floored >= int.MaxValue ? int.MaxValue : (int)floored);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return DeliveryZoneLimitDto.NotConfigured;
            }
        }
    }

    private sealed class PaymentsPermissionCheckerBridge : IPaymentsPermissionChecker
    {
        private readonly IPermissionChecker _inner;
        public PaymentsPermissionCheckerBridge(IPermissionChecker inner) => _inner = inner;
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPermissionAsync(permission, ct);
        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasFreshPermissionAsync(permission, ct);
    }

    private sealed class PaymentsTenantStatusCheckerBridge : IPaymentsTenantStatusChecker
    {
        private readonly ITenantInfoProvider? _tenants;
        public PaymentsTenantStatusCheckerBridge(ITenantInfoProvider? tenants) => _tenants = tenants;
        public async Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
            => _tenants is not null
               && (await _tenants.GetByIdAsync(tenantId, ct))?.Status == TenantStatus.Active;
    }

    private sealed class PaymentsOrderBridge : IPaymentsOrderPort
    {
        private readonly IOrderPaymentFactsReader _reader;
        public PaymentsOrderBridge(IOrderPaymentFactsReader reader) => _reader = reader;

        public async Task<PaymentsOrderFactsDto?> GetOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        {
            var o = await _reader.GetPaymentFactsAsync(tenantId, orderId, ct);
            return o is null ? null : new PaymentsOrderFactsDto(
                o.OrderId, o.TenantId, o.BranchId, o.OrderNumber,
                o.OrderType.ToString(), o.OrderStatus.ToString(), o.PaymentStatus.ToString(),
                o.Total, o.AmountPaid, o.AmountRefunded, o.Currency,
                o.PaymentIntent?.ToString());
        }

        public async Task<PaymentsOrderCollectionResult> RecordCollectionAsync(
            Guid tenantId, Guid orderId, Guid actorUserId, decimal amount,
            string idempotencyKey, string? reference, CancellationToken ct = default)
        {
            var r = await _reader.RecordCodCollectionAsync(
                tenantId, orderId, actorUserId, amount, idempotencyKey, reference, ct);
            return new PaymentsOrderCollectionResult(
                r.IsSuccess, r.Code, r.Message, r.HttpStatus, r.OutstandingAfter);
        }
    }

    private sealed class OrderCodLifecycleBridge : IOrderCodLifecyclePort
    {
        private readonly IPaymentsService? _payments;
        public OrderCodLifecycleBridge(IPaymentsService? payments) => _payments = payments;

        public Task EnsureCodAsync(Guid tenantId, Guid orderId, Guid branchId,
            decimal expectedAmount, string currency, CancellationToken ct = default)
            => _payments is null
                ? Task.CompletedTask
                : _payments.EnsureCodForOrderAsync(tenantId, orderId, branchId, expectedAmount, currency, ct);

        public Task OnOrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
            => _payments is null
                ? Task.CompletedTask
                : _payments.OnOrderCancelledAsync(tenantId, orderId, ct);

        public Task OnOrderRefundedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
            => _payments is null
                ? Task.CompletedTask
                : _payments.OnOrderRefundedAsync(tenantId, orderId, ct);

        public Task<bool> IsCollectedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
            => _payments is null
                ? Task.FromResult(false)
                : _payments.IsCollectedAsync(tenantId, orderId, ct);
    }

    private sealed class IdentitySystemScopeBridge : IIdentitySystemScope
    {
        private readonly IRlsSystemScope? _rls;
        public IdentitySystemScopeBridge(IRlsSystemScope? rls) => _rls = rls;

        private sealed class Noop : IDisposable { public void Dispose() { } }

        public IDisposable EnterSystem() => _rls?.EnterSystem() ?? new Noop();
    }

    private sealed class DeliveryCodBridge : IDeliveryCodPort
    {
        private readonly IPaymentsService? _payments;
        public DeliveryCodBridge(IPaymentsService? payments) => _payments = payments;

        // Q-14 (L6-08): Payments unwired answers NOT collected — the
        // same fail-closed answer OrderCodLifecycleBridge gives the
        // Orders completion gate, so Delivered and Complete apply the
        // same COD gate in every composition (previously Delivered
        // passed while Complete could never pass in a Payments-less
        // composition). The full composition wires Payments; a partial
        // composition must compose it to settle COD orders.
        public Task<bool> IsCodCollectedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
            => _payments is null
                ? Task.FromResult(false)
                : _payments.IsCollectedAsync(tenantId, orderId, ct);
    }

    // B-10: Subscription's downgrade guard reads Store usage through this
    // bridge; Subscription never references Store contracts.
    private sealed class SubscriptionUsageBridge : ISubscriptionUsagePort
    {
        private readonly IStoreUsageReader? _reader;
        private readonly ICatalogUsageReader? _catalog;
        private readonly IBranchResolver? _branches;
        private readonly IAccessService? _access;
        private readonly ITenantMembershipReader? _members;
        private readonly ITenantInfoProvider? _tenants;
        public SubscriptionUsageBridge(IStoreUsageReader? reader, ICatalogUsageReader? catalog = null,
            IBranchResolver? branches = null, IAccessService? access = null,
            ITenantMembershipReader? members = null, ITenantInfoProvider? tenants = null)
        {
            _reader = reader;
            _catalog = catalog;
            _branches = branches;
            _access = access;
            _members = members;
            _tenants = tenants;
        }

        // ENT employee-downgrade wiring: max staff seats on any one
        // branch, counted exactly as the D-154 employee-usage endpoint
        // counts (distinct current-generation member holders per branch
        // scope; pending counts, suspended/removed do not). -1 =
        // unknown (a leg unwired) and the downgrade guard fails closed
        // on an employee-limit reduction, as before this wiring.
        // P2-3: a tenant that is not Active (suspended/pending/archived)
        // or cannot be resolved also answers -1, never 0 — the fresh
        // membership read returns nobody for a suspended tenant, so
        // counting would report "no staff" and let an employee-limit
        // reduction through against seats that still exist.
        private async Task<int> MaxEmployeesOnBranchAsync(Guid tenantId, CancellationToken ct)
        {
            if (_branches is null || _access is null || _members is null || _tenants is null)
                return -1;
            if ((await _tenants.GetByIdAsync(tenantId, ct))?.Status != TenantStatus.Active)
                return -1;
            var max = 0;
            foreach (var branch in (await _branches.ListBranchesAsync(tenantId, ct))
                .Where(b => b.Status != StoreBranchStatus.Closed))
            {
                var rows = await _access.ListScopeAssignmentsAsync(
                    AccessScope.ForBranch(branch.BranchId), ct);
                var used = 0;
                foreach (var userRows in rows.GroupBy(r => r.UserId))
                {
                    var member = await _members.FindFreshAsync(tenantId, userRows.Key, ct);
                    if (member is not null
                        && userRows.Any(r => r.MembershipGeneration == member.MembershipGeneration))
                        used++;
                }
                max = Math.Max(max, used);
            }
            return max;
        }

        public async Task<SubscriptionUsageDto?> GetUsageAsync(Guid tenantId, CancellationToken ct = default)
        {
            if (_reader is null) return null;
            var u = await _reader.GetUsageAsync(tenantId, ct);
            if (u is null) return null;
            // Q-02 (L1-11): published-menu usage is Catalog's fact. An
            // unwired catalog reader answers "in use" (fail closed for
            // a digital_menu reduction — the guard's posture), never a
            // silent false that strands a live menu at renewal.
            var hasPublishedMenu = _catalog is null
                || await _catalog.HasPublishedMenuAsync(tenantId, ct);
            return new SubscriptionUsageDto(
                u.ActiveBranches, u.UsesDineIn, u.UsesTakeaway,
                u.UsesWhatsApp, u.UsesDelivery, u.UsesCustomDomain,
                HasPublishedMenu: hasPublishedMenu,
                HasPublishedTheme: u.HasPublishedTheme,
                MaxEmployeesOnBranch: await MaxEmployeesOnBranchAsync(tenantId, ct),
                MaxZonesOnBranch: u.MaxZonesOnBranch,
                UsesDigitalMenu: u.UsesDigitalMenu,
                UsesStorefrontCustomization: u.UsesStorefrontCustomization);
        }
    }

    private sealed class FeatureFlagPermissionCheckerBridge : IFeatureFlagPermissionChecker
    {
        private readonly IPermissionChecker _inner;
        public FeatureFlagPermissionCheckerBridge(IPermissionChecker inner) => _inner = inner;
        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPlatformPermissionAsync(permission, ct);
    }

    private sealed class PrintingPermissionCheckerBridge : IPrintingPermissionChecker
    {
        private readonly IPermissionChecker _inner;
        public PrintingPermissionCheckerBridge(IPermissionChecker inner) => _inner = inner;
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasPermissionAsync(permission, ct);
        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => _inner.HasFreshPermissionAsync(permission, ct);
    }

    private sealed class PrintingTenantStatusCheckerBridge : IPrintingTenantStatusChecker
    {
        private readonly ITenantInfoProvider? _tenants;
        public PrintingTenantStatusCheckerBridge(ITenantInfoProvider? tenants) => _tenants = tenants;
        public async Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
            => _tenants is not null
               && (await _tenants.GetByIdAsync(tenantId, ct))?.Status == TenantStatus.Active;
    }

    // Branch facts over Store's DbContext-only facts reader (the
    // DeliveryBranchBridge precedent — never a DI cycle), display
    // identity over IBranchResolver.GetBranchReceiptIdentityAsync
    // (the D-172 staff-receipt seam, kept for the Orders bill page
    // and now also composed into Printing's documents here).
    private sealed class PrintingBranchBridge : IPrintingBranchPort
    {
        private readonly IStoreBranchFactsReader _reader;
        private readonly IBranchResolver? _resolver;
        public PrintingBranchBridge(IStoreBranchFactsReader reader, IBranchResolver? resolver = null)
        {
            _reader = reader;
            _resolver = resolver;
        }
        public async Task<PrintingBranchFactsDto?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        {
            var facts = await _reader.GetBranchFactsAsync(tenantId, branchId, ct);
            return facts is null ? null : new PrintingBranchFactsDto(
                facts.BranchId, facts.Name, facts.IsStoreClosed, facts.IsBranchClosed);
        }
        public async Task<PrintingBranchIdentityDto?> GetBranchIdentityAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        {
            if (_resolver is null) return null;
            var identity = await _resolver.GetBranchReceiptIdentityAsync(tenantId, branchId, ct);
            return identity is null ? null : new PrintingBranchIdentityDto(
                identity.StoreLogoUrl, identity.StorePhone, identity.BranchPhone,
                identity.BranchAddress, identity.BranchTimezone);
        }
    }

    // Order snapshot over Orders' trusted print reader. Enums travel
    // as stored names; line/modifier internal ids are stripped here
    // so no document can carry them.
    private sealed class PrintingOrderBridge : IPrintingOrderPort
    {
        private readonly IOrderPrintSnapshotReader _reader;
        public PrintingOrderBridge(IOrderPrintSnapshotReader reader) => _reader = reader;
        public async Task<PrintingOrderSnapshotDto?> GetOrderSnapshotAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        {
            var o = await _reader.GetPrintSnapshotAsync(tenantId, orderId, ct);
            return o is null ? null : new PrintingOrderSnapshotDto(
                o.OrderId, o.TenantId, o.BranchId, o.OrderNumber,
                o.StoreName, o.BranchName,
                o.OrderType.ToString(), o.OrderStatus.ToString(), o.PaymentStatus.ToString(),
                o.PaymentIntent?.ToString(), o.TableName, o.SectionName,
                o.CustomerName, o.CustomerPhone, o.DeliveryAddress,
                o.DeliveryInstructions, o.Notes,
                o.Items.Select(i => new PrintingOrderItemDto(
                    i.ProductName, i.VariantName, i.Quantity, i.UnitPrice, i.LineTotal,
                    i.Notes, i.PrepNotes,
                    i.Modifiers.Select(m => new ReceiptPrintModifierDto(m.ModifierName, m.PriceDelta)).ToArray(),
                    i.IsDeal,
                    (i.DealComponents ?? Array.Empty<OrderItemDealComponentDto>())
                        .Select(c => new PrintDealComponentDto(c.ComponentName, c.Quantity)).ToArray(),
                    i.OriginalUnitPrice, i.SavingsAmount)).ToArray(),
                o.Subtotal, o.DiscountAmount,
                o.TaxRatePercent, o.TaxAmount,
                o.ServiceChargeRatePercent, o.ServiceChargeAmount,
                o.DeliveryCharge, o.Total, o.Currency,
                o.AmountPaid, o.AmountRefunded, o.OutstandingAmount,
                o.CreatedAtUtc);
        }
    }
}
