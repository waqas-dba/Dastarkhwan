using CoreKit.Access.Contracts;
using CoreKit.Access.Tests.Support;

namespace CoreKit.Access.Tests;

/// <summary>
/// Tenant Owner role protection (review R7): the tenant "Owner" role is a system role in
/// tenant scope, exactly like the platform "Administrator" role in platform scope.
/// </summary>
public sealed class ProtectedTenantOwnerRoleTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private AccessRoleService Svc => _env.CreateRoleService();

    [Fact]
    public async Task TenantOwnerRole_CannotBeRenamed_RePermissioned_OrDeleted()
    {
        _env.SignInAs(AccessPermissionNames.RolesManage, "sales.create");
        var owner = _env.AddRole("Owner", new[] { "sales.create" });

        ResultAssert.Fails(
            await Svc.UpdateAsync(owner.Id, new UpdateAccessRoleRequest
            { ConcurrencyStamp = owner.ConcurrencyStamp, Name = "Boss" }),
            AccessErrorKind.Conflict);
        ResultAssert.Fails(
            await Svc.SetPermissionsAsync(owner.Id, new SetAccessRolePermissionsRequest
            { ConcurrencyStamp = owner.ConcurrencyStamp, Permissions = { "products.view" } }),
            AccessErrorKind.Conflict);
        ResultAssert.Fails(await Svc.DeleteAsync(owner.Id), AccessErrorKind.Conflict);

        var row = _env.Read(db => db.Roles.AsNoTracking().Single(r => r.Id == owner.Id));
        Assert.Equal("Owner", row.Name);
        Assert.Equal(new[] { "sales.create" },
            _env.Read(db => db.RolePermissions.Where(p => p.RoleId == owner.Id).Select(p => p.Permission).ToList()));
    }

    [Fact]
    public async Task CustomTenantRole_CanStillBeRenamedAndDeleted()
    {
        _env.SignInAs(AccessPermissionNames.RolesManage, "sales.create");
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });

        var dto = ResultAssert.Ok(await Svc.UpdateAsync(cashier.Id, new UpdateAccessRoleRequest
        { ConcurrencyStamp = cashier.ConcurrencyStamp, Name = "Teller" }));
        Assert.Equal("Teller", dto.Name);

        ResultAssert.Ok(await Svc.DeleteAsync(cashier.Id));
        Assert.DoesNotContain(_env.Read(db => db.Roles.ToList()), r => r.Id == cashier.Id);
    }

    [Fact]
    public async Task PlatformAdministratorRole_IsStillProtected()
    {
        var platform = AccessScope.ForPlatform(AccessScope.PlatformId);
        SignInPlatformActor(platform, AccessPermissionNames.RolesManage, "sales.create");
        var administrator = _env.AddRole("Administrator", new[] { "sales.create" }, platform);

        ResultAssert.Fails(await Svc.DeleteAsync(administrator.Id), AccessErrorKind.Conflict);
        ResultAssert.Fails(
            await Svc.SetPermissionsAsync(administrator.Id, new SetAccessRolePermissionsRequest
            { ConcurrencyStamp = administrator.ConcurrencyStamp, Permissions = { "products.view" } }),
            AccessErrorKind.Conflict);
    }

    [Fact]
    public async Task OwnerNamedRole_InPlatformScope_IsNotTheTenantSystemRole()
    {
        var platform = AccessScope.ForPlatform(AccessScope.PlatformId);
        SignInPlatformActor(platform, AccessPermissionNames.RolesManage, "sales.create");
        var owner = _env.AddRole("Owner", new[] { "sales.create" }, platform);

        var dto = ResultAssert.Ok(await Svc.UpdateAsync(owner.Id, new UpdateAccessRoleRequest
        { ConcurrencyStamp = owner.ConcurrencyStamp, Name = "Boss" }));
        Assert.Equal("Boss", dto.Name);
    }

    [Fact]
    public async Task RoleDto_FlagsProtectedRole_AndOnlyInItsOwnScopeType()
    {
        // B8: clients read IsProtected instead of matching on the name.
        _env.SignInAs(AccessPermissionNames.RolesRead, AccessPermissionNames.RolesManage, "sales.create");
        var owner = _env.AddRole("Owner", new[] { "sales.create" });
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var administratorNamed = _env.AddRole("Administrator", new[] { "sales.create" });

        var roles = ResultAssert.Ok(await Svc.ListAsync());
        Assert.True(roles.Single(r => r.Id == owner.Id).IsProtected);
        Assert.False(roles.Single(r => r.Id == cashier.Id).IsProtected);
        // "Administrator" in a TENANT scope is an ordinary custom role.
        Assert.False(roles.Single(r => r.Id == administratorNamed.Id).IsProtected);
        Assert.True(ResultAssert.Ok(await Svc.GetAsync(owner.Id)).IsProtected);
    }

    private void SignInPlatformActor(AccessScope platform, params string[] permissions)
    {
        var actorRole = _env.AddRole("Actor " + Guid.NewGuid().ToString("N")[..8], permissions, platform);
        var actor = _env.AddMember(roles: new[] { actorRole }, scope: platform);
        _env.ScopeContext.Current = platform;
        _env.SignIn(actor);
    }
}

