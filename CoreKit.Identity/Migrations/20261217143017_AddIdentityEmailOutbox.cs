using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Migrations
{
    /// <summary>Durable identity email outbox (2026-12-17). RLS
    /// classification: UNPOLICIED BY DESIGN, like Identity_OutboxMessages —
    /// global identity, written/drained pre-auth with no tenant GUC;
    /// payload is AES-GCM ciphertext at rest. Inventoried in the
    /// StartupComposition probe (13th unpolicied table; policied stays
    /// 74 with ORD_OrderSuspiciousReviews + SUB_MoneyCorrections +
    /// SUB_TenantAlertReads).</summary>
    public partial class AddIdentityEmailOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Identity_EmailOutboxMessages",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    PayloadCiphertext = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    TokenExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LeaseOwner = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    LeaseExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DeadLetteredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Identity_EmailOutboxMessages", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Identity_EmailOutboxMessages_CreatedAt",
                schema: "identity",
                table: "Identity_EmailOutboxMessages",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Identity_EmailOutboxMessages_Status_NextAttemptAt",
                schema: "identity",
                table: "Identity_EmailOutboxMessages",
                columns: new[] { "Status", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Identity_EmailOutboxMessages_UserId",
                schema: "identity",
                table: "Identity_EmailOutboxMessages",
                column: "UserId");
            // Runtime-role grant (zones/boundary precedent): default
            // privileges cover it when the role script ran first; this
            // guarded grant covers the opposite order.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON identity.""Identity_EmailOutboxMessages"" TO dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Identity_EmailOutboxMessages",
                schema: "identity");
        }
    }
}
