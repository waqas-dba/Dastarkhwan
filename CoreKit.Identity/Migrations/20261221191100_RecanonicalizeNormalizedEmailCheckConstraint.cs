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
    ///
    /// That space-only trim is also why a second preflight runs
    /// first: IdentityNormalizer's .NET Trim() strips tab/newline/
    /// etc. as well as spaces, so an ASCII Email stored with such
    /// edge whitespace can carry a CORRECT NormalizedEmail that
    /// upper(btrim(Email)) would rewrite to include the tab —
    /// corrupting a working account into email-unreachable, with
    /// the space-only check constraint then pinning the wrong
    /// value. Refuse before touching data while such rows exist;
    /// cleaning the stored Email is an owner decision. (The token
    /// UPDATE below needs no such guard: a correct token value has
    /// no edge whitespace at all, so upper(btrim(...)) is the
    /// identity on it and can never corrupt a correct value.)
    /// </summary>
    public partial class RecanonicalizeNormalizedEmailCheckConstraint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Lock first (held to the migration transaction's
            // commit; AddCheckConstraint below takes the same lock
            // anyway) so a row inserted between the preflights and
            // the UPDATEs cannot slip past them.
            migrationBuilder.Sql(
                "LOCK TABLE identity.\"Identity_Users\" IN ACCESS EXCLUSIVE MODE;");

            // Preflight: refuse, with a clear message and no data
            // touched, while an ASCII Email carries leading or
            // trailing non-space whitespace (tab, newline, vertical
            // tab, form feed, carriage return — the full ASCII set
            // .NET Trim() strips; every other .NET-whitespace
            // character is non-ASCII and already out of scope here).
            // btrim("Email") strips spaces only, so it differs from
            // btrim with the full set exactly when such whitespace
            // is present at an edge. Spelling matters: PostgreSQL
            // E'' strings do not recognise a backslash-v escape —
            // it would be taken literally as the letter v and strip
            // v's from addresses — so vertical tab is written as
            // the unicode escape. Count only — addresses do not
            // belong in migration logs.
            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    whitespace_rows integer;
                BEGIN
                    SELECT count(*) INTO whitespace_rows
                    FROM identity."Identity_Users"
                    WHERE octet_length("Email") = length("Email")
                      AND btrim("Email") <> btrim("Email", E' \t\n\u000B\f\r');
                    IF whitespace_rows > 0 THEN
                        RAISE EXCEPTION
                            'RecanonicalizeNormalizedEmailCheckConstraint refused: % account(s) have an ASCII Email with leading/trailing tab/newline/other non-space whitespace in identity."Identity_Users". The space-only trim used here would rewrite a correct NormalizedEmail to include that whitespace and make the account email-unreachable. Clean the stored Email values first (owner decision), then re-run this migration.',
                            whitespace_rows;
                    END IF;
                END $$;
                """);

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
