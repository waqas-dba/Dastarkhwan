using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Migrations
{
    /// <inheritdoc />
    public partial class GoogleSignIn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "PasswordHash",
                schema: "identity",
                table: "Identity_Users",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(500)",
                oldMaxLength: 500);

            migrationBuilder.CreateTable(
                name: "Identity_ExternalLogins",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProviderSubject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    EmailAtLink = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    DisplayNameAtLink = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    LinkedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastLoginAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Identity_ExternalLogins", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Identity_ExternalLogins_Identity_Users_UserId",
                        column: x => x.UserId,
                        principalSchema: "identity",
                        principalTable: "Identity_Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Identity_PendingExternalRegistrations",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Intent = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    StateHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    NonceHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    BrowserBindingHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CompletionAttempts = table.Column<int>(type: "integer", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ProviderSubject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    NormalizedEmail = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    EmailVerified = table.Column<bool>(type: "boolean", nullable: false),
                    HostedDomain = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    LinkUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    RememberMe = table.Column<bool>(type: "boolean", nullable: false),
                    ReturnTo = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Identity_PendingExternalRegistrations", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "UX_Identity_ExternalLogins_Provider_Subject",
                schema: "identity",
                table: "Identity_ExternalLogins",
                columns: new[] { "Provider", "ProviderSubject" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Identity_ExternalLogins_User_Provider",
                schema: "identity",
                table: "Identity_ExternalLogins",
                columns: new[] { "UserId", "Provider" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Identity_PendingExternalRegistrations_ExpiresAtUtc",
                schema: "identity",
                table: "Identity_PendingExternalRegistrations",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "UX_Identity_PendingExternalRegistrations_StateHash",
                schema: "identity",
                table: "Identity_PendingExternalRegistrations",
                column: "StateHash",
                unique: true,
                filter: "\"StateHash\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_Identity_PendingExternalRegistrations_TokenHash",
                schema: "identity",
                table: "Identity_PendingExternalRegistrations",
                column: "TokenHash",
                unique: true,
                filter: "\"TokenHash\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_Identity_PendingExternalRegistrations_BrowserBindingHash",
                schema: "identity",
                table: "Identity_PendingExternalRegistrations",
                column: "BrowserBindingHash",
                unique: true,
                filter: "\"BrowserBindingHash\" IS NOT NULL");

            // ---- RLS decision (explicit, D-033 pattern) ----
            // Both tables are global identity (no TenantId), like
            // Identity_Users, BUT they carry provider subjects,
            // email snapshots and pending-flow state, so they do
            // NOT follow the unpolicied-by-design posture: FORCE
            // RLS with a system/platform-only policy (the
            // Identity_PlatformRevokedTokens shape). Every code
            // path that touches them enters the identity system
            // scope (GoogleSignInService, token retention purge),
            // because the flow runs before tenant context exists.
            // Grants are table-scoped, never schema-wide (a
            // schema-wide grant would re-grant audit-table
            // UPDATE/DELETE). Coordinator: re-sequence this
            // migration after the customization/policies migrations
            // land; timestamp must stay after the then-latest.
            foreach (var table in new[]
                     { "Identity_ExternalLogins", "Identity_PendingExternalRegistrations" })
            {
                migrationBuilder.Sql(
                    $"ALTER TABLE identity.\"{table}\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"ALTER TABLE identity.\"{table}\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"CREATE POLICY tenant_isolation ON identity.\"{table}\"\n" +
                    "  FOR ALL\n" +
                    "  USING (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true')\n" +
                    "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true');");
                migrationBuilder.Sql($@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON identity.""{table}"" TO dastarkhwan_app';
    END IF;
END
$$;");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // NOTE: Down re-tightens PasswordHash to NOT NULL with an
            // empty-string default. Only safe before any Google-only
            // account exists; after that, downgrade needs an owner
            // decision for those rows (never silently invent hashes).
            // Policies drop with their tables.
            migrationBuilder.DropTable(
                name: "Identity_ExternalLogins",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "Identity_PendingExternalRegistrations",
                schema: "identity");

            migrationBuilder.AlterColumn<string>(
                name: "PasswordHash",
                schema: "identity",
                table: "Identity_Users",
                type: "character varying(500)",
                maxLength: 500,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "character varying(500)",
                oldMaxLength: 500,
                oldNullable: true);
        }
    }
}
