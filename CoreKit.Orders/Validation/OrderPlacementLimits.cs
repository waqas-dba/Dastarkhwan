namespace CoreKit.Orders.Validation;

/// <summary>
/// S-06 (audit L4-05) request-shape caps shared by the four placement
/// validators, so the boundary values can never diverge between planes.
/// Catalog's resolver enforces the same modifier/code caps on its own
/// surface (CatalogResolver.MaxModifiersPerLine / MaxOrderCodeLength —
/// the per-module copy house pattern, as with MaxOrderLines).
///
/// The idempotency-key floor is an entropy floor, not a format: the key
/// namespace is tenant-wide and shared across the public and staff
/// planes, so a short guessable key ("1") collides across customers
/// (orders.idempotency_conflict denial) and a known key plus known
/// details replays another placement. Every first-party client already
/// mints a UUID (36 chars; the FE fallback is longer), so a 16-char
/// floor changes no normal order. Whitespace/control characters are
/// refused so the stored key is exactly the key the client sent.
/// </summary>
internal static class OrderPlacementLimits
{
    /// <summary>Chosen add-ons per line. Generous for a real dish (the
    /// finding's suggested cap); bounds resolution/fingerprint work a
    /// single line can demand.</summary>
    internal const int MaxModifiersPerLine = 50;

    /// <summary>One public order code ("{version}-{section}.{item}" and
    /// its /v, /m suffixes). Minted codes are far shorter; 64 bounds
    /// parsing work on attacker-supplied strings.</summary>
    internal const int MaxOrderCodeLength = 64;

    internal const int MinIdempotencyKeyLength = 16;
    internal const int MaxIdempotencyKeyLength = 120;

    internal static bool IsValidIdempotencyKey(string? key)
        => key is not null
            && key.Length >= MinIdempotencyKeyLength
            && key.Length <= MaxIdempotencyKeyLength
            && key.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c));
}
