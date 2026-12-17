using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <summary>
    /// S-05 (L5-05): scrub pre-fix dine-in idempotency fingerprints.
    /// Before S-05 the QR placement fingerprint canonical string
    /// appended the guest's exact latitude/longitude/accuracy +
    /// location status, so the stored unsalted SHA-256 digest
    /// derivatively retained precise coordinates (brute-forceable
    /// over the small branch-area search space) despite the binding
    /// "precise coordinates not retained" rule. The code fix stops
    /// new digests carrying the fix; this migration overwrites every
    /// existing QR-plane dine-in fingerprint (the only plane that
    /// ever supplied a fix: Channel = Website with a table session)
    /// with a deterministic tombstone digest of the order id alone,
    /// which contains no order details at all. Staff session orders
    /// never carried a fix segment and are untouched.
    ///
    /// Consequences, deliberately accepted: a pre-S-05 QR order can
    /// no longer be replay-matched (its fingerprint is gone), so a
    /// same-key retry answers idempotency_conflict while the session
    /// is open and the oracle not-found after close — never a
    /// duplicate order. Location-bearing replays already stopped
    /// matching when the fingerprint format changed; this extends
    /// that to no-location QR orders in exchange for removing every
    /// coordinate-derived digest, including qr_only orders whose
    /// fix left no snapshot trace to identify them by.
    ///
    /// No model change (format-compatible 64-hex digest in the same
    /// column). Idempotent: the tombstone is deterministic and the
    /// WHERE excludes rows already holding it, so an immediate
    /// re-run after a partial apply updates zero rows. (EF's
    /// migrations history is the guard against re-running it after
    /// new placements — do not apply it manually a second time.)
    /// SET app.is_system first (the 20261216210000 precedent): the
    /// orders tables are FORCE RLS, and a backfill UPDATE without
    /// the system GUC silently touches zero rows. Down is a no-op:
    /// the scrub is irreversible by design.
    /// </summary>
    public partial class ScrubDineInLocationIdempotencyFingerprints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET app.is_system = 'true';");
            migrationBuilder.Sql(
                "UPDATE orders.\"ORD_Orders\" " +
                "SET \"IdempotencyFingerprint\" = " +
                "encode(sha256(convert_to('s05-scrubbed:' || \"Id\"::text, 'UTF8')), 'hex') " +
                "WHERE \"TableSessionId\" IS NOT NULL AND \"Channel\" = 'Website' " +
                "AND \"IdempotencyFingerprint\" <> " +
                "encode(sha256(convert_to('s05-scrubbed:' || \"Id\"::text, 'UTF8')), 'hex');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Irreversible by design: the scrubbed digests carried
            // recoverable precise guest coordinates (S-05/L5-05) and
            // must never be restored.
        }
    }
}
