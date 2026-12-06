using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddImportSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CAT_ImportSessions",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileName = table.Column<string>(type: "character varying(260)", maxLength: 260, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TargetMenuId = table.Column<Guid>(type: "uuid", nullable: true),
                    AppliedCount = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConfirmedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_ImportSessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CAT_ImportRows",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SheetName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    RowNumber = table.Column<int>(type: "integer", nullable: false),
                    SectionName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    ProductName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    NameUrdu = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    PriceIsFormula = table.Column<bool>(type: "boolean", nullable: false),
                    VariantCandidatesJson = table.Column<string>(type: "text", nullable: true),
                    Resolution = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    MatchedProductId = table.Column<Guid>(type: "uuid", nullable: true),
                    AcceptVariants = table.Column<bool>(type: "boolean", nullable: false),
                    Error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_ImportRows", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CAT_ImportRows_CAT_ImportSessions_SessionId",
                        column: x => x.SessionId,
                        principalSchema: "catalog",
                        principalTable: "CAT_ImportSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ImportRows_SessionId_SheetName_RowNumber",
                schema: "catalog",
                table: "CAT_ImportRows",
                columns: new[] { "SessionId", "SheetName", "RowNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ImportSessions_TenantId_StoreId",
                schema: "catalog",
                table: "CAT_ImportSessions",
                columns: new[] { "TenantId", "StoreId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CAT_ImportRows",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "CAT_ImportSessions",
                schema: "catalog");
        }
    }
}
