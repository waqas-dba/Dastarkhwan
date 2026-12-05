using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddIdentityAuditLogs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // SEC-4: authentication events were ILogger-only; this is the persisted
            // forensic trail. UserId is deliberately NOT a foreign key — rows must
            // survive user deletion, and unknown-identifier failures have no user.
            migrationBuilder.CreateTable(
                name: "Identity_AuditLogs",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: true),
                    EventType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AttemptedIdentifier = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Identity_AuditLogs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Identity_AuditLogs_CreatedAtUtc",
                schema: "identity",
                table: "Identity_AuditLogs",
                column: "CreatedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_Identity_AuditLogs_UserId_CreatedAtUtc",
                schema: "identity",
                table: "Identity_AuditLogs",
                columns: new[] { "UserId", "CreatedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Identity_AuditLogs",
                schema: "identity");
        }
    }
}
