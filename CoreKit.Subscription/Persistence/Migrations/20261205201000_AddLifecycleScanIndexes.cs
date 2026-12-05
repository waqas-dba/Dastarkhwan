using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLifecycleScanIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // DBA-11: the lifecycle sweep (SubscriptionLifecycleOperations.ProcessDueAsync)
            // runs every minute against two range scans that had no matching index:
            // invoices by Status == Issued && DueAtUtc <= now, and PastDue subscriptions
            // by GraceEndsAtUtc (both the expiry leg and the grace-ending reminder leg).
            // The sweep's other two scans were already covered — subscriptions by
            // (Status, CurrentPeriodEndsAtUtc) and pending payments by
            // (Status, SubmittedAtUtc) — so exactly these two composites are added.
            migrationBuilder.CreateIndex(
                name: "IX_SUB_Invoices_Status_DueAtUtc",
                schema: "subscription",
                table: "SUB_Invoices",
                columns: new[] { "Status", "DueAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Subscriptions_Status_GraceEndsAtUtc",
                schema: "subscription",
                table: "SUB_Subscriptions",
                columns: new[] { "Status", "GraceEndsAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SUB_Invoices_Status_DueAtUtc",
                schema: "subscription",
                table: "SUB_Invoices");

            migrationBuilder.DropIndex(
                name: "IX_SUB_Subscriptions_Status_GraceEndsAtUtc",
                schema: "subscription",
                table: "SUB_Subscriptions");
        }
    }
}
