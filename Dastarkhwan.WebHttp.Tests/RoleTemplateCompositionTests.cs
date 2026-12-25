using System.Linq;
using CoreKit.Access.Catalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Stock role templates (D-123, B-02): the templates the REAL host composes
/// (ServiceComposition.AddProductPermissions, resolved from this suite's
/// production-composition host) must let each stock role perform its PRD
/// §5/§9 job out of the box. Each job step below is named with the permission
/// the Orders endpoints and service layer actually enforce for it
/// (OrdersEndpointExtensions / OrderService guards):
///   create an order            → orders.create
///   transition / assign rider /
///   close a table session      → orders.update
///   record a payment           → payments.confirm
///   open an order              → orders.view
/// Before B-02 the Manager template lacked the first three, the Waiter
/// lacked payments.confirm (PRD §5/§8 authorized waiter cash was impossible)
/// and the Cashier lacked orders.view (could not open an order to take its
/// payment).
/// Overhaul 2026-12-10 adds the tables page's reads, enforced by
/// StoreEndpointExtensions / CatalogEndpointExtensions:
///   list branches / list tables → store.view
///   read the default menu       → catalog.view
/// Neither Waiter nor Manager held them (tables.view/manage are enforced
/// by no endpoint), so both roles got an empty tables page. Existing
/// tenants are provision-once: they are reached by the launch data pack's
/// role-refresh SQL extended to these deltas (the D-123 precedent), not
/// by re-provisioning.
/// Lane D2 (owner directive 2026-12-10): the branch manager handles the
/// menu — menu writes/publish/import enforce catalog.manage, so Manager
/// gains it (the menu is store-wide, so tenant-wide matches the model).
/// store.manage stays ungranted: it also carries store close/slug/
/// domains/theme, and widening it is an owner decision.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class RoleTemplateCompositionTests
{
    private readonly WebHttpFixture _fx;

    public RoleTemplateCompositionTests(WebHttpFixture fx) => _fx = fx;

    // D-153: Cashier/Waiter/Kitchen exist at BOTH tenant and branch scope
    // (same job name, scope-specific permission sets — doc 04 §3). Template
    // identity is (scope, name); provisioning filters by scope, so selection
    // here must too. This suite pins the tenant-scope job templates.
    private AccessRoleTemplate Template(string name, string scopeType = "tenant")
    {
        var catalog = _fx.Host.Services.GetRequiredService<AccessCatalog>();
        return Assert.Single(catalog.RoleTemplates,
            t => t.Name == name && t.ScopeType == scopeType);
    }

    private static void AssertCanPerform(AccessRoleTemplate template, params (string Step, string Permission)[] job)
    {
        foreach (var (step, permission) in job)
            Assert.True(template.Permissions.Contains(permission),
                $"{template.Name} cannot perform '{step}': template lacks {permission}.");
    }

    [Fact]
    public void Manager_can_run_the_whole_day_to_day_operations_job()
    {
        var manager = Template("Manager");

        AssertCanPerform(manager,
            ("create an order", "orders.create"),
            ("transition an order", "orders.update"),
            ("assign a rider", "orders.update"),
            ("close a table session", "orders.update"),
            ("record cash", "payments.confirm"),
            ("open an order", "orders.view"),
            ("apply a discount", "orders.discount"),
            ("list branches / tables on the tables page", "store.view"),
            ("read the default menu to add food", "catalog.view"),
            ("see tables (nav gate)", "tables.view"),
            ("edit / publish / import the menu (owner directive 2026-12-10)", "catalog.manage"),
            // B7: the kitchen is part of running the shop.
            ("see the kitchen queue", "kitchen.view"),
            ("move kitchen items", "kitchen.update"),
            // D-154: Business/Store Manager manages employees.
            ("manage employees", "tenants.members.manage"),
            ("assign employee roles", "access.assignments.manage"));

        // store.manage deliberately NOT granted (owner decision pending):
        // it carries store close/slug/domains/theme, not just settings.
        Assert.False(manager.Permissions.Contains("store.manage"),
            "Manager must not hold store.manage until the owner rules on it.");
    }

    [Fact]
    public void Waiter_can_take_orders_and_record_authorized_cash()
    {
        var waiter = Template("Waiter");

        AssertCanPerform(waiter,
            ("create an order", "orders.create"),
            ("add items / update the order", "orders.update"),
            ("record cash (PRD §5/§8 authorized waiter cash)", "payments.confirm"),
            ("open an order", "orders.view"),
            ("list branches / tables on the tables page", "store.view"),
            ("read the default menu to add food", "catalog.view"));
    }

    [Fact]
    public void Cashier_can_open_an_order_and_take_its_payment()
    {
        var cashier = Template("Cashier");

        AssertCanPerform(cashier,
            ("open an order", "orders.view"),
            ("record its payment", "payments.confirm"),
            // B7: table bills are paid at the counter — floor read-only.
            ("see the table floor", "tables.view"));
        Assert.False(cashier.Permissions.Contains("tables.manage"),
            "Cashier sees tables; setting them up stays Manager/Owner.");
    }

    // D-146A (audit B1/B2): the Kitchen queue is per-branch and branches list
    // under store.view; the Cashier job (ring up, take payment, refund) is
    // enforced as orders.create + payments.confirm, with store.view /
    // catalog.view for the new-order page's branch/menu reads. The legacy
    // sales.* names enforce no product endpoint and no stock template
    // grants them any more.
    [Fact]
    public void Kitchen_can_list_branches_for_its_queue()
    {
        var kitchen = Template("Kitchen");

        AssertCanPerform(kitchen,
            ("see the kitchen queue", "kitchen.view"),
            ("move kitchen items", "kitchen.update"),
            ("list branches for the queue", "store.view"));
    }

    [Fact]
    public void Cashier_can_ring_up_a_counter_sale_and_refund_it()
    {
        var cashier = Template("Cashier");

        AssertCanPerform(cashier,
            ("create the counter order", "orders.create"),
            ("list branches on the new-order page", "store.view"),
            ("read the menu on the new-order page", "catalog.view"),
            ("take payment / refund", "payments.confirm"));
    }

    [Fact]
    public void Branch_templates_exist_once_per_branch_scope_job()
    {
        // D-153: the branch-scope twins of the tenant job templates, plus
        // Branch Manager — exactly one template per (branch, name).
        foreach (var name in new[] { "Branch Manager", "Cashier", "Waiter", "Kitchen" })
            Assert.NotEmpty(Template(name, "branch").Permissions);
    }

    [Fact]
    public void No_stock_template_grants_the_legacy_sales_permissions()
    {
        var catalog = _fx.Host.Services.GetRequiredService<AccessCatalog>();
        foreach (var template in catalog.RoleTemplates)
        {
            Assert.False(template.Permissions.Contains("sales.create"),
                $"{template.Name} still grants legacy sales.create.");
            Assert.False(template.Permissions.Contains("sales.refund"),
                $"{template.Name} still grants legacy sales.refund.");
        }
    }

    [Fact]
    public void Tables_permissions_cover_the_table_surface_for_stock_roles()
    {
        // D-146A: table reads accept tables.view|store.view, writes
        // tables.manage|store.manage. Waiter reads, Manager sets up,
        // Owner does both — without store.manage for the Manager.
        AssertCanPerform(Template("Waiter"), ("see tables", "tables.view"));
        AssertCanPerform(Template("Manager"),
            ("see tables", "tables.view"), ("set up tables", "tables.manage"));
        AssertCanPerform(Template("Owner"),
            ("see tables", "tables.view"), ("set up tables", "tables.manage"));
    }

    [Fact]
    public void Kitchen_can_read_the_published_menu_like_branch_kitchen()
    {
        // 01 §4.15: tenant Kitchen lacked catalog.view while branch
        // Kitchen held it — a tenant-Kitchen-only login could not read
        // the published menu. Parity now, read-only.
        AssertCanPerform(Template("Kitchen"),
            ("read the published menu", "catalog.view"));
        Assert.False(Template("Kitchen").Permissions.Contains("catalog.manage"));
    }

    [Fact]
    public void Customers_and_reports_gate_legs_match_the_stock_templates()
    {
        // Customers/Reports require orders.view AND (billing.view OR
        // tenants.members.read) server-side. Cashier passes via
        // billing.view, Manager via both legs, Owner via both;
        // Waiter/Kitchen hold neither leg and are denied. Manager must
        // hold billing.view for the subset rule too, or it could not
        // assign the Cashier job (B-05).
        AssertCanPerform(Template("Cashier"),
            ("see customers and reports", "billing.view"));
        AssertCanPerform(Template("Manager"),
            ("see customers and reports", "billing.view"),
            ("see customers and reports", "tenants.members.read"));
        foreach (var name in new[] { "Waiter", "Kitchen" })
        {
            Assert.False(Template(name).Permissions.Contains("billing.view"),
                $"{name} must not pass the customers/reports gate.");
            Assert.False(Template(name).Permissions.Contains("tenants.members.read"),
                $"{name} must not pass the customers/reports gate.");
        }
        // Branch Manager passes reports via branch tenants.members.read;
        // billing.view is not branch-allowable and stays out.
        AssertCanPerform(Template("Branch Manager", "branch"),
            ("see branch reports", "tenants.members.read"));
        Assert.False(Template("Branch Manager", "branch").Permissions.Contains("billing.view"));
    }

    [Fact]
    public void Commission_tenant_reads_have_no_branch_manager_surface()
    {
        // BILL-08 (§10.3): tenant commission summary/statements/
        // accruals sit behind subscription.view (tenant scope).
        // Branch Manager (branch scope) must not hold it — no
        // commission surface at branch level; Owner reads own
        // commission through it.
        Assert.False(Template("Branch Manager", "branch")
            .Permissions.Contains("subscription.view"));
        Assert.False(Template("Branch Manager", "branch")
            .Permissions.Contains("subscription.payments.submit"));
        AssertCanPerform(Template("Owner"),
            ("see own commission", "subscription.view"));
    }

    [Fact]
    public void Catalogue_marks_only_the_unenforced_permissions_as_not_enforced()
    {
        // 01 §4.1: sales.*/products.* enforce nothing and must say so in
        // the catalogue (isEnforced:false) so role editors hide them.
        // billing.view is enforced now (customers/reports gate leg).
        var catalog = _fx.Host.Services.GetRequiredService<AccessCatalog>();
        foreach (var name in new[] { "sales.create", "sales.refund", "products.view", "products.manage" })
            Assert.False(catalog.Permissions.Single(p => p.Name == name).IsEnforced,
                $"{name} enforces nothing and must be marked not enforced.");
        Assert.True(catalog.Permissions.Single(p => p.Name == "billing.view").IsEnforced);
        Assert.True(catalog.Permissions.Single(p => p.Name == "orders.view").IsEnforced);
    }

    [Fact]
    public void Owner_is_a_superset_of_every_stock_template_so_the_owner_can_assign_any_job()
    {
        // Assignment is subset-checked against the assigner's effective
        // permissions. Live-found 2026-12-10: Manager held
        // discounts.approve and Owner did not, so the owner could not give
        // anyone the Manager job. Pin the invariant for every template.
        var owner = Template("Owner");
        var catalog = _fx.Host.Services.GetRequiredService<AccessCatalog>();
        foreach (var template in catalog.RoleTemplates.Where(t => t.Name != "Owner" && t.ScopeType == "tenant"))
        {
            var missing = template.Permissions.Where(p => !owner.Permissions.Contains(p)).ToArray();
            Assert.True(missing.Length == 0,
                $"Owner cannot assign the {template.Name} job: Owner lacks {string.Join(", ", missing)}.");
        }
    }
}
