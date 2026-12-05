using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// ST-08 (D-052): branch sections, tables and table QR codes —
    /// STO_BranchSections (dumb labels: name + display order + active flag,
    /// name unique per branch), STO_BranchTables (furniture: optional section
    /// grouping, name unique among ACTIVE tables via the partial index) and
    /// STO_BranchTableQrs (hash-only token identity: UNIQUE(TokenHash) is the
    /// validation hot path; the partial unique (TableId) WHERE Active makes one
    /// live code per table structural). All three are grandchild tables of
    /// STO_Branches with no TenantId and no tenant filter — reached through the
    /// filtered branch (STR-SEC-004); QR validation establishes tenancy from
    /// the token's chain instead. The model differ was verified against the
    /// runtime model when this migration was written: exactly three CreateTable
    /// and eight CreateIndex operations (the eighth index is EF's FK index on
    /// STO_BranchTables.SectionId). Note for the D-033 RLS gate package: all
    /// three tables carry no TenantId and will need EXISTS-over-parent
    /// policies like SUB_InvoiceLines.
    /// </summary>
    public partial class AddBranchSectionsTablesQrs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "STO_BranchSections",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    DisplayOrder = table.Column<int>(type: "integer", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_BranchSections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_STO_BranchSections_STO_Branches_BranchId",
                        column: x => x.BranchId,
                        principalSchema: "store",
                        principalTable: "STO_Branches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "STO_BranchTables",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    SectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Capacity = table.Column<int>(type: "integer", nullable: true),
                    Notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_BranchTables", x => x.Id);
                    table.CheckConstraint("CK_STO_BranchTables_CapacityPositive", "\"Capacity\" IS NULL OR \"Capacity\" >= 1");
                    table.ForeignKey(
                        name: "FK_STO_BranchTables_STO_BranchSections_SectionId",
                        column: x => x.SectionId,
                        principalSchema: "store",
                        principalTable: "STO_BranchSections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_STO_BranchTables_STO_Branches_BranchId",
                        column: x => x.BranchId,
                        principalSchema: "store",
                        principalTable: "STO_Branches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "STO_BranchTableQrs",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TableId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevocationReason = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_BranchTableQrs", x => x.Id);
                    table.CheckConstraint("CK_STO_BranchTableQrs_Status", "\"Status\" IN ('Active','Revoked')");
                    table.CheckConstraint("CK_STO_BranchTableQrs_TokenHashLength", "length(\"TokenHash\") = 64");
                    table.ForeignKey(
                        name: "FK_STO_BranchTableQrs_STO_BranchTables_TableId",
                        column: x => x.TableId,
                        principalSchema: "store",
                        principalTable: "STO_BranchTables",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchSections_BranchId_Name",
                schema: "store",
                table: "STO_BranchSections",
                columns: new[] { "BranchId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchTableQrs_BranchId",
                schema: "store",
                table: "STO_BranchTableQrs",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchTableQrs_TableId",
                schema: "store",
                table: "STO_BranchTableQrs",
                column: "TableId",
                unique: true,
                filter: "\"Status\" = 'Active'");

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchTableQrs_TokenHash",
                schema: "store",
                table: "STO_BranchTableQrs",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchTables_BranchId_IsActive",
                schema: "store",
                table: "STO_BranchTables",
                columns: new[] { "BranchId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchTables_BranchId_Name",
                schema: "store",
                table: "STO_BranchTables",
                columns: new[] { "BranchId", "Name" },
                unique: true,
                filter: "\"IsActive\"");

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchTables_BranchId_SectionId",
                schema: "store",
                table: "STO_BranchTables",
                columns: new[] { "BranchId", "SectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchTables_SectionId",
                schema: "store",
                table: "STO_BranchTables",
                column: "SectionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "STO_BranchTableQrs",
                schema: "store");

            migrationBuilder.DropTable(
                name: "STO_BranchTables",
                schema: "store");

            migrationBuilder.DropTable(
                name: "STO_BranchSections",
                schema: "store");
        }
    }
}
