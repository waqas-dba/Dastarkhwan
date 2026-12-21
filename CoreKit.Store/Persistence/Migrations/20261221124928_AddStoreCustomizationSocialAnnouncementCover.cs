using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStoreCustomizationSocialAnnouncementCover : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_StorefrontConfigs_JsonLength",
                schema: "store",
                table: "STO_StorefrontConfigs");

            migrationBuilder.AddColumn<bool>(
                name: "AnnouncementEnabled",
                schema: "store",
                table: "STO_Stores",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "AnnouncementEndsAtUtc",
                schema: "store",
                table: "STO_Stores",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AnnouncementText",
                schema: "store",
                table: "STO_Stores",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FacebookUrl",
                schema: "store",
                table: "STO_Stores",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InstagramUrl",
                schema: "store",
                table: "STO_Stores",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ShowCover",
                schema: "store",
                table: "STO_Stores",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "TiktokUrl",
                schema: "store",
                table: "STO_Stores",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "YoutubeUrl",
                schema: "store",
                table: "STO_Stores",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DraftUpdatedAtUtc",
                schema: "store",
                table: "STO_StorefrontConfigs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviousPublishedJson",
                schema: "store",
                table: "STO_StorefrontConfigs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PublishedAtUtc",
                schema: "store",
                table: "STO_StorefrontConfigs",
                type: "timestamp with time zone",
                nullable: true);

            // Cover visibility moves from the published theme JSON to
            // the store row (Phase 0): carry a published
            // showCover=false across so a hidden cover stays hidden.
            // Additive columns on existing RLS-policied tables — no new
            // table, so no new RLS policy/grant leg.
            migrationBuilder.Sql(
                "UPDATE store.\"STO_Stores\" s SET \"ShowCover\" = false " +
                "FROM store.\"STO_StorefrontConfigs\" c " +
                "WHERE c.\"StoreId\" = s.\"Id\" AND c.\"TenantId\" = s.\"TenantId\" " +
                "AND c.\"PublishedJson\" LIKE '%\"showCover\":false%';");

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_Stores_AnnouncementLength",
                schema: "store",
                table: "STO_Stores",
                sql: "\"AnnouncementText\" IS NULL OR length(\"AnnouncementText\") <= 80");

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_StorefrontConfigs_JsonLength",
                schema: "store",
                table: "STO_StorefrontConfigs",
                sql: "(\"DraftJson\" IS NULL OR length(\"DraftJson\") <= 65536) AND (\"PublishedJson\" IS NULL OR length(\"PublishedJson\") <= 65536) AND (\"PreviousPublishedJson\" IS NULL OR length(\"PreviousPublishedJson\") <= 65536)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_Stores_AnnouncementLength",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_StorefrontConfigs_JsonLength",
                schema: "store",
                table: "STO_StorefrontConfigs");

            migrationBuilder.DropColumn(
                name: "AnnouncementEnabled",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropColumn(
                name: "AnnouncementEndsAtUtc",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropColumn(
                name: "AnnouncementText",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropColumn(
                name: "FacebookUrl",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropColumn(
                name: "InstagramUrl",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropColumn(
                name: "ShowCover",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropColumn(
                name: "TiktokUrl",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropColumn(
                name: "YoutubeUrl",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropColumn(
                name: "DraftUpdatedAtUtc",
                schema: "store",
                table: "STO_StorefrontConfigs");

            migrationBuilder.DropColumn(
                name: "PreviousPublishedJson",
                schema: "store",
                table: "STO_StorefrontConfigs");

            migrationBuilder.DropColumn(
                name: "PublishedAtUtc",
                schema: "store",
                table: "STO_StorefrontConfigs");

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_StorefrontConfigs_JsonLength",
                schema: "store",
                table: "STO_StorefrontConfigs",
                sql: "(\"DraftJson\" IS NULL OR length(\"DraftJson\") <= 65536) AND (\"PublishedJson\" IS NULL OR length(\"PublishedJson\") <= 65536)");
        }
    }
}
