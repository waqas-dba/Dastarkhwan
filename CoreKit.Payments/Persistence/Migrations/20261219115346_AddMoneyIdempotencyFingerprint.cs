using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Payments.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMoneyIdempotencyFingerprint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CollectIdempotencyFingerprint",
                schema: "payments",
                table: "PAY_CodPayments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CollectIdempotencyFingerprint",
                schema: "payments",
                table: "PAY_CodPayments");
        }
    }
}