/// <summary>
/// Last-owner guard (review R1): the Owner role cannot be stripped from the last user
/// holding it in a tenant scope, mirroring the platform sole-administrator guard.
/// </summary>
public sealed class LastOwnerGuardTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private AccessAssignmentService Svc => _env.CreateAssignmentService();

    private static SetAccessUserRolesRequest Roles(params AccessRole[] roles)
        => new() { RoleIds = roles.Select(r => r.Id).ToList() };

    [Fact]
    public async Task StrippingOwner_FromTheSoleOwner_IsBlocked_AndAssignmentUnchanged()
    {
        _env.SignInAs(AccessPermissionNames.AssignmentsManage, "sales.create");
        var owner = _env.AddRole("Owner", new[] { "sales.create" });
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var soleOwner = _env.AddMember(roles: new[] { owner });

        ResultAssert.Fails(await Svc.SetRolesAsync(soleOwner, Roles(cashier)), AccessErrorKind.Conflict);

        Assert.Equal(owner.Id, _env.Read(db => db.Assignments.Single(a => a.UserId == soleOwner)).RoleId);
    }

    [Fact]
    public async Task StrippingOwner_WhenASecondOwnerExists_Succeeds()
    {
        _env.SignInAs(AccessPermissionNames.AssignmentsManage, "sales.create");
        var owner = _env.AddRole("Owner", new[] { "sales.create" });
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var first = _env.AddMember(roles: new[] { owner });
        _env.AddMember(roles: new[] { owner });

        var roles = ResultAssert.Ok(await Svc.SetRolesAsync(first, Roles(cashier)));

        Assert.Equal(new[] { "Cashier" }, roles.Select(r => r.Name));
    }

    [Fact]
    public async Task RemovingANonOwnerRole_FromTheSoleOwner_Succeeds()
    {
        _env.SignInAs(AccessPermissionNames.AssignmentsManage, "sales.create");
        var owner = _env.AddRole("Owner", new[] { "sales.create" });
        var cashier = _env.AddRole("Cashier", new[] { "sales.create" });
        var soleOwner = _env.AddMember(roles: new[] { owner, cashier });

        var roles = ResultAssert.Ok(await Svc.SetRolesAsync(soleOwner, Roles(owner)));

        Assert.Equal(new[] { "Owner" }, roles.Select(r => r.Name));
    }
}

/// <summary>
/// The same user holding different named roles in two tenants gets asymmetric permissions:
/// Owner in tenant A (with sales.refund), Cashier in tenant B (without it).
/// </summary>
public sealed class DifferentRolesPerTenantTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task SameUser_OwnerInTenantA_CashierInTenantB_HasAsymmetricPermissions()
    {
        var tenantA = _env.Scope;
        var tenantB = AccessScope.ForTenant(Guid.NewGuid());
        var user = Guid.NewGuid();

        var ownerA = _env.AddRole("Owner", new[] { "sales.create", "sales.refund" }, tenantA);
        var cashierB = _env.AddRole("Cashier", new[] { "sales.create" }, tenantB);
        _env.Membership.Set(tenantA, user);
        _env.Membership.Set(tenantB, user);
        _env.Assign(user, ownerA);
        _env.Assign(user, cashierB);

        var accessA = await _env.Access.GetAccessAsync(user, tenantA);
        var accessB = await _env.Access.GetAccessAsync(user, tenantB);

        Assert.True(accessA.Has("sales.refund"));
        Assert.False(accessB.Has("sales.refund"));
        Assert.True(accessA.Has("sales.create"));
        Assert.True(accessB.Has("sales.create"));
        Assert.Equal(new[] { "Owner" }, accessA.Roles);
        Assert.Equal(new[] { "Cashier" }, accessB.Roles);
    }
}

