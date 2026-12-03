using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialSubscription : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "subscription");

            migrationBuilder.CreateTable(
                name: "SUB_AuditLogs",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Operation = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    EntityType = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    EntityId = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_AuditLogs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SUB_Features",
                schema: "subscription",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Unit = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    PubliclyDisplayed = table.Column<bool>(type: "boolean", nullable: false),
                    UnlimitedAllowed = table.Column<bool>(type: "boolean", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_Features", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "SUB_Invoices",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Number = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    OperationKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Purpose = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    IssuedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DueAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PeriodStartUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PeriodEndUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Subtotal = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Total = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Paid = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_Invoices", x => x.Id);
                    table.CheckConstraint("CK_SUB_Invoices_Balance", "\"Total\" >= 0 AND \"Paid\" >= 0 AND \"Paid\" <= \"Total\"");
                });

            migrationBuilder.CreateTable(
                name: "SUB_ManualPayments",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Method = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Reference = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    PaidAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Remarks = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    SubmittedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SubmittedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    VerifiedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    VerifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    VerificationReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_ManualPayments", x => x.Id);
                    table.CheckConstraint("CK_SUB_ManualPayments_Amount", "\"Amount\" > 0");
                });

            migrationBuilder.CreateTable(
                name: "SUB_Plans",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Category = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Visibility = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    DisplayOrder = table.Column<int>(type: "integer", nullable: false),
                    Recommended = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_Plans", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SUB_InvoiceLines",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Description = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Quantity = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    UnitPrice = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_InvoiceLines", x => x.Id);
                    table.CheckConstraint("CK_SUB_InvoiceLines_Amounts", "\"Quantity\" > 0 AND \"UnitPrice\" >= 0 AND \"Amount\" >= 0");
                    table.ForeignKey(
                        name: "FK_SUB_InvoiceLines_SUB_Invoices_InvoiceId",
                        column: x => x.InvoiceId,
                        principalSchema: "subscription",
                        principalTable: "SUB_Invoices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SUB_PlanVersions",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionNumber = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    MonthlyPrice = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    AnnualPrice = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    TrialDays = table.Column<int>(type: "integer", nullable: false),
                    GracePeriodDays = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EffectiveAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PublishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PublishedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_PlanVersions", x => x.Id);
                    table.CheckConstraint("CK_SUB_PlanVersions_Prices", "\"MonthlyPrice\" >= 0 AND \"AnnualPrice\" >= 0");
                    table.ForeignKey(
                        name: "FK_SUB_PlanVersions_SUB_Plans_PlanId",
                        column: x => x.PlanId,
                        principalSchema: "subscription",
                        principalTable: "SUB_Plans",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SUB_PlanEntitlements",
                schema: "subscription",
                columns: table => new
                {
                    PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    FeatureKey = table.Column<string>(type: "character varying(100)", nullable: false),
                    BooleanValue = table.Column<bool>(type: "boolean", nullable: true),
                    NumericValue = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    Unlimited = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_PlanEntitlements", x => new { x.PlanVersionId, x.FeatureKey });
                    table.ForeignKey(
                        name: "FK_SUB_PlanEntitlements_SUB_Features_FeatureKey",
                        column: x => x.FeatureKey,
                        principalSchema: "subscription",
                        principalTable: "SUB_Features",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SUB_PlanEntitlements_SUB_PlanVersions_PlanVersionId",
                        column: x => x.PlanVersionId,
                        principalSchema: "subscription",
                        principalTable: "SUB_PlanVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SUB_Subscriptions",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    BillingCycle = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AgreedPrice = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    PlanNameSnapshot = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    PlanVersionNumber = table.Column<int>(type: "integer", nullable: false),
                    GracePeriodDays = table.Column<int>(type: "integer", nullable: false),
                    TermsReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    StartsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CurrentPeriodStartsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CurrentPeriodEndsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TrialEndsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    GraceEndsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CancelAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CancelledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CancellationReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    PendingPlanVersionId = table.Column<Guid>(type: "uuid", nullable: true),
                    PendingBillingCycle = table.Column<int>(type: "integer", nullable: true),
                    PendingChangeAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_Subscriptions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SUB_Subscriptions_SUB_PlanVersions_PlanVersionId",
                        column: x => x.PlanVersionId,
                        principalSchema: "subscription",
                        principalTable: "SUB_PlanVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SUB_Overrides",
                schema: "subscription",
                columns: table => new
                {
                    SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    FeatureKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    BooleanValue = table.Column<bool>(type: "boolean", nullable: true),
                    NumericValue = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    Unlimited = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_Overrides", x => new { x.SubscriptionId, x.FeatureKey });
                    table.ForeignKey(
                        name: "FK_SUB_Overrides_SUB_Subscriptions_SubscriptionId",
                        column: x => x.SubscriptionId,
                        principalSchema: "subscription",
                        principalTable: "SUB_Subscriptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_AuditLogs_TenantId_OccurredAtUtc",
                schema: "subscription",
                table: "SUB_AuditLogs",
                columns: new[] { "TenantId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_InvoiceLines_InvoiceId",
                schema: "subscription",
                table: "SUB_InvoiceLines",
                column: "InvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Invoices_Number",
                schema: "subscription",
                table: "SUB_Invoices",
                column: "Number",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Invoices_OperationKey",
                schema: "subscription",
                table: "SUB_Invoices",
                column: "OperationKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Invoices_TenantId_IssuedAtUtc",
                schema: "subscription",
                table: "SUB_Invoices",
                columns: new[] { "TenantId", "IssuedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_ManualPayments_InvoiceId",
                schema: "subscription",
                table: "SUB_ManualPayments",
                column: "InvoiceId",
                unique: true,
                filter: "\"Status\" = 'PendingReview'");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_ManualPayments_Status_SubmittedAtUtc",
                schema: "subscription",
                table: "SUB_ManualPayments",
                columns: new[] { "Status", "SubmittedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_ManualPayments_TenantId_IdempotencyKey",
                schema: "subscription",
                table: "SUB_ManualPayments",
                columns: new[] { "TenantId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SUB_PlanEntitlements_FeatureKey",
                schema: "subscription",
                table: "SUB_PlanEntitlements",
                column: "FeatureKey");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Plans_Code",
                schema: "subscription",
                table: "SUB_Plans",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Plans_Status_Visibility_DisplayOrder",
                schema: "subscription",
                table: "SUB_Plans",
                columns: new[] { "Status", "Visibility", "DisplayOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_PlanVersions_PlanId",
                schema: "subscription",
                table: "SUB_PlanVersions",
                column: "PlanId",
                unique: true,
                filter: "\"Status\" = 'Draft'");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_PlanVersions_PlanId_VersionNumber",
                schema: "subscription",
                table: "SUB_PlanVersions",
                columns: new[] { "PlanId", "VersionNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Subscriptions_PlanVersionId",
                schema: "subscription",
                table: "SUB_Subscriptions",
                column: "PlanVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Subscriptions_Status_CurrentPeriodEndsAtUtc",
                schema: "subscription",
                table: "SUB_Subscriptions",
                columns: new[] { "Status", "CurrentPeriodEndsAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Subscriptions_TenantId",
                schema: "subscription",
                table: "SUB_Subscriptions",
                column: "TenantId",
                unique: true,
                filter: "\"Status\" IN ('Pending','Trialing','Active','PastDue','Suspended')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SUB_AuditLogs",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_InvoiceLines",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_ManualPayments",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_Overrides",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_PlanEntitlements",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_Invoices",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_Subscriptions",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_Features",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_PlanVersions",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_Plans",
                schema: "subscription");
        }
    }
}
