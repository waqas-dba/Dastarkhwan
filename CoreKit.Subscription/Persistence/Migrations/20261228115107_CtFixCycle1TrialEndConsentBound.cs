using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CtFixCycle1TrialEndConsentBound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "TrialEndedAtUtc",
                schema: "subscription",
                table: "SUB_Subscriptions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "DisclosureText",
                schema: "subscription",
                table: "SUB_CommissionDisclosures",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(1000)",
                oldMaxLength: 1000);

            migrationBuilder.AddColumn<string>(
                name: "BranchRatesSnapshot",
                schema: "subscription",
                table: "SUB_CommissionDisclosures",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: false,
                defaultValue: "");

            // CT fix cycle 1 P1-3 backfill: scheduled end while
            // trialling; for already-converted legacy rows the
            // current period start is the best surviving proxy
            // (same value the old derivation used) and freezing it
            // here stops later renewals moving it further.
            migrationBuilder.Sql("""
                UPDATE subscription."SUB_Subscriptions"
                SET "TrialEndedAtUtc" = COALESCE("TrialEndsAtUtc",
                    CASE WHEN "CurrentPeriodStartsAtUtc" > "TrialStartedAtUtc"
                        THEN "CurrentPeriodStartsAtUtc" END)
                WHERE "TrialStartedAtUtc" IS NOT NULL
                    AND "TrialEndedAtUtc" IS NULL;
                """);

            // Dedupe consent rows the old check-then-insert could
            // have stacked, keeping the earliest acknowledgement,
            // before the unique index lands.
            migrationBuilder.Sql("""
                DELETE FROM subscription."SUB_CommissionDisclosures" d
                USING subscription."SUB_CommissionDisclosures" keep
                WHERE d."TenantId" = keep."TenantId"
                    AND d."Kind" = keep."Kind"
                    AND d."DisclosureVersion" = keep."DisclosureVersion"
                    AND d."RatePercent" IS NOT DISTINCT FROM keep."RatePercent"
                    AND d."RateSource" IS NOT DISTINCT FROM keep."RateSource"
                    AND d."SubscriptionId" IS NOT DISTINCT FROM keep."SubscriptionId"
                    AND d."BranchRatesSnapshot" = keep."BranchRatesSnapshot"
                    AND (keep."CreatedAtUtc" < d."CreatedAtUtc"
                        OR (keep."CreatedAtUtc" = d."CreatedAtUtc"
                            AND keep."Id" < d."Id"));
                """);

            // NULLS NOT DISTINCT (PG15+; target PG18) so the
            // missing-rate / no-episode consent dedupes too.
            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX "UX_SUB_CommissionDisclosures_Consent"
                ON subscription."SUB_CommissionDisclosures"
                ("TenantId", "Kind", "DisclosureVersion", "RatePercent",
                 "RateSource", "SubscriptionId", "BranchRatesSnapshot")
                NULLS NOT DISTINCT;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_SUB_CommissionDisclosures_Consent",
                schema: "subscription",
                table: "SUB_CommissionDisclosures");

            migrationBuilder.DropColumn(
                name: "TrialEndedAtUtc",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropColumn(
                name: "BranchRatesSnapshot",
                schema: "subscription",
                table: "SUB_CommissionDisclosures");

            migrationBuilder.AlterColumn<string>(
                name: "DisclosureText",
                schema: "subscription",
                table: "SUB_CommissionDisclosures",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(4000)",
                oldMaxLength: 4000);
        }
    }
}
