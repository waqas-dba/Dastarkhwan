using System.Globalization;
using System.Text;

namespace Dastarkhwan.Web.Media;

/// <summary>
/// Centralized media DISPLAY naming (media lifecycle Phase A). The
/// physical storage key stays the unguessable GUID name it always was
/// ("{tenantScope}/{guid}.{ext}") and URLs never change; this generator
/// only produces the human-readable display name stored in the
/// ".meta.json" sidecar and shown in the photo library / used as the
/// download name:
///
///   {tenant-slug}-{purpose}-{descriptive}-{suffix}.{ext}
///   e.g. karachi-biryani-house-product-chicken-biryani-a1b2c3.jpg
///
/// Rules, all enforced server-side:
/// - the tenant slug comes from the store's slug, else the tenant
///   name, else "shop" — never from client input, so a client can
///   never forge another shop's prefix (rename keeps it locked);
/// - slug/descriptive are lowercase ASCII hyphen words (diacritics
///   folded, everything else dropped), slug capped at 40 chars;
/// - descriptive purposes are logo / cover / product / deal /
///   payment-proof; the stored ".purpose" sidecar keeps its existing
///   vocabulary (store-logo / store-cover / menu-item /
///   payment-proof) and stays authoritative for serving/privacy —
///   product vs deal is a display distinction only, resolved from
///   the saved catalog entity (or the caller's draft label);
/// - the extension comes from the actual detected content kind,
///   never from a client-supplied file name;
/// - a short random suffix plus a uniqueness check against the
///   tenant's existing display names prevents collisions; an
///   existing display name is never overwritten/reused silently;
/// - payment-proof names carry no sensitive data: no sender, amount,
///   reference or account facts — only the date.
/// </summary>
public static class MediaFileNameGenerator
{
    public const int MaxSlugLength = 40;
    public const int MaxDescriptiveLength = 60;
    public const int MaxDisplayNameLength = 140;
    public const string FallbackSlug = "shop";

    public const string DescriptiveLogo = "logo";
    public const string DescriptiveCover = "cover";
    public const string DescriptiveProduct = "product";
    public const string DescriptiveDeal = "deal";
    public const string DescriptivePaymentProof = "payment-proof";
    public const string DescriptiveMenuItem = "menu-item";

    /// <summary>The descriptive (display) purpose for a stored
    /// ".purpose" value. Menu-item becomes product or deal when the
    /// entity kind is known; unknown/legacy purposes keep a neutral
    /// "menu-item" display word without changing their private
    /// serving treatment.</summary>
    public static string DescriptivePurposeOf(string? storedPurpose, string? entityKind = null)
        => storedPurpose switch
        {
            MediaFileValidator.PurposeStoreLogo => DescriptiveLogo,
            MediaFileValidator.PurposeStoreCover => DescriptiveCover,
            MediaFileValidator.PurposePaymentProof => DescriptivePaymentProof,
            MediaFileValidator.PurposeMenuItem => entityKind switch
            {
                "deal" => DescriptiveDeal,
                "product" => DescriptiveProduct,
                _ => DescriptiveProduct,
            },
            _ => DescriptiveMenuItem,
        };

    /// <summary>True for a descriptive purpose that may appear in a
    /// display name / metadata sidecar.</summary>
    public static bool IsKnownDescriptivePurpose(string? value)
        => value is DescriptiveLogo or DescriptiveCover or DescriptiveProduct
            or DescriptiveDeal or DescriptivePaymentProof or DescriptiveMenuItem;

