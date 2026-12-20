using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderingTermsAcceptanceSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AcceptedOrderingTermsAtUtc",
                schema: "orders",
                table: "ORD_Orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AcceptedOrderingTermsContent",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(40000)",
                maxLength: 40000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AcceptedOrderingTermsContentSha256",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AcceptedOrderingTermsVersion",
                schema: "orders",
                table: "ORD_Orders",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AcceptedOrderingTermsVersionId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ORD_Orders_OrderingTermsSnapshot",
                schema: "orders",
                table: "ORD_Orders",
                sql: "(\"AcceptedOrderingTermsVersionId\" IS NULL AND \"AcceptedOrderingTermsVersion\" IS NULL AND \"AcceptedOrderingTermsContentSha256\" IS NULL AND \"AcceptedOrderingTermsContent\" IS NULL AND \"AcceptedOrderingTermsAtUtc\" IS NULL) OR (\"AcceptedOrderingTermsVersionId\" IS NOT NULL AND \"AcceptedOrderingTermsVersion\" IS NOT NULL AND \"AcceptedOrderingTermsContentSha256\" IS NOT NULL AND \"AcceptedOrderingTermsContent\" IS NOT NULL AND \"AcceptedOrderingTermsAtUtc\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ORD_Orders_OrderingTermsSnapshot",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "AcceptedOrderingTermsAtUtc",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "AcceptedOrderingTermsContent",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "AcceptedOrderingTermsContentSha256",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "AcceptedOrderingTermsVersion",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "AcceptedOrderingTermsVersionId",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
