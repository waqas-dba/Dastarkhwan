using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDefaultPlanAndHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PendingChangeKind",
                schema: "subscription",
                table: "SUB_Subscriptions",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SUB_DefaultPlan",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChangedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ChangedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_DefaultPlan", x => x.Id);
                    table.CheckConstraint("CK_SUB_DefaultPlan_Singleton", "\"Id\" = 1");
                    table.ForeignKey(
                        name: "FK_SUB_DefaultPlan_SUB_PlanVersions_PlanVersionId",
                        column: x => x.PlanVersionId,
                        principalSchema: "subscription",
                        principalTable: "SUB_PlanVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SUB_DefaultPlan_SUB_Plans_PlanId",
                        column: x => x.PlanId,
                        principalSchema: "subscription",
                        principalTable: "SUB_Plans",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SUB_DefaultPlanChanges",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OldPlanId = table.Column<Guid>(type: "uuid", nullable: true),
                    OldPlanName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    OldPlanVersionId = table.Column<Guid>(type: "uuid", nullable: true),
                    OldVersionNumber = table.Column<int>(type: "integer", nullable: true),
                    NewPlanId = table.Column<Guid>(type: "uuid", nullable: false),
                    NewPlanName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    NewPlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    NewVersionNumber = table.Column<int>(type: "integer", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ChangedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_DefaultPlanChanges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SUB_DefaultPlanChanges_SUB_PlanVersions_NewPlanVersionId",
                        column: x => x.NewPlanVersionId,
                        principalSchema: "subscription",
                        principalTable: "SUB_PlanVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SUB_DefaultPlanChanges_SUB_Plans_NewPlanId",
                        column: x => x.NewPlanId,
                        principalSchema: "subscription",
                        principalTable: "SUB_Plans",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_DefaultPlan_PlanId",
                schema: "subscription",
                table: "SUB_DefaultPlan",
                column: "PlanId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_DefaultPlan_PlanVersionId",
                schema: "subscription",
                table: "SUB_DefaultPlan",
                column: "PlanVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_DefaultPlanChanges_ChangedAtUtc",
                schema: "subscription",
                table: "SUB_DefaultPlanChanges",
                column: "ChangedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_DefaultPlanChanges_NewPlanId",
                schema: "subscription",
                table: "SUB_DefaultPlanChanges",
                column: "NewPlanId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_DefaultPlanChanges_NewPlanVersionId",
                schema: "subscription",
                table: "SUB_DefaultPlanChanges",
                column: "NewPlanVersionId");
            // RLS (D-175, module-owns-its-policies): split policies in
            // the same migration that creates the tables. The default
            // plan is platform data: SELECT/INSERT/UPDATE/DELETE are
            // system OR platform only — NO tenant leg, so a tenant
            // session can neither read the default (a private default
            // must not leak) nor write it. Auto-assignment reads it
            // inside the onboarding system scope. Service guards
            // remain the primary control; RLS is the database wall.
            // Policied-table count 102 -> 104.
            foreach (var (table, prefix) in new[]
                     {
                         ("SUB_DefaultPlan", "default_plan"),
                         ("SUB_DefaultPlanChanges", "default_plan_changes"),
                     })
            {
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_select ON subscription."{table}"
                      FOR SELECT
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_insert ON subscription."{table}"
                      FOR INSERT
                      WITH CHECK (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_update ON subscription."{table}"
                      FOR UPDATE
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true')
                      WITH CHECK (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_delete ON subscription."{table}"
                      FOR DELETE
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
                // Runtime-role grants (SUB_Agreements precedent).
                migrationBuilder.Sql($@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE ON subscription.""{table}"" TO dastarkhwan_app;
    END IF;
END
$$;");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Defensive down: once a default has been set, dropping
            // these tables would destroy the assignment configuration
            // and its change history — refuse and forward-fix.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_DefaultPlan"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_DefaultPlanChanges"") THEN
        RAISE EXCEPTION 'AddDefaultPlanAndHistory down refused: default plan rows exist';
    END IF;
END
$$;");
            foreach (var (table, prefix) in new[]
                     {
                         ("SUB_DefaultPlan", "default_plan"),
                         ("SUB_DefaultPlanChanges", "default_plan_changes"),
                     })
            {
                foreach (var cmd in new[] { "select", "insert", "update", "delete" })
                    migrationBuilder.Sql(
                        $"DROP POLICY IF EXISTS {prefix}_{cmd} ON subscription.\"{table}\";");
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" NO FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" DISABLE ROW LEVEL SECURITY;");
            }
            migrationBuilder.DropTable(
                name: "SUB_DefaultPlan",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_DefaultPlanChanges",
                schema: "subscription");

            migrationBuilder.DropColumn(
                name: "PendingChangeKind",
                schema: "subscription",
                table: "SUB_Subscriptions");
        }
    }
}
