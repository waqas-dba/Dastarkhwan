using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CompleteSubscriptionPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RejectionReason",
                schema: "subscription",
                table: "SUB_ManualPayments",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SUB_PaymentInstructions",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Method = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    AccountTitle = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    AccountNumber = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Instructions = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_PaymentInstructions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_PaymentInstructions_Method",
                schema: "subscription",
                table: "SUB_PaymentInstructions",
                column: "Method",
                unique: true);

            // D-037 (hand-added; the index is an expression index EF Core does not
            // model, exactly as in 20261204120000_AddPaymentReferenceUniqueIndex):
            // Expired joins Rejected in releasing a payment reference — a submission
            // that expired unverified must not hold its reference forever, mirroring
            // the application-level checks in SubmitPaymentAsync. The predicate is
            // restated as NOT IN ('Rejected', 'Expired').
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS subscription.\"UX_SUB_ManualPayments_Method_Reference\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_SUB_ManualPayments_Method_Reference\" " +
                "ON subscription.\"SUB_ManualPayments\" (upper(\"Method\"), upper(\"Reference\")) " +
                "WHERE \"Status\" NOT IN ('Rejected', 'Expired');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restore the D-031 index predicate (Rejected only) before the generated
            // drops below; the reverse of the Up() restatement (D-037).
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS subscription.\"UX_SUB_ManualPayments_Method_Reference\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_SUB_ManualPayments_Method_Reference\" " +
                "ON subscription.\"SUB_ManualPayments\" (upper(\"Method\"), upper(\"Reference\")) " +
                "WHERE \"Status\" <> 'Rejected';");

            migrationBuilder.DropTable(
                name: "SUB_PaymentInstructions",
                schema: "subscription");

            migrationBuilder.DropColumn(
                name: "RejectionReason",
                schema: "subscription",
                table: "SUB_ManualPayments");
        }
    }
}
