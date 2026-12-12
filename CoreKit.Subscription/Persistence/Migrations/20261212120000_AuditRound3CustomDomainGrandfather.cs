using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <summary>
    /// Review R3 (H-4): store.custom_domain is a new entitlement key and
    /// resolution fails closed, so a tenant whose domain was already
    /// Active+primary before the key existed would silently lose serving
    /// on deploy. Chosen remedy (safer than adding the key to every
    /// published plan version, which would grant custom domains to every
    /// tenant on those plans — a pricing decision): grandfather exactly
    /// the affected tenants with a per-subscription override
    /// store.custom_domain = true. The override is visible in Plan &amp;
    /// bills / platform overrides and removable by the platform; a later
    /// downgrade re-check still sees usage. An existing explicit override
    /// (even false) is respected — ON CONFLICT DO NOTHING.
    ///
    /// Cross-schema read of store."STO_StoreDomains" is guarded: on a
    /// fresh database Subscription migrates before Store, the table does
    /// not exist yet, and there is nothing to grandfather. The feature
    /// row is created if missing (the entitlement reader drops overrides
    /// whose feature is missing/inactive). UpdatedBy = empty guid marks
    /// migration-created rows for the Down path.
    /// </summary>
    public partial class AuditRound3CustomDomainGrandfather : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // SET LOCAL enters system scope for FORCE RLS (EF migrations
            // run in a transaction on Npgsql by default).
            migrationBuilder.Sql("SET LOCAL app.is_system = 'true';");
            migrationBuilder.Sql(@"
INSERT INTO subscription.""SUB_Features""
    (""Key"", ""Name"", ""Description"", ""Type"", ""Unit"",
     ""PubliclyDisplayed"", ""UnlimitedAllowed"", ""Active"", ""Mandatory"", ""CreatedAtUtc"")
VALUES ('store.custom_domain', 'Custom domain',
        'Allows serving the public storefront on the business''s own verified domain.',
        'Boolean', NULL, true, false, true, false, now())
ON CONFLICT (""Key"") DO UPDATE SET ""Active"" = true;
DO $$
BEGIN
    IF to_regclass('store.""STO_StoreDomains""') IS NOT NULL THEN
        INSERT INTO subscription.""SUB_Overrides""
            (""SubscriptionId"", ""FeatureKey"", ""BooleanValue"",
             ""NumericValue"", ""Unlimited"", ""UpdatedBy"", ""UpdatedAtUtc"")
        SELECT DISTINCT s.""Id"", 'store.custom_domain', true, NULL::numeric, false,
               '00000000-0000-0000-0000-000000000000'::uuid, now()
        FROM subscription.""SUB_Subscriptions"" s
        JOIN store.""STO_StoreDomains"" d
          ON d.""TenantId"" = s.""TenantId""
         AND d.""Status"" = 'Active' AND d.""IsPrimary"" = true
        WHERE s.""Status"" IN ('Pending', 'Trialing', 'Active', 'PastDue', 'Suspended')
        ON CONFLICT (""SubscriptionId"", ""FeatureKey"") DO NOTHING;
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Removes only the migration-created grandfather overrides
            // (empty-guid marker). The feature row stays: plan data may
            // reference it by then, and removing it would break FKs.
            migrationBuilder.Sql("SET LOCAL app.is_system = 'true';");
            migrationBuilder.Sql(@"
DELETE FROM subscription.""SUB_Overrides""
WHERE ""FeatureKey"" = 'store.custom_domain'
  AND ""UpdatedBy"" = '00000000-0000-0000-0000-000000000000'::uuid
  AND ""BooleanValue"" = true;");
        }
    }
}
