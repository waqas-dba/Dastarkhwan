using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// ST-06 (D-050): branch hours — the weekly schedule (STO_BranchHours) and the
    /// special-date override sets (STO_BranchSpecialHours, addendum A1 shape).
    /// Grandchild tables of STO_Branches (Cascade), no TenantId and no tenant
    /// filter — reached through the filtered branch, per STR-DB-003. The
    /// model differ was verified against the runtime model when this migration
    /// was written: exactly two CreateTable and three CreateIndex operations.
    /// Note for the D-033 RLS gate package: both tables carry no TenantId and
    /// will need EXISTS-over-parent policies like SUB_InvoiceLines.
    /// </summary>
    public partial class AddBranchHours : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "STO_BranchHours",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    DayOfWeek = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    OpenTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    CloseTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_BranchHours", x => x.Id);
                    table.CheckConstraint("CK_STO_BranchHours_DayOfWeek", "\"DayOfWeek\" IN ('Sunday','Monday','Tuesday','Wednesday','Thursday','Friday','Saturday')");
                    table.ForeignKey(
                        name: "FK_STO_BranchHours_STO_Branches_BranchId",
                        column: x => x.BranchId,
                        principalSchema: "store",
                        principalTable: "STO_Branches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "STO_BranchSpecialHours",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    IsClosed = table.Column<bool>(type: "boolean", nullable: false),
                    OpenTime = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    CloseTime = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    Reason = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_BranchSpecialHours", x => x.Id);
                    table.CheckConstraint("CK_STO_BranchSpecialHours_Shape", "(\"IsClosed\" AND \"OpenTime\" IS NULL AND \"CloseTime\" IS NULL) OR (NOT \"IsClosed\" AND \"OpenTime\" IS NOT NULL AND \"CloseTime\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_STO_BranchSpecialHours_STO_Branches_BranchId",
                        column: x => x.BranchId,
                        principalSchema: "store",
                        principalTable: "STO_Branches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchHours_BranchId_DayOfWeek_OpenTime",
                schema: "store",
                table: "STO_BranchHours",
                columns: new[] { "BranchId", "DayOfWeek", "OpenTime" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchSpecialHours_BranchId_Date",
                schema: "store",
                table: "STO_BranchSpecialHours",
                columns: new[] { "BranchId", "Date" },
                unique: true,
                filter: "\"IsClosed\"");

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchSpecialHours_BranchId_Date_OpenTime",
                schema: "store",
                table: "STO_BranchSpecialHours",
                columns: new[] { "BranchId", "Date", "OpenTime" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "STO_BranchHours",
                schema: "store");

            migrationBuilder.DropTable(
                name: "STO_BranchSpecialHours",
                schema: "store");
        }
    }
}
