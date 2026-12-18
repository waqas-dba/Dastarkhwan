using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Migrations
{
    /// <summary>Bilingual tutorials Phase B (2026-12-18): per-account
    /// tutorial language/welcome state + per-tutorial progress, Identity-
    /// owned (design 04 §3). Additive only, no backfill — rows are created
    /// lazily on first write, and no row means welcome unseen. RLS
    /// classification: UNPOLICIED BY DESIGN, like Identity_Users — global
    /// identity with no tenant leg (welcome precedes tenant creation and
    /// must survive tenant switch); protection is app-layer sub-claim
    /// scoping, inventoried in the StartupComposition probe (14th/15th
    /// unpolicied tables; policied stays 75). FK cascade removes rows with
    /// the account.</summary>
    public partial class AddUserTutorialState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Identity_UserTutorialProgress",
                schema: "identity",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TutorialKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CurrentStep = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastViewedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Identity_UserTutorialProgress", x => new { x.UserId, x.TutorialKey });
                    table.CheckConstraint("CK_Identity_UserTutorialProgress_CurrentStep", "\"CurrentStep\" >= 0 AND \"CurrentStep\" <= 200");
                    table.ForeignKey(
                        name: "FK_Identity_UserTutorialProgress_Identity_Users_UserId",
                        column: x => x.UserId,
                        principalSchema: "identity",
                        principalTable: "Identity_Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Identity_UserTutorialStates",
                schema: "identity",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Language = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    WelcomeState = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "unseen"),
                    WelcomeRemindAfterUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WelcomeUpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Identity_UserTutorialStates", x => x.UserId);
                    table.CheckConstraint("CK_Identity_UserTutorialStates_Language", "\"Language\" IS NULL OR \"Language\" IN ('en', 'ur')");
                    table.CheckConstraint("CK_Identity_UserTutorialStates_WelcomeState", "\"WelcomeState\" IN ('unseen', 'remind', 'dismissed')");
                    table.ForeignKey(
                        name: "FK_Identity_UserTutorialStates_Identity_Users_UserId",
                        column: x => x.UserId,
                        principalSchema: "identity",
                        principalTable: "Identity_Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Runtime-role grants (email-outbox precedent): default
            // privileges cover them when the role script ran first; these
            // guarded grants cover the opposite order.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON identity.""Identity_UserTutorialStates"" TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON identity.""Identity_UserTutorialProgress"" TO dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Identity_UserTutorialProgress",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "Identity_UserTutorialStates",
                schema: "identity");
        }
    }
}