/// <summary>
/// Provision-once (review R6): provisioning never resurrects permissions a tenant removed
/// from an existing template role, but a missing template role is still created in full.
/// </summary>
public sealed class ProvisionOnceTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private AccessMaintenance Svc => _env.CreateMaintenance();

    [Fact]
    public async Task Provision_DoesNotResurrectARemovedPermission_ButRecreatesAMissingRole()
    {
        await Svc.ProvisionScopeAsync(_env.Scope);

        // The tenant deliberately removes sales.refund from Manager and deletes Cashier.
        _env.Seed(db =>
        {
            var manager = db.Roles.Include(r => r.Permissions).Single(r => r.Name == "Manager");
            db.RolePermissions.Remove(manager.Permissions.Single(p => p.Permission == "sales.refund"));
            var cashier = db.Roles.Single(r => r.Name == "Cashier");
            db.RolePermissions.RemoveRange(db.RolePermissions.Where(p => p.RoleId == cashier.Id));
            db.Roles.Remove(cashier);
        });

        await Svc.ProvisionScopeAsync(_env.Scope);

        var roles = _env.Read(db => db.Roles.AsNoTracking().Include(r => r.Permissions).ToList());
        var manager = roles.Single(r => r.Name == "Manager");
        Assert.DoesNotContain("sales.refund", manager.Permissions.Select(p => p.Permission));
        var cashier = roles.Single(r => r.Name == "Cashier");
        Assert.Equal(new[] { "products.view", "sales.create" },
            cashier.Permissions.Select(p => p.Permission).Order());
    }
}

/// <summary>
/// The production role templates registered in the Web host (Dastarkhwan.Web/Program.cs).
/// No test project references the Web host, so this mirrors those registrations exactly and
/// must be kept in sync with Program.cs; it pins the catalog semantics (TenantOnly scoping
/// and exact template permission sets) for the new operational roles.
/// </summary>
public sealed class ProductionTemplateCatalogTests
{
    private static AccessCatalog BuildProductionCatalog()
        => AccessCatalog.Build(new[]
        {
            new AccessCatalogContribution(b =>
            {
                b.Add("sales.create", "Ring up a sale", AccessPermissionScope.TenantOnly)
                 .Add("sales.refund", "Refund a sale", AccessPermissionScope.TenantOnly)
                 .Add("products.view", "See products", AccessPermissionScope.Both, platformAdministratorGrant: true)
                 .Add("products.manage", "Create and edit products", AccessPermissionScope.TenantOnly)
                 .Add("orders.view", "See orders", AccessPermissionScope.TenantOnly)
                 .Add("orders.create", "Create orders", AccessPermissionScope.TenantOnly)
                 .Add("orders.update", "Change orders", AccessPermissionScope.TenantOnly)
                 .Add("kitchen.view", "See the kitchen queue", AccessPermissionScope.TenantOnly)
                 .Add("kitchen.update", "Update kitchen item status", AccessPermissionScope.TenantOnly)
                 .Add("tables.view", "See tables", AccessPermissionScope.TenantOnly)
                 .Add("tables.manage", "Create and edit tables", AccessPermissionScope.TenantOnly)
                 .Add("billing.view", "See bills and invoices", AccessPermissionScope.TenantOnly)
                 .Add("discounts.approve", "Approve discounts above the standard limit", AccessPermissionScope.TenantOnly)
                 .Add("payments.confirm", "Confirm a payment was received", AccessPermissionScope.TenantOnly)
                 // Declared by the Integration contribution in production; declared here
                 // because the mirrored templates reference them (D-045: the Owner
                 // template is defined once, in the Web host's catalog below).
                 .Add("tenants.read", "View tenants", AccessPermissionScope.Both)
                 .Add("tenants.update", "Edit tenants", AccessPermissionScope.TenantOnly)
                 .Add("tenants.settings.read", "See tenant settings", AccessPermissionScope.Both)
                 .Add("tenants.settings.update", "Change tenant settings", AccessPermissionScope.TenantOnly)
                 .Add("tenants.members.read", "See tenant members", AccessPermissionScope.Both)
                 .Add("tenants.members.manage", "Add and remove tenant members", AccessPermissionScope.TenantOnly)
                 .Add("tenants.audit.read", "View the tenant audit log", AccessPermissionScope.Both)
                 .Add("subscription.view", "View subscription plans, current status and billing history", AccessPermissionScope.Both, platformAdministratorGrant: true)
                 .Add("subscription.manage", "Request subscription changes and renewals", AccessPermissionScope.TenantOnly)
                 .Add("subscription.payments.submit", "Submit a manual subscription payment", AccessPermissionScope.TenantOnly)
                 .Add("store.view", "View the tenant's store profile and audit history", AccessPermissionScope.Both, platformAdministratorGrant: true)
                 .Add("store.manage", "Create and manage the tenant's store", AccessPermissionScope.TenantOnly)
                 .Add("catalog.view", "View the tenant's products, menus and catalog audit history", AccessPermissionScope.Both, platformAdministratorGrant: true)
                 .Add("catalog.manage", "Manage the tenant's products, menus, prices, variants, modifiers, publication and import/export", AccessPermissionScope.TenantOnly);

                b.AddRoleTemplate(
                    "Manager", "Runs the shop day to day",
                    "sales.create", "sales.refund", "products.view", "products.manage",
                    "orders.view", "tables.manage", "discounts.approve",
                    "tenants.members.read", "tenants.settings.read",
                    AccessPermissionNames.RolesRead, AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage);
                b.AddRoleTemplate("Cashier", "Rings up sales",
                    "sales.create", "products.view", "billing.view", "payments.confirm");
                b.AddRoleTemplate("Waiter", "Serves tables and takes orders",
                    "orders.view", "orders.create", "orders.update", "tables.view", "products.view");
                b.AddRoleTemplate("Kitchen", "Works the kitchen queue",
                    "kitchen.view", "kitchen.update", "orders.view", "products.view");
                b.AddRoleTemplate(
                    "Owner", "Tenant owner with full tenant management and business access",
                    "sales.create", "sales.refund", "products.view", "products.manage",
                    AccessPermissionNames.RolesRead, AccessPermissionNames.RolesManage,
                    AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage,
                    AccessPermissionNames.AuditRead,
                    "tenants.read", "tenants.update",
                    "tenants.settings.read", "tenants.settings.update",
                    "tenants.members.read", "tenants.members.manage",
                    "tenants.audit.read",
                    "subscription.view", "subscription.manage", "subscription.payments.submit",
                    "store.view", "store.manage",
                    "catalog.view", "catalog.manage");
            })
        });

