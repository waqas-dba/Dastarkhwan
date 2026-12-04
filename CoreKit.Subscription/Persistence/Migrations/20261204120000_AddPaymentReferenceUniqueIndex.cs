using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentReferenceUniqueIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The database arbiter for D-027(c) / D-031: one real-world payment (same
            // method + reference, compared case-insensitively via upper()) may pay for
            // exactly one invoice across all tenants. Rejected payments release their
            // reference — an operator can correct a submission and the tenant can
            // resubmit — so the index covers only non-Rejected rows. This is an
            // expression index, which EF Core does not model; the application-level
            // check in SubmitPaymentAsync stays in front of it so the common case
            // returns a clean 409 instead of a raw constraint error, and the race
            // loser is mapped to the same 409 by re-running that check.
            // Pre-production note (D-031): creating a UNIQUE index fails if duplicate
            // non-Rejected (method, reference) rows already exist; the current
            // database state has none.
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_SUB_ManualPayments_Method_Reference\" " +
                "ON subscription.\"SUB_ManualPayments\" (upper(\"Method\"), upper(\"Reference\")) " +
                "WHERE \"Status\" <> 'Rejected';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS subscription.\"UX_SUB_ManualPayments_Method_Reference\";");
        }
    }
}
