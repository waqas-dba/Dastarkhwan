namespace CoreKit.Store.Contracts;

/// <summary>
/// Pakistani mobile normalization for store/branch WhatsApp numbers
/// (public-ordering program, audit S7): the same accepted spellings and
/// E.164 stored form as Identity's MobileValidator (D-044) and Orders'
/// OrdersPhone — local 03XXXXXXXXX, 923XXXXXXXXX and +923XXXXXXXXX, with
/// spaces/dashes/parentheses/dots as separators, all normalize to +92
/// plus the ten-digit national number. Q-16 (L10-14): one shared
/// implementation (CoreKit.Shared.PhoneNumbers) behind all three.
///
/// Why WhatsApp numbers specifically: the number is not only display
/// data — it is the recipient of the customer's wa.me order handoff
/// (D-138). A number stored as typed ("0300 1234567") silently broke
/// that handoff (the endpoint answered the oracle-free 404). Saving
/// the canonical +92… form makes every newly saved number composable
/// by construction, and the Integration composer runs this same
/// normalization at compose time so a legacy row stored as typed
/// self-heals instead of 404ing until someone re-saves it. That second
/// consumer is why this helper lives in CoreKit.Store.Contracts
/// (the GeoDistance/BranchHoursEvaluator precedent: pure shared logic
/// in Contracts) — Integration references Store.Contracts, never the
/// Store implementation. The plain contact Phone keeps the
/// plausibility rule: it is display data and may legitimately be a
/// landline.
/// </summary>
public static class StoreWhatsAppNumber
{
    /// <summary>
    /// Returns the number normalized to E.164 (+92 + national number),
    /// or null when the input is blank (no number — the branch then
    /// inherits the store's, D-048) or is not a valid Pakistani mobile
    /// in any accepted spelling. Callers that must distinguish "blank"
    /// from "unusable" check blankness themselves first, exactly as
    /// the profile/branch validators do.
    /// Q-16 (L10-14): delegates to the one shared implementation
    /// (CoreKit.Shared.PhoneNumbers); behaviour unchanged.
    /// </summary>
    public static string? Normalize(string? mobile)
        => CoreKit.Shared.PhoneNumbers.Normalize(mobile);
}
