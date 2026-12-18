using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDomainOwnershipRevalidation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastOwnershipCheckAtUtc",
                schema: "store",
                table: "STO_StoreDomains",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "OwnershipCheckFailedSinceUtc",
                schema: "store",
                table: "STO_StoreDomains",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastOwnershipCheckAtUtc",
                schema: "store",
                table: "STO_StoreDomains");

            migrationBuilder.DropColumn(
                name: "OwnershipCheckFailedSinceUtc",
                schema: "store",
                table: "STO_StoreDomains");
        }
    }
}