    private static AccessRoleTemplate Template(AccessCatalog catalog, string name)
        => catalog.RoleTemplates.Single(t => t.Name == name);

    [Fact]
    public void OwnerTemplate_LetsTheOwnerCustomizeRoles_AndReadTheAuditLog()
    {
        var owner = Template(BuildProductionCatalog(), "Owner");

        Assert.Contains(AccessPermissionNames.RolesManage, owner.Permissions);
        Assert.Contains(AccessPermissionNames.AuditRead, owner.Permissions);
        Assert.Contains(AccessPermissionNames.AssignmentsManage, owner.Permissions);
    }

    [Fact]
    public void ProductionCatalog_DefinesExactlyOneOwnerTemplate_WithTheFullOwnerSet()
    {
        // D-045: the Owner template is defined once (the Web host's product catalog,
        // mirrored above) and carries the whole owner set — business, Access,
        // tenant-management and subscription permissions — so no second contribution
        // can silently extend or shrink it by registration order.
        var catalog = BuildProductionCatalog();

        var owner = Assert.Single(catalog.RoleTemplates, t => t.Name == "Owner");
        Assert.Equal(
            new[]
            {
                "access.assignments.manage", "access.assignments.read", "access.audit.read",
                "access.roles.manage", "access.roles.read",
                "catalog.manage", "catalog.view",
                "products.manage", "products.view",
                "sales.create", "sales.refund",
                "store.manage", "store.view",
                "subscription.manage", "subscription.payments.submit", "subscription.view",
                "tenants.audit.read", "tenants.members.manage", "tenants.members.read",
                "tenants.read", "tenants.settings.read", "tenants.settings.update", "tenants.update"
            },
            owner.Permissions.Order());
    }

    [Fact]
    public void WaiterAndKitchenTemplates_HaveExactlyTheirOperationalPermissions()
    {
        var catalog = BuildProductionCatalog();

        Assert.Equal(
            new[] { "orders.create", "orders.update", "orders.view", "products.view", "tables.view" },
            Template(catalog, "Waiter").Permissions.Order());
        Assert.Equal(
            new[] { "kitchen.update", "kitchen.view", "orders.view", "products.view" },
            Template(catalog, "Kitchen").Permissions.Order());
    }

    [Fact]
    public void ManagerAndCashierTemplates_GainedTheirNewPermissions()
    {
        var catalog = BuildProductionCatalog();

        var manager = Template(catalog, "Manager");
        Assert.Contains("tenants.members.read", manager.Permissions);
        Assert.Contains("tenants.settings.read", manager.Permissions);
        Assert.Contains("orders.view", manager.Permissions);
        Assert.Contains("tables.manage", manager.Permissions);
        Assert.Contains("discounts.approve", manager.Permissions);

        var cashier = Template(catalog, "Cashier");
        Assert.Contains("billing.view", cashier.Permissions);
        Assert.Contains("payments.confirm", cashier.Permissions);
    }

    [Fact]
    public void NewOperationalPermissions_AreTenantOnly_AndNeverPlatformGranted()
    {
        var catalog = BuildProductionCatalog();
        var platform = AccessScope.ForPlatform(AccessScope.PlatformId);

        foreach (var name in new[]
                 {
                     "orders.view", "orders.create", "orders.update", "kitchen.view", "kitchen.update",
                     "tables.view", "tables.manage", "billing.view", "discounts.approve", "payments.confirm"
                 })
        {
            Assert.False(catalog.IsAllowedInScope(name, platform), name);
            Assert.DoesNotContain(name, catalog.PlatformAdministratorPermissions);
        }
    }
}
