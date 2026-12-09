using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionLifetimeAndQrFailedAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FailedAttemptCount",
                schema: "store",
                table: "STO_BranchTableQrs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastFailedAttemptAtUtc",
                schema: "store",
                table: "STO_BranchTableQrs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TableSessionLifetimeHours",
                schema: "store",
                table: "STO_Branches",
                type: "integer",
                nullable: false,
                // Existing branches get the recorded 12-hour default (D-126),
                // not the CLR zero the scaffolder proposed.
                defaultValue: 12);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FailedAttemptCount",
                schema: "store",
                table: "STO_BranchTableQrs");

            migrationBuilder.DropColumn(
                name: "LastFailedAttemptAtUtc",
                schema: "store",
                table: "STO_BranchTableQrs");

            migrationBuilder.DropColumn(
                name: "TableSessionLifetimeHours",
                schema: "store",
                table: "STO_Branches");
        }
    }
}
