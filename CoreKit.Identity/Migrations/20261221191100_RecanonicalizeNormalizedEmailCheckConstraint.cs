using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Migrations
{
    /// <summary>
    /// A-1 repair (auth audit 2026-12-22, owner applies): re-run the
    /// 20261212133651 canonicalization idempotently — a row written
    /// outside IdentityNormalizer since then (legacy restore, manual
    /// SQL, future writer bug) is email-unreachable while mobile login
    /// still works — then pin the invariant with a CHECK constraint so
    /// the state cannot recur silently.
    ///
    /// Preflight first: case-variant duplicate accounts (same
    /// upper(btrim(Email)), different stored NormalizedEmail — possible
    /// while a legacy lowercase row existed, because the unique index
    /// is case-sensitive) would make the canonicalize UPDATE violate
    /// the unique index. Fail loud BEFORE touching data, naming the
    /// duplicate count and the owner decision needed; this migration
    /// never merges accounts.
    ///
    /// The constraint is ASCII-scoped (see UserConfiguration):
    /// PostgreSQL upper() follows the database collation, .NET
    /// ToUpperInvariant does not, so non-ASCII emails pass the
    /// constraint and the application normalizer stays the writer of
    /// record for them. trim() is space-only like btrim; the UPDATE
    /// below uses btrim to match 20261212133651 exactly.
    /// </summary>
    public partial class RecanonicalizeNormalizedEmailCheckConstraint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Preflight: refuse, with a clear message and no data
            // touched, while case-variant duplicates exist. Count
            // only — addresses do not belong in migration logs.
            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    duplicate_groups integer;
                BEGIN
                    SELECT count(*) INTO duplicate_groups
                    FROM (
                        SELECT upper(btrim("Email"))
                        FROM identity."Identity_Users"
                        GROUP BY upper(btrim("Email"))
                        HAVING count(*) > 1
                    ) AS duplicates;
                    IF duplicate_groups > 0 THEN
                        RAISE EXCEPTION
                            'RecanonicalizeNormalizedEmailCheckConstraint refused: % case-variant duplicate email group(s) exist in identity."Identity_Users" (same upper(btrim("Email")), different accounts). Resolve which account survives for each address first (owner decision; this migration never merges accounts), e.g. SELECT upper(btrim("Email")), count(*) FROM identity."Identity_Users" GROUP BY 1 HAVING count(*) > 1; then re-run this migration.',
                            duplicate_groups;
                    END IF;
                END $$;
                """);

            // Idempotent re-canonicalization: rows already canonical
            // are untouched, so re-running is a no-op.
            migrationBuilder.Sql(
                """
                UPDATE identity."Identity_Users"
                SET "NormalizedEmail" = upper(btrim("Email"))
                WHERE octet_length("Email") = length("Email")
                  AND "NormalizedEmail" <> upper(btrim("Email"));
                """);

            // Outstanding verification tokens carry a copy of the same
            // value; canonicalize with it (20261212133651 precedent).
            migrationBuilder.Sql(
                """
                UPDATE identity."Identity_EmailVerificationTokens"
                SET "NormalizedEmail" = upper(btrim("NormalizedEmail"))
                WHERE octet_length("NormalizedEmail") = length("NormalizedEmail")
                  AND "NormalizedEmail" <> upper(btrim("NormalizedEmail"));
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Identity_Users_NormalizedEmailCanonical",
                schema: "identity",
                table: "Identity_Users",
                sql: "octet_length(\"Email\") <> length(\"Email\") OR \"NormalizedEmail\" = upper(trim(\"Email\"))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Drops the constraint only. The canonicalized data is NOT
            // reverted: the canonical form is the only correct value
            // and the legacy spelling is recorded nowhere
            // (20261212133651 precedent).
            migrationBuilder.DropCheckConstraint(
                name: "CK_Identity_Users_NormalizedEmailCanonical",
                schema: "identity",
                table: "Identity_Users");
        }
    }
}
