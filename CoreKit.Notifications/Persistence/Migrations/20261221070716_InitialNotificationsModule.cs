using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Notifications.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialNotificationsModule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "notifications");

            migrationBuilder.CreateTable(
                name: "NOT_DeviceRegistrations",
                schema: "notifications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Identifier = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    IdentifierKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PlatformHint = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FirstRegisteredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSeenAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokeReason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NOT_DeviceRegistrations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "NOT_NotificationEvents",
                schema: "notifications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: true),
                    BranchNameSnapshot = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SourceEventId = table.Column<Guid>(type: "uuid", nullable: true),
                    DedupeKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SubjectUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: true),
                    OrderNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NOT_NotificationEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "NOT_NotificationPreferences",
                schema: "notifications",
                columns: table => new
                {
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NOT_NotificationPreferences", x => new { x.Scope, x.TenantId, x.UserId, x.Category });
                });

            migrationBuilder.CreateTable(
                name: "NOT_PushSourceCursors",
                schema: "notifications",
                columns: table => new
                {
                    Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    LastCreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastId = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NOT_PushSourceCursors", x => x.Source);
                });

            migrationBuilder.CreateTable(
                name: "NOT_NotificationEventReads",
                schema: "notifications",
                columns: table => new
                {
                    EventId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReadAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NOT_NotificationEventReads", x => new { x.EventId, x.UserId });
                    table.ForeignKey(
                        name: "FK_NOT_NotificationEventReads_NOT_NotificationEvents_EventId",
                        column: x => x.EventId,
                        principalSchema: "notifications",
                        principalTable: "NOT_NotificationEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "NOT_PushDeliveries",
                schema: "notifications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EventId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceRegistrationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SuppressionReason = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LeaseOwner = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LeaseExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastErrorKind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProviderMessageId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TerminalAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NOT_PushDeliveries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NOT_PushDeliveries_NOT_DeviceRegistrations_DeviceRegistrati~",
                        column: x => x.DeviceRegistrationId,
                        principalSchema: "notifications",
                        principalTable: "NOT_DeviceRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_NOT_PushDeliveries_NOT_NotificationEvents_EventId",
                        column: x => x.EventId,
                        principalSchema: "notifications",
                        principalTable: "NOT_NotificationEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NOT_DeviceRegistrations_Scope_TenantId_UserId_RevokedAtUtc",
                schema: "notifications",
                table: "NOT_DeviceRegistrations",
                columns: new[] { "Scope", "TenantId", "UserId", "RevokedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_NOT_DeviceRegistrations_ActiveIdentifier",
                schema: "notifications",
                table: "NOT_DeviceRegistrations",
                column: "Identifier",
                unique: true,
                filter: "\"RevokedAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_NOT_NotificationEventReads_TenantId_UserId",
                schema: "notifications",
                table: "NOT_NotificationEventReads",
                columns: new[] { "TenantId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "IX_NOT_NotificationEvents_TenantId_CreatedAtUtc",
                schema: "notifications",
                table: "NOT_NotificationEvents",
                columns: new[] { "TenantId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_NOT_NotificationEvents_DedupeKey",
                schema: "notifications",
                table: "NOT_NotificationEvents",
                columns: new[] { "Source", "DedupeKey" },
                unique: true,
                filter: "\"DedupeKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_NOT_NotificationEvents_SourceEvent",
                schema: "notifications",
                table: "NOT_NotificationEvents",
                columns: new[] { "Source", "SourceEventId" },
                unique: true,
                filter: "\"SourceEventId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_NOT_PushDeliveries_DeviceRegistrationId",
                schema: "notifications",
                table: "NOT_PushDeliveries",
                column: "DeviceRegistrationId");

            migrationBuilder.CreateIndex(
                name: "IX_NOT_PushDeliveries_EventId_DeviceRegistrationId",
                schema: "notifications",
                table: "NOT_PushDeliveries",
                columns: new[] { "EventId", "DeviceRegistrationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_NOT_PushDeliveries_Status_NextAttemptAtUtc",
                schema: "notifications",
                table: "NOT_PushDeliveries",
                columns: new[] { "Status", "NextAttemptAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_NOT_PushDeliveries_TenantId_CreatedAtUtc",
                schema: "notifications",
                table: "NOT_PushDeliveries",
                columns: new[] { "TenantId", "CreatedAtUtc" });

            // ---- RLS (D-033 pattern, scope-aware per Lane D F-04):
            // every scoped row carries Scope ('tenant'|'platform')
            // and a non-null TenantId (platform rows use the
            // AccessScope.PlatformId sentinel), so the tenant leg can
            // never match a platform row and vice versa. Policies are
            // not EF-modeled. Named GUC paths: tenant endpoints ride
            // the ambient tenant leg for their own rows; shared-device
            // rebind, platform-plane writes (after the membership
            // check), the dispatch worker and tenant purge enter the
            // system leg with explicit scope/tenant/user predicates.
            foreach (var table in new[]
            {
                "NOT_DeviceRegistrations", "NOT_NotificationEvents",
                "NOT_NotificationEventReads", "NOT_PushDeliveries",
                "NOT_NotificationPreferences",
            })
            {
                migrationBuilder.Sql($"ALTER TABLE notifications.\"{table}\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE notifications.\"{table}\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"CREATE POLICY scope_isolation ON notifications.\"{table}\"\n" +
                    "  FOR ALL\n" +
                    "  USING (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR (\"Scope\" = 'tenant'\n" +
                    "        AND \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid))\n" +
                    "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR (\"Scope\" = 'tenant'\n" +
                    "        AND \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid));");
                migrationBuilder.Sql(
                    $"CREATE POLICY scope_isolation_platform_select ON notifications.\"{table}\"\n" +
                    "  FOR SELECT\n" +
                    "  USING (\"Scope\" = 'platform'\n" +
                    "    AND current_setting('app.platform_scope', true) = 'true');");
            }

            // Scan cursors are worker state, never tenant data:
            // system / platform-admin legs only.
            migrationBuilder.Sql("ALTER TABLE notifications.\"NOT_PushSourceCursors\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE notifications.\"NOT_PushSourceCursors\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY system_only ON notifications.\"NOT_PushSourceCursors\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true')\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true');");

            // App-role grants when the runtime role already exists
            // (the create-app-role.sql script remains the authority
            // on activation day; this keeps a pre-created role
            // working).
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT USAGE ON SCHEMA notifications TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA notifications TO dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NOT_NotificationEventReads",
                schema: "notifications");

            migrationBuilder.DropTable(
                name: "NOT_NotificationPreferences",
                schema: "notifications");

            migrationBuilder.DropTable(
                name: "NOT_PushDeliveries",
                schema: "notifications");

            migrationBuilder.DropTable(
                name: "NOT_PushSourceCursors",
                schema: "notifications");

            migrationBuilder.DropTable(
                name: "NOT_DeviceRegistrations",
                schema: "notifications");

            migrationBuilder.DropTable(
                name: "NOT_NotificationEvents",
                schema: "notifications");
        }
    }
}
