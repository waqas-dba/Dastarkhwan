using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveOrderRiderColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Raw SQL below is PostgreSQL-only (RLS GUC + legacy-value
            // normalization); other providers never carry legacy rows.
            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                // H1: orders tables are FORCE RLS; with no tenant GUC the
                // DELETE/UPDATEs below would silently touch zero rows (or be
                // refused) under the runtime role. Enter system scope for
                // this migration transaction before any data statement.
                migrationBuilder.Sql("SET LOCAL app.is_system = 'true';");

                // Delivery extraction: the Delivery Initial migration (which
                // runs BEFORE this one in startup order) already copied the
                // delivery fulfilment history rows into
                // delivery."DEL_DeliveryHistory"; remove the migrated rows so
                // the order timeline merges each move exactly once. Pickup
                // fulfilment rows (AwaitingPickup/HandedOver) stay. The
                // FromFulfillmentStatus leg is defensive: a delivery row the
                // To-leg somehow missed must not survive either.
                migrationBuilder.Sql(
                    "DELETE FROM orders.\"ORD_OrderStatusHistory\" " +
                    "WHERE \"Kind\" = 'Fulfillment' AND (" +
                    "\"ToFulfillmentStatus\" IN " +
                    "('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed') OR " +
                    "\"FromFulfillmentStatus\" IN " +
                    "('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed'));");

                // C1: FulfillmentStatus is string-stored and the enum now
                // names only the pickup values, so any legacy delivery value
                // left on an order row throws on materialization. The true
                // delivery state lives on the backfilled delivery job; the
                // order column becomes the pickup placeholder every new
                // delivery order is born with.
                migrationBuilder.Sql(
                    "UPDATE orders.\"ORD_Orders\" SET \"FulfillmentStatus\" = 'AwaitingPickup' " +
                    "WHERE \"FulfillmentStatus\" IN " +
                    "('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed');");

                // C1 defensive: no remaining history row (any Kind) may carry
                // a legacy delivery name in either fulfilment column, or
                // reading the timeline throws on enum parse. Status rows
                // carry nulls here by construction; null is the honest
                // value for a stray legacy name on a surviving row.
                migrationBuilder.Sql(
                    "UPDATE orders.\"ORD_OrderStatusHistory\" " +
                    "SET \"FromFulfillmentStatus\" = NULL " +
                    "WHERE \"FromFulfillmentStatus\" IN " +
                    "('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed');");
                migrationBuilder.Sql(
                    "UPDATE orders.\"ORD_OrderStatusHistory\" " +
                    "SET \"ToFulfillmentStatus\" = NULL " +
                    "WHERE \"ToFulfillmentStatus\" IN " +
                    "('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed');");
            }

            migrationBuilder.DropColumn(
                name: "AssignedRiderAtUtc",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "AssignedRiderByUserId",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "AssignedRiderUserId",
                schema: "orders",
                table: "ORD_Orders");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AssignedRiderAtUtc",
                schema: "orders",
                table: "ORD_Orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AssignedRiderByUserId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AssignedRiderUserId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);
        }
    }
}
