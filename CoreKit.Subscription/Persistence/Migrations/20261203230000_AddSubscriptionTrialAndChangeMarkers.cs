using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSubscriptionTrialAndChangeMarkers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PendingChangeRequestedAtUtc",
                schema: "subscription",
                table: "SUB_Subscriptions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "TrialStartedAtUtc",
                schema: "subscription",
                table: "SUB_Subscriptions",
                type: "timestamp with time zone",
                nullable: true);

            // Backfill the durable trial marker for subscriptions whose trial is still
            // visible: TrialEndsAtUtc is set when a trial starts and the subscription's
            // start is when that trial began. Trials that already converted had
            // TrialEndsAtUtc cleared before this column existed (F-01); no row data
            // survives for them, so they cannot be backfilled here.
            migrationBuilder.Sql(
                "UPDATE subscription.\"SUB_Subscriptions\" " +
                "SET \"TrialStartedAtUtc\" = \"StartsAtUtc\" " +
                "WHERE \"TrialEndsAtUtc\" IS NOT NULL AND \"TrialStartedAtUtc\" IS NULL;");

            // Backfill the request time of plan changes already in flight from the audit
            // trail (subscription.plan_change_requested carries the subscription id in
            // "N" format), so an invoice issued before such a change was requested
            // cannot apply it at settlement (F-03). Rows without an audit entry keep
            // NULL and retain the previous settlement behaviour.
            migrationBuilder.Sql(
                "UPDATE subscription.\"SUB_Subscriptions\" s " +
                "SET \"PendingChangeRequestedAtUtc\" = (SELECT MAX(a.\"OccurredAtUtc\") " +
                "FROM subscription.\"SUB_AuditLogs\" a " +
                "WHERE a.\"Operation\" = 'subscription.plan_change_requested' " +
                "AND a.\"EntityId\" = REPLACE(s.\"Id\"::text, '-', '')) " +
                "WHERE s.\"PendingPlanVersionId\" IS NOT NULL AND s.\"PendingChangeRequestedAtUtc\" IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PendingChangeRequestedAtUtc",
                schema: "subscription",
                table: "SUB_Subscriptions");

            migrationBuilder.DropColumn(
                name: "TrialStartedAtUtc",
                schema: "subscription",
                table: "SUB_Subscriptions");
        }
    }
}
