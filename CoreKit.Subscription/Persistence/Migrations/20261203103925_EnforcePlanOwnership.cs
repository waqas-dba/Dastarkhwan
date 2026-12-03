using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EnforcePlanOwnership : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SUB_Subscriptions_SUB_PlanVersions_PlanVersionId",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropForeignKey(
                name: "FK_SUB_Subscriptions_SUB_Plans_PlanId",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropIndex(
                name: "IX_SUB_Subscriptions_PlanId",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropIndex(
                name: "IX_SUB_Subscriptions_PlanVersionId",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_SUB_PlanVersions_Plan_Id",
                schema: "subscription",
                table: "SUB_PlanVersions",
                columns: new[] { "PlanId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Subscriptions_PlanId_PlanVersionId",
                schema: "subscription",
                table: "SUB_Subscriptions",
                columns: new[] { "PlanId", "PlanVersionId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Overrides_FeatureKey",
                schema: "subscription",
                table: "SUB_Overrides",
                column: "FeatureKey");

            migrationBuilder.AddForeignKey(
                name: "FK_SUB_Overrides_SUB_Features_FeatureKey",
                schema: "subscription",
                table: "SUB_Overrides",
                column: "FeatureKey",
                principalSchema: "subscription",
                principalTable: "SUB_Features",
                principalColumn: "Key",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SUB_Subscriptions_SUB_PlanVersions_PlanId_PlanVersionId",
                schema: "subscription",
                table: "SUB_Subscriptions",
                columns: new[] { "PlanId", "PlanVersionId" },
                principalSchema: "subscription",
                principalTable: "SUB_PlanVersions",
                principalColumns: new[] { "PlanId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SUB_Overrides_SUB_Features_FeatureKey",
                schema: "subscription",
                table: "SUB_Overrides");

            migrationBuilder.DropForeignKey(
                name: "FK_SUB_Subscriptions_SUB_PlanVersions_PlanId_PlanVersionId",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropIndex(
                name: "IX_SUB_Subscriptions_PlanId_PlanVersionId",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_SUB_PlanVersions_Plan_Id",
                schema: "subscription",
                table: "SUB_PlanVersions");

            migrationBuilder.DropIndex(
                name: "IX_SUB_Overrides_FeatureKey",
                schema: "subscription",
                table: "SUB_Overrides");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Subscriptions_PlanId",
                schema: "subscription",
                table: "SUB_Subscriptions",
                column: "PlanId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Subscriptions_PlanVersionId",
                schema: "subscription",
                table: "SUB_Subscriptions",
                column: "PlanVersionId");

            migrationBuilder.AddForeignKey(
                name: "FK_SUB_Subscriptions_SUB_PlanVersions_PlanVersionId",
                schema: "subscription",
                table: "SUB_Subscriptions",
                column: "PlanVersionId",
                principalSchema: "subscription",
                principalTable: "SUB_PlanVersions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SUB_Subscriptions_SUB_Plans_PlanId",
                schema: "subscription",
                table: "SUB_Subscriptions",
                column: "PlanId",
                principalSchema: "subscription",
                principalTable: "SUB_Plans",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
