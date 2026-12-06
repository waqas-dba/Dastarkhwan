using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "catalog");

            migrationBuilder.CreateTable(
                name: "CAT_AuditLogs",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    EntityType = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    EntityId = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_AuditLogs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CAT_Menus",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    NameUrdu = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DisplayOrder = table.Column<int>(type: "integer", nullable: false),
                    IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    PublishedSnapshotId = table.Column<Guid>(type: "uuid", nullable: true),
                    PublishedVersion = table.Column<int>(type: "integer", nullable: false),
                    PublishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_Menus", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CAT_Products",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    NameUrdu = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    DescriptionUrdu = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ImageUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    BasePrice = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_Products", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CAT_MenuSections",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MenuId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    NameUrdu = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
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
                    table.PrimaryKey("PK_CAT_MenuSections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CAT_MenuSections_CAT_Menus_MenuId",
                        column: x => x.MenuId,
                        principalSchema: "catalog",
                        principalTable: "CAT_Menus",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CAT_MenuItems",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MenuId = table.Column<Guid>(type: "uuid", nullable: false),
                    SectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    DisplayOrder = table.Column<int>(type: "integer", nullable: false),
                    Price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DescriptionUrdu = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    IsAvailable = table.Column<bool>(type: "boolean", nullable: false),
                    DineIn = table.Column<bool>(type: "boolean", nullable: false),
                    Takeaway = table.Column<bool>(type: "boolean", nullable: false),
                    WhatsAppOrdering = table.Column<bool>(type: "boolean", nullable: false),
                    Delivery = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_MenuItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CAT_MenuItems_CAT_MenuSections_SectionId",
                        column: x => x.SectionId,
                        principalSchema: "catalog",
                        principalTable: "CAT_MenuSections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CAT_MenuItems_CAT_Menus_MenuId",
                        column: x => x.MenuId,
                        principalSchema: "catalog",
                        principalTable: "CAT_Menus",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CAT_MenuItems_CAT_Products_ProductId",
                        column: x => x.ProductId,
                        principalSchema: "catalog",
                        principalTable: "CAT_Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_AuditLogs_TenantId_OccurredAtUtc",
                schema: "catalog",
                table: "CAT_AuditLogs",
                columns: new[] { "TenantId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuItems_MenuId_ProductId_SectionId_Unique",
                schema: "catalog",
                table: "CAT_MenuItems",
                columns: new[] { "MenuId", "ProductId", "SectionId" },
                unique: true,
                filter: "\"SectionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuItems_MenuId_ProductId_Unsectioned_Unique",
                schema: "catalog",
                table: "CAT_MenuItems",
                columns: new[] { "MenuId", "ProductId" },
                unique: true,
                filter: "\"SectionId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuItems_MenuId_SectionId_DisplayOrder",
                schema: "catalog",
                table: "CAT_MenuItems",
                columns: new[] { "MenuId", "SectionId", "DisplayOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuItems_ProductId",
                schema: "catalog",
                table: "CAT_MenuItems",
                column: "ProductId");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuItems_SectionId",
                schema: "catalog",
                table: "CAT_MenuItems",
                column: "SectionId");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_Menus_StoreId",
                schema: "catalog",
                table: "CAT_Menus",
                column: "StoreId",
                unique: true,
                filter: "\"IsDefault\"");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_Menus_StoreId_DisplayOrder",
                schema: "catalog",
                table: "CAT_Menus",
                columns: new[] { "StoreId", "DisplayOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_Menus_TenantId_StoreId",
                schema: "catalog",
                table: "CAT_Menus",
                columns: new[] { "TenantId", "StoreId" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuSections_MenuId_DisplayOrder",
                schema: "catalog",
                table: "CAT_MenuSections",
                columns: new[] { "MenuId", "DisplayOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuSections_MenuId_Name",
                schema: "catalog",
                table: "CAT_MenuSections",
                columns: new[] { "MenuId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_Products_StoreId_IsActive",
                schema: "catalog",
                table: "CAT_Products",
                columns: new[] { "StoreId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_Products_TenantId_StoreId",
                schema: "catalog",
                table: "CAT_Products",
                columns: new[] { "TenantId", "StoreId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CAT_AuditLogs",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "CAT_MenuItems",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "CAT_MenuSections",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "CAT_Products",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "CAT_Menus",
                schema: "catalog");
        }
    }
}