    /// <summary>Lowercase ASCII hyphen slug: diacritics folded
    /// (é -> e), letters/digits kept, every other run collapsed to
    /// one hyphen, edges trimmed, capped at
    /// <paramref name="maxLength"/> without a trailing hyphen.
    /// Empty when nothing usable remains.</summary>
    public static string Slugify(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || maxLength <= 0) return string.Empty;
        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var lastWasHyphen = true; // trims leading hyphens
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            var lower = char.ToLowerInvariant(ch);
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(lower);
                lastWasHyphen = false;
            }
            else if (!lastWasHyphen)
            {
                builder.Append('-');
                lastWasHyphen = true;
            }
        }
        var slug = builder.ToString().TrimEnd('-');
        if (slug.Length > maxLength)
            slug = slug[..maxLength].TrimEnd('-');
        return slug;
    }

    /// <summary>The locked tenant prefix: store slug first, then the
    /// tenant name, then "shop". Always non-empty, max 40 chars.</summary>
    public static string TenantSlug(string? storeSlug, string? tenantName)
    {
        var slug = Slugify(storeSlug, MaxSlugLength);
        if (slug.Length > 0) return slug;
        slug = Slugify(tenantName, MaxSlugLength);
        return slug.Length > 0 ? slug : FallbackSlug;
    }

    /// <summary>The locked display-name prefix
    /// "{tenant-slug}-{descriptive-purpose}-", server-supplied in
    /// list/upload/import/rename responses so the client never
    /// reconstructs (or forges) it: rename edits only the words
    /// after this prefix, and the server re-applies it regardless
    /// of what the client sends.</summary>
    public static string LockedPrefix(string tenantSlug, string descriptivePurpose)
    {
        var slug = Slugify(tenantSlug, MaxSlugLength);
        if (slug.Length == 0) slug = FallbackSlug;
        var purpose = IsKnownDescriptivePurpose(descriptivePurpose)
            ? descriptivePurpose : DescriptiveMenuItem;
        return $"{slug}-{purpose}-";
    }

    /// <summary>Sanitizes a descriptive label (entity name or draft
    /// label) into display-name words. Returns empty when nothing
    /// usable remains; the caller substitutes a purpose default.</summary>
    public static string SanitizeDescriptive(string? value)
        => Slugify(value, MaxDescriptiveLength);

    /// <summary>The default descriptive words when no entity/draft
    /// label exists. Payment proofs use only the upload date —
    /// never sender/amount/reference data.</summary>
    public static string DefaultDescriptive(string descriptivePurpose, DateTime uploadedAtUtc)
        => descriptivePurpose switch
        {
            DescriptiveLogo => "shop-logo",
            DescriptiveCover => "shop-cover",
            DescriptiveDeal => "deal-photo",
            DescriptivePaymentProof =>
                "receipt-" + uploadedAtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => "food-photo",
        };

    /// <summary>Builds one display name. <paramref name="extension"/>
    /// must be the content-derived extension (".jpg" etc., dot
    /// included). The suffix is 6 lowercase hex chars from a fresh
    /// GUID unless the caller supplies one (tests / collision
    /// retries).</summary>
    public static string BuildDisplayName(
        string tenantSlug, string descriptivePurpose, string? descriptive,
        string extension, DateTime uploadedAtUtc, string? suffix = null)
    {
        var slug = Slugify(tenantSlug, MaxSlugLength);
        if (slug.Length == 0) slug = FallbackSlug;
        var purpose = IsKnownDescriptivePurpose(descriptivePurpose)
            ? descriptivePurpose : DescriptiveMenuItem;
        var words = SanitizeDescriptive(descriptive);
        if (words.Length == 0) words = DefaultDescriptive(purpose, uploadedAtUtc);
        var tail = SanitizeDescriptive(suffix);
        if (tail.Length == 0) tail = Guid.NewGuid().ToString("N")[..6];
        var ext = extension.StartsWith('.') ? extension.ToLowerInvariant()
            : "." + extension.ToLowerInvariant();
        var name = $"{slug}-{purpose}-{words}-{tail}{ext}";
        if (name.Length <= MaxDisplayNameLength) return name;
        // Over-long only via a long descriptive part: trim the words,
        // never the locked prefix, purpose, suffix or extension.
        var fixedLength = slug.Length + purpose.Length + tail.Length + ext.Length + 3;
        var room = Math.Max(1, MaxDisplayNameLength - fixedLength);
        words = words[..Math.Min(words.Length, room)].TrimEnd('-');
        return $"{slug}-{purpose}-{words}-{tail}{ext}";
    }

    /// <summary>Builds a display name that does not collide with
    /// <paramref name="existingDisplayNames"/> (case-insensitive),
    /// retrying with fresh suffixes. Never returns an existing name;
    /// after bounded retries it widens the suffix instead of
    /// overwriting anything.</summary>
    public static string BuildUniqueDisplayName(
        string tenantSlug, string descriptivePurpose, string? descriptive,
        string extension, DateTime uploadedAtUtc,
        IReadOnlyCollection<string> existingDisplayNames)
    {
        var taken = new HashSet<string>(existingDisplayNames, StringComparer.OrdinalIgnoreCase);
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var candidate = BuildDisplayName(tenantSlug, descriptivePurpose,
                descriptive, extension, uploadedAtUtc);
            if (!taken.Contains(candidate)) return candidate;
        }
        // Practically unreachable (16^6 suffix space): a longer suffix
        // keeps the never-overwrite rule absolute.
        return BuildDisplayName(tenantSlug, descriptivePurpose, descriptive,
            extension, uploadedAtUtc, Guid.NewGuid().ToString("N")[..12]);
    }

    /// <summary>Display name for a legacy file with no (or malformed)
    /// metadata sidecar: tenant-prefixed and purpose-labelled, with
    /// the physical GUID stem's head as the suffix so two legacy
    /// files never share a display name. No bulk rename of legacy
    /// files ever happens — this is computed at read time only.</summary>
    public static string FallbackDisplayName(
        string tenantSlug, string? storedPurpose, string physicalFileName,
        string? descriptivePurpose = null)
    {
        var dot = physicalFileName.LastIndexOf('.');
        var stem = dot > 0 ? physicalFileName[..dot] : physicalFileName;
        var ext = dot > 0 ? physicalFileName[dot..].ToLowerInvariant() : ".jpg";
        if (ext is not (".jpg" or ".png" or ".webp" or ".pdf")) ext = ".jpg";
        var suffix = Slugify(stem, 6);
        if (suffix.Length == 0) suffix = "legacy";
        // A trusted descriptive purpose (product vs deal, legacy
        // menu-item) wins over the stored-purpose default, so the
        // fallback name, the descriptivePurpose field and the
        // lockedPrefix can never disagree.
        return BuildDisplayName(tenantSlug,
            IsKnownDescriptivePurpose(descriptivePurpose)
                ? descriptivePurpose! : DescriptivePurposeOf(storedPurpose),
            "saved-photo", ext, DateTime.UtcNow, suffix);
    }

    /// <summary>
    /// Validates a rename request's descriptive part. The client may
    /// send either the full display name or just descriptive words;
    /// either way the tenant prefix, purpose word and extension are
    /// locked server-side and re-applied here — a client-supplied
    /// prefix is stripped/ignored, never honoured. Returns the new
    /// full display name, or null when the descriptive part is
    /// empty/unusable or carries a mismatched extension.
    /// </summary>
    public static string? BuildRenamedDisplayName(
        string tenantSlug, string descriptivePurpose, string currentDisplayName,
        string? requestedDisplayName, string physicalExtension)
    {
        if (string.IsNullOrWhiteSpace(requestedDisplayName)) return null;
        var requested = requestedDisplayName.Trim();
        // Extension: when the client sends one it must match the
        // physical file's real extension; the stored name always
        // carries the physical extension.
        var ext = physicalExtension.StartsWith('.')
            ? physicalExtension.ToLowerInvariant()
            : "." + physicalExtension.ToLowerInvariant();
        var dot = requested.LastIndexOf('.');
        if (dot > 0)
        {
            var requestedExt = requested[dot..].ToLowerInvariant();
            if (requestedExt is ".jpg" or ".jpeg" or ".png" or ".webp" or ".pdf")
            {
                var normalized = requestedExt == ".jpeg" ? ".jpg" : requestedExt;
                if (normalized != ext) return null;
                requested = requested[..dot];
            }
        }
        var slug = Slugify(tenantSlug, MaxSlugLength);
        if (slug.Length == 0) slug = FallbackSlug;
        var purpose = IsKnownDescriptivePurpose(descriptivePurpose)
            ? descriptivePurpose : DescriptiveMenuItem;
        var words = SanitizeDescriptive(requested);
        // Strip a client-supplied locked prefix/purpose if present —
        // they are re-applied from server facts below, so sending
        // another shop's slug can never take effect. The CURRENT
        // name's own prefix is stripped too: after a shop slug
        // change the displayed name still carries the old slug
        // (TrustedDisplayName preserves it), and sending that full
        // name back must not embed the old prefix in the new one.
        var prefix = LockedPrefix(slug, purpose);
        var currentWords = SanitizeDescriptive(currentDisplayName);
        var currentSegment = currentWords.IndexOf(
            "-" + purpose + "-", StringComparison.Ordinal);
        var currentPrefix = currentSegment > 0
            ? currentWords[..(currentSegment + purpose.Length + 2)]
            : null;
        if (currentPrefix is not null
            && words.StartsWith(currentPrefix, StringComparison.Ordinal))
            words = words[currentPrefix.Length..];
        else if (words.StartsWith(prefix, StringComparison.Ordinal))
            words = words[prefix.Length..];
        else if (words.StartsWith(slug + "-", StringComparison.Ordinal))
            words = words[(slug.Length + 1)..];
        if (words.StartsWith(purpose + "-", StringComparison.Ordinal))
            words = words[(purpose.Length + 1)..];
        // Keep the existing collision suffix when the client kept it;
        // otherwise mint a fresh one. Either way uniqueness against
        // the tenant's other files is checked by the caller.
        var currentSuffix = SuffixOf(currentDisplayName);
        if (currentSuffix is not null
            && words.EndsWith("-" + currentSuffix, StringComparison.Ordinal))
            words = words[..^(currentSuffix.Length + 1)];
        if (words.Length == 0) return null;
        return BuildDisplayName(slug, purpose, words, ext, DateTime.UtcNow,
            currentSuffix ?? Guid.NewGuid().ToString("N")[..6]);
    }

    /// <summary>True only for the exact ASCII shape this generator
    /// produces: lowercase hyphen words plus a known media
    /// extension, bounded length. Anything else in a ".meta.json"
    /// sidecar (quotes, CR/LF, path separators, Unicode, a foreign
    /// extension) is tampered/corrupt and must never reach a list
    /// response or a Content-Disposition header (review M4).</summary>
    public static bool IsSafeDisplayName(string? value)
    {
        if (string.IsNullOrEmpty(value)
            || value.Length > MaxDisplayNameLength) return false;
        var dot = value.LastIndexOf('.');
        if (dot <= 0) return false;
        if (value[dot..] is not (".jpg" or ".png" or ".webp" or ".pdf"))
            return false;
        var stem = value[..dot];
        if (stem.StartsWith('-') || stem.EndsWith('-')
            || stem.Contains("--", StringComparison.Ordinal)) return false;
        return stem.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    }

    /// <summary>The descriptive purpose a sidecar may claim for a
    /// stored purpose. A tampered sidecar claiming e.g. "product"
    /// for a payment proof (or "payment-proof" for a menu photo)
    /// is not trusted: the stored ".purpose" vocabulary governs,
    /// with product/deal the only display split (menu-item) and
    /// the neutral menu-item word for legacy unknown files.</summary>
    public static string TrustedDescriptivePurpose(
        MediaFileMetadata? metadata, string? storedPurpose)
    {
        var claimed = metadata?.DescriptivePurpose;
        var trusted = storedPurpose switch
        {
            MediaFileValidator.PurposeStoreLogo => claimed == DescriptiveLogo,
            MediaFileValidator.PurposeStoreCover => claimed == DescriptiveCover,
            MediaFileValidator.PurposePaymentProof => claimed == DescriptivePaymentProof,
            MediaFileValidator.PurposeMenuItem =>
                claimed is DescriptiveProduct or DescriptiveDeal,
            _ => claimed is DescriptiveMenuItem or DescriptiveProduct
                or DescriptiveDeal,
        };
        return trusted ? claimed! : DescriptivePurposeOf(storedPurpose);
    }

    /// <summary>Sidecar coherence (review M4): the metadata's
    /// display-name extension must match the physical file's real
    /// extension. A sidecar claiming ".png" beside a ".jpg"
    /// original describes some other file — none of its fields
    /// (name, dimensions, upload time) are trusted.</summary>
    public static bool MetadataMatchesPhysical(
        MediaFileMetadata? metadata, string physicalFileName)
    {
        if (metadata is null) return false;
        var claimedDot = metadata.DisplayName.LastIndexOf('.');
        var physicalDot = physicalFileName.LastIndexOf('.');
        return claimedDot > 0 && physicalDot > 0
            && string.Equals(metadata.DisplayName[claimedDot..],
                physicalFileName[physicalDot..],
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The display name a reader may show/download: the
    /// sidecar name ONLY when it is safe-shaped, its extension
    /// matches the physical file, and it carries a slug-shaped
    /// prefix + the trusted descriptive-purpose segment + a
    /// generated-shape suffix. The slug segment is NOT required
    /// to equal the tenant's current slug (slug change): a shop
    /// that renamed its slug keeps its existing display names
    /// instead of every photo silently falling back to
    /// "saved-photo". This trusts no foreign tenant — the file
    /// already lives in this tenant's own directory, the name is
    /// display/download text only (safe ASCII shape, so
    /// Content-Disposition stays sanitized), and a rename
    /// re-applies the current locked prefix server-side.
    /// Anything else gets the computed tenant-prefixed fallback.</summary>
    public static string TrustedDisplayName(
        MediaFileMetadata? metadata, string tenantSlug,
        string? storedPurpose, string physicalFileName)
    {
        var slug = Slugify(tenantSlug, MaxSlugLength);
        if (slug.Length == 0) slug = FallbackSlug;
        var descriptive = TrustedDescriptivePurpose(metadata, storedPurpose);
        var claimed = metadata?.DisplayName;
        if (IsSafeDisplayName(claimed)
            && MetadataMatchesPhysical(metadata, physicalFileName)
            && HasPurposeSegment(claimed!, descriptive)
            && SuffixOf(claimed) is not null)
            return claimed!;
        return FallbackDisplayName(slug, storedPurpose, physicalFileName,
            descriptive);
    }

    /// <summary>True when a safe-shaped name is
    /// "{slug-shaped prefix}-{descriptive purpose}-{words}": the
    /// prefix before the purpose segment is non-empty and within
    /// the slug cap, and descriptive words follow the segment.
    /// The prefix may be a previous slug of this same shop.</summary>
    private static bool HasPurposeSegment(string displayName, string descriptive)
    {
        var dot = displayName.LastIndexOf('.');
        var stem = dot > 0 ? displayName[..dot] : displayName;
        var segment = "-" + descriptive + "-";
        var index = stem.IndexOf(segment, StringComparison.Ordinal);
        return index > 0 && index <= MaxSlugLength
            && index + segment.Length < stem.Length;
    }

    /// <summary>The trailing "-{suffix}" word of a display name, when
    /// it has the generated shape: exactly 6 lowercase hex chars
    /// (12 for the widened collision-retry suffix). A descriptive
    /// word ("biryani") is not a suffix — a sidecar name without
    /// the generated tail is not generator-shaped and falls back.</summary>
    public static string? SuffixOf(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;
        var name = displayName.Trim();
        var dot = name.LastIndexOf('.');
        if (dot > 0) name = name[..dot];
        var dash = name.LastIndexOf('-');
        if (dash <= 0 || dash == name.Length - 1) return null;
        var tail = name[(dash + 1)..];
        return tail.Length is 6 or 12
            && tail.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9')
            ? tail : null;
    }
}
