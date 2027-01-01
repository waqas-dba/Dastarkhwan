using SkiaSharp;

namespace Dastarkhwan.Web.Media;

/// <summary>
/// Q-15a (L10-05): responsive WebP variants for public storefront
/// images, generated at upload with SkiaSharp (free/MIT, self-hosted —
/// no paid image CDN). The original upload is kept untouched; variants
/// live beside it under the deterministic name "{stem}-{width}.webp"
/// so the frontend can build a srcSet from the stored URL alone, with
/// no schema or DTO change. Only widths SMALLER than the original are
/// generated (never upscale); the serving endpoint falls back to the
/// original bytes for a variant that does not exist (legacy uploads),
/// so a srcSet candidate can never 404.
///
/// Safety: generation runs only for public purposes (logo/cover/menu
/// photo — never payment proofs), decodes with hard dimension/pixel
/// caps against decompression bombs, and any failure leaves the
/// original serving exactly as before (variants are an optimization,
/// never a correctness dependency).
/// </summary>
public static class MediaImageVariants
{
    /// <summary>Variant widths (px) offered to storefront srcSets.</summary>
    public static readonly int[] Widths = { 320, 640, 1200 };

    /// <summary>Decode caps for stored originals; the ".meta.json"
    /// sidecar reader applies the same caps to claimed dimensions,
    /// so a tampered sidecar can never report a size no upload
    /// could have had.</summary>
    public const int MaxDimension = 8000;
    public const long MaxPixels = 40_000_000;
    private const int WebpQuality = 82;

    /// <summary>The variant file name for an original file name at a width.</summary>
    public static string VariantFileName(string fileName, int width)
    {
        var dot = fileName.LastIndexOf('.');
        var stem = dot > 0 ? fileName[..dot] : fileName;
        return $"{stem}-{width}.webp";
    }

    /// <summary>True when the file name is a variant name; outputs the
    /// original stem and the width. Shape is strict: 32-hex GUID stem,
    /// a known width, .webp — anything else is not a variant.</summary>
    public static bool TryParseVariant(string fileName, out string stem, out int width)
    {
        stem = string.Empty;
        width = 0;
        if (!fileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) return false;
        var body = fileName[..^5];
        var dash = body.LastIndexOf('-');
        if (dash <= 0) return false;
        if (!int.TryParse(body[(dash + 1)..], out width) || !Widths.Contains(width)) return false;
        stem = body[..dash];
        return Guid.TryParseExact(stem, "N", out _);
    }

    /// <summary>Media lifecycle: the ORIGINAL must actually decode
    /// within dimension/pixel caps — magic bytes alone let a truncated
    /// or decompression-bomb image be stored and served forever.
    /// Header caps are checked before the full decode.</summary>
    public static bool IsDecodableWithinCaps(byte[] content)
    {
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(content));
            if (codec is null) return false;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0
                || info.Width > MaxDimension || info.Height > MaxDimension
                || (long)info.Width * info.Height > MaxPixels)
                return false;
            using var bitmap = SKBitmap.Decode(codec);
            return bitmap is not null && bitmap.Width == info.Width && bitmap.Height == info.Height;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Pixel dimensions from the image header (for the
    /// ".meta.json" sidecar), or null when undecodable. Header-only:
    /// no full decode.</summary>
    public static (int Width, int Height)? TryGetDimensions(byte[] content)
    {
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(content));
            if (codec is null) return null;
            var info = codec.Info;
            return info.Width > 0 && info.Height > 0
                ? (info.Width, info.Height) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Generates the WebP variants for one uploaded image.
    /// Returns (width, bytes) pairs for every width below the original
    /// width; empty when the image is small, undecodable, or over the
    /// safety caps. Never throws.</summary>
    public static IReadOnlyList<(int Width, byte[] Content)> Generate(byte[] content)
    {
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(content));
            if (codec is null) return Array.Empty<(int, byte[])>();
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0
                || info.Width > MaxDimension || info.Height > MaxDimension
                || (long)info.Width * info.Height > MaxPixels)
                return Array.Empty<(int, byte[])>();

            using var original = SKBitmap.Decode(codec);
            if (original is null) return Array.Empty<(int, byte[])>();

            var variants = new List<(int, byte[])>();
            foreach (var width in Widths)
            {
                if (width >= original.Width) continue;
                var height = Math.Max(1,
                    (int)Math.Round((double)original.Height * width / original.Width));
                using var resized = original.Resize(
                    new SKImageInfo(width, height), SKSamplingOptions.Default);
                if (resized is null) continue;
                using var image = SKImage.FromBitmap(resized);
                using var data = image.Encode(SKEncodedImageFormat.Webp, WebpQuality);
                if (data is null || data.Size == 0) continue;
                variants.Add((width, data.ToArray()));
            }
            return variants;
        }
        catch (Exception)
        {
            // Variants are best-effort: a codec/native failure must never
            // fail the upload — the original serves, and the variant
            // route falls back to it.
            return Array.Empty<(int, byte[])>();
        }
    }
}
