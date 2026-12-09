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
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class RoleTemplateCompositionTests
{
    private readonly WebHttpFixture _fx;

    public RoleTemplateCompositionTests(WebHttpFixture fx) => _fx = fx;

    private AccessRoleTemplate Template(string name)
    {
        var catalog = _fx.Host.Services.GetRequiredService<AccessCatalog>();
        return Assert.Single(catalog.RoleTemplates, t => t.Name == name);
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
            ("apply a discount", "orders.discount"));
    }

    [Fact]
    public void Waiter_can_take_orders_and_record_authorized_cash()
    {
        var waiter = Template("Waiter");

        AssertCanPerform(waiter,
            ("create an order", "orders.create"),
            ("add items / update the order", "orders.update"),
            ("record cash (PRD §5/§8 authorized waiter cash)", "payments.confirm"),
            ("open an order", "orders.view"));
    }

    [Fact]
    public void Cashier_can_open_an_order_and_take_its_payment()
    {
        var cashier = Template("Cashier");

        AssertCanPerform(cashier,
            ("open an order", "orders.view"),
            ("record its payment", "payments.confirm"));
    }
}
