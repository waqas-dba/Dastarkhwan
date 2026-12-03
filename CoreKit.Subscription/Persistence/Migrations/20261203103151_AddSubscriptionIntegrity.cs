using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSubscriptionIntegrity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ConcurrencyStamp",
                schema: "subscription",
                table: "SUB_PlanVersions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "ConcurrencyStamp",
                schema: "subscription",
                table: "SUB_ManualPayments",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "ConcurrencyStamp",
                schema: "subscription",
                table: "SUB_Invoices",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddUniqueConstraint(
                name: "AK_SUB_Subscriptions_Tenant_Id",
                schema: "subscription",
                table: "SUB_Subscriptions",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_SUB_Invoices_Tenant_Id",
                schema: "subscription",
                table: "SUB_Invoices",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Subscriptions_PlanId",
                schema: "subscription",
                table: "SUB_Subscriptions",
                column: "PlanId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_ManualPayments_TenantId_InvoiceId",
                schema: "subscription",
                table: "SUB_ManualPayments",
                columns: new[] { "TenantId", "InvoiceId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Invoices_TenantId_SubscriptionId",
                schema: "subscription",
                table: "SUB_Invoices",
                columns: new[] { "TenantId", "SubscriptionId" });

            migrationBuilder.AddForeignKey(
                name: "FK_SUB_Invoices_SUB_Subscriptions_TenantId_SubscriptionId",
                schema: "subscription",
                table: "SUB_Invoices",
                columns: new[] { "TenantId", "SubscriptionId" },
                principalSchema: "subscription",
                principalTable: "SUB_Subscriptions",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SUB_ManualPayments_SUB_Invoices_TenantId_InvoiceId",
                schema: "subscription",
                table: "SUB_ManualPayments",
                columns: new[] { "TenantId", "InvoiceId" },
                principalSchema: "subscription",
                principalTable: "SUB_Invoices",
                principalColumns: new[] { "TenantId", "Id" },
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

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SUB_Invoices_SUB_Subscriptions_TenantId_SubscriptionId",
                schema: "subscription",
                table: "SUB_Invoices");

            migrationBuilder.DropForeignKey(
                name: "FK_SUB_ManualPayments_SUB_Invoices_TenantId_InvoiceId",
                schema: "subscription",
                table: "SUB_ManualPayments");

            migrationBuilder.DropForeignKey(
                name: "FK_SUB_Subscriptions_SUB_Plans_PlanId",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_SUB_Subscriptions_Tenant_Id",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropIndex(
                name: "IX_SUB_Subscriptions_PlanId",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropIndex(
                name: "IX_SUB_ManualPayments_TenantId_InvoiceId",
                schema: "subscription",
                table: "SUB_ManualPayments");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_SUB_Invoices_Tenant_Id",
                schema: "subscription",
                table: "SUB_Invoices");

            migrationBuilder.DropIndex(
                name: "IX_SUB_Invoices_TenantId_SubscriptionId",
                schema: "subscription",
                table: "SUB_Invoices");

            migrationBuilder.DropColumn(
                name: "ConcurrencyStamp",
                schema: "subscription",
                table: "SUB_PlanVersions");

            migrationBuilder.DropColumn(
                name: "ConcurrencyStamp",
                schema: "subscription",
                table: "SUB_ManualPayments");

            migrationBuilder.DropColumn(
                name: "ConcurrencyStamp",
                schema: "subscription",
                table: "SUB_Invoices");
        }
    }
}
