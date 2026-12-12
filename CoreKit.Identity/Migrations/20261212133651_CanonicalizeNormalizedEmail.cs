using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Migrations
{
    /// <summary>
    /// Data-only self-healing standardization (no model change): legacy rows
    /// can carry a non-canonical NormalizedEmail (e.g. lowercase, from before
    /// IdentityNormalizer became the single writer). Login resolves an email
    /// identifier as upper(trim(email)) (D-044), so such a row is unreachable
    /// by email while mobile login still works. Rewrite every row to the
    /// canonical form IdentityNormalizer.NormalizeEmail produces, derived
    /// from the stored Email itself. Idempotent: rows already canonical are
    /// untouched, so re-running is a no-op. If two accounts differ only by
    /// email case, the unique index refuses the update and the migration
    /// fails loudly instead of silently merging accounts.
    /// Outstanding email-verification tokens carry a copy of the same value
    /// and are canonicalized with it, so a pending confirmation link issued
    /// against a legacy row keeps matching its user.
    /// </summary>
    public partial class CanonicalizeNormalizedEmail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE identity."Identity_Users"
                SET "NormalizedEmail" = upper(btrim("Email"))
                WHERE "NormalizedEmail" <> upper(btrim("Email"));
                """);

            migrationBuilder.Sql(
                """
                UPDATE identity."Identity_EmailVerificationTokens"
                SET "NormalizedEmail" = upper(btrim("NormalizedEmail"))
                WHERE "NormalizedEmail" <> upper(btrim("NormalizedEmail"));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // No-op by design: the canonical (upper, trimmed) form is the
            // only correct value; the legacy spelling it replaced is not
            // recorded anywhere and restoring it would re-break email login.
        }
    }
}
