using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AuditRound2Subscription : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // B-05: a Withdrawn payment releases its (method, reference)
            // exactly like Rejected/Expired. The expression index is not
            // EF-modeled (D-031/D-037 precedent), so restate it by hand.
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS subscription.\"UX_SUB_ManualPayments_Method_Reference\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_SUB_ManualPayments_Method_Reference\" " +
                "ON subscription.\"SUB_ManualPayments\" (upper(\"Method\"), upper(\"Reference\")) " +
                "WHERE \"Status\" NOT IN ('Rejected', 'Expired', 'Withdrawn');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS subscription.\"UX_SUB_ManualPayments_Method_Reference\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_SUB_ManualPayments_Method_Reference\" " +
                "ON subscription.\"SUB_ManualPayments\" (upper(\"Method\"), upper(\"Reference\")) " +
                "WHERE \"Status\" NOT IN ('Rejected', 'Expired');");
        }
    }
}
