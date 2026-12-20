using SkiaSharp;

namespace Dastarkhwan.Web.Media;

/// <summary>
/// MVP-02: public media originals must not publish camera metadata.
/// A shop photo taken at home previously served its EXIF block —
/// including GPS coordinates — byte-for-byte at the public URL
/// (variants were re-encoded clean, the original was not).
///
/// Strategy, lossless first: strip the metadata containers in place
/// (JPEG APPn metadata segments + COM + anything trailing after EOI,
/// PNG eXIf/text chunks, WebP EXIF/XMP chunks) and keep the compressed image data
/// untouched, so quality never degrades. The one exception is a
/// non-default EXIF orientation: stripping the tag without applying
/// it would turn the photo sideways, so that image is decoded,
/// rotated upright and re-encoded in the same format instead.
///
/// Private payment proofs NEVER pass through here — the endpoint
/// applies this only to public purposes, and a proof's bytes stay
/// exactly as submitted. Returns null when the bytes cannot be
/// cleaned with certainty; the endpoint then refuses the public
/// upload plainly rather than storing metadata it could not remove
/// (fail-safe, never fail-open).
/// </summary>
public static class MediaMetadataStripper
{
    /// <summary>Cleaned bytes, or null when cleaning cannot be proven.</summary>
    public static byte[]? Strip(byte[] content, MediaKind kind)
    {
        try
        {
            return kind switch
            {
                MediaKind.Jpeg => StripJpeg(content),
                MediaKind.Png => StripPng(content),
                MediaKind.WebP => StripWebP(content),
                _ => null,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- JPEG -------------------------------------------------------

    private static byte[]? StripJpeg(byte[] content)
    {
        if (content.Length < 4 || content[0] != 0xFF || content[1] != 0xD8) return null;

        // Orientation lives in the EXIF we are about to remove: apply it
        // by re-encoding when it is not the default upright orientation.
        var origin = EncodedOriginOf(content);
        if (origin is { } o && o != SKEncodedOrigin.TopLeft)
            return ReencodeUpright(content, SKEncodedImageFormat.Jpeg, o);

        using var output = new MemoryStream(content.Length);
        output.Write(content, 0, 2); // SOI
        var i = 2;
        while (i < content.Length)
        {
            // Markers are FF xx; entropy data only follows SOS and is
            // copied verbatim up to the next real marker (below).
            if (content[i] != 0xFF) return null;
            // Fill bytes: repeated FF before a marker is legal JPEG.
            while (i + 1 < content.Length && content[i + 1] == 0xFF) i++;
            if (i + 1 >= content.Length) return null;
            var marker = content[i + 1];
            if (marker == 0xD9) // EOI: anything trailing after it is dropped
            {
                output.Write(content, i, 2);
                return output.ToArray();
            }
            // Standalone markers carry no length (TEM, RSTn).
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7)
            {
                output.Write(content, i, 2);
                i += 2;
                continue;
            }
            if (i + 4 > content.Length) return null;
            var length = (content[i + 2] << 8) | content[i + 3]; // includes its own 2 bytes
            if (length < 2 || i + 2 + length > content.Length) return null;
            // P2-2: every APPn is a metadata container except the ones
            // rendering depends on, and only with their rendering
            // payload — APP0 JFIF, APP2 ICC colour profile, APP14 Adobe
            // colour-transform flag stay; APP1 EXIF/XMP, APP12 camera
            // PictureInfo, APP13 IPTC, APP2 MP-extension, APP0 JFXX
            // thumbnails and the rest, plus COM free-text, can carry
            // location/device data — drop them all.
            bool PayloadStartsWith(string text)
                => length - 2 >= text.Length
                   && System.Text.Encoding.ASCII.GetString(content, i + 4, text.Length) == text;
            var keepApp = marker switch
            {
                0xE0 => PayloadStartsWith("JFIF\0"),
                0xE2 => PayloadStartsWith("ICC_PROFILE\0"),
                0xEE => PayloadStartsWith("Adobe"),
                _ => false,
            };
            var drop = marker == 0xFE || (marker is >= 0xE0 and <= 0xEF && !keepApp);
            if (!drop) output.Write(content, i, 2 + length);
            i += 2 + length;
            if (marker == 0xDA) // SOS: entropy data follows the header
            {
                // Copy scan data verbatim up to the next real marker:
                // FF00 is an escaped FF, RSTn/TEM are standalone, extra
                // FFs are fill. The marker that ends the scan (EOI, or
                // the next segment in a progressive file) is handled by
                // the outer loop — so bytes appended after EOI never
                // survive, and a scan with no EOI is truncated: refuse.
                var scanStart = i;
                while (i < content.Length)
                {
                    if (content[i] != 0xFF) { i++; continue; }
                    if (i + 1 >= content.Length) return null;
                    var next = content[i + 1];
                    if (next == 0x00 || next == 0x01 || next is >= 0xD0 and <= 0xD7) i += 2;
                    else if (next == 0xFF) i++;
                    else break;
                }
                if (i >= content.Length) return null; // no EOI: truncated
                output.Write(content, scanStart, i - scanStart);
            }
        }
        return null; // never reached EOI: truncated, refuse
    }

    // ---- PNG --------------------------------------------------------

    private static byte[]? StripPng(byte[] content)
    {
        ReadOnlySpan<byte> signature = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        if (content.Length < 8 || !content.AsSpan(0, 8).SequenceEqual(signature)) return null;

        using var output = new MemoryStream(content.Length);
        output.Write(content, 0, 8);
        var i = 8;
        var sawIend = false;
        while (i + 12 <= content.Length)
        {
            var length = (content[i] << 24) | (content[i + 1] << 16) | (content[i + 2] << 8) | content[i + 3];
            if (length < 0 || i + 12 + length > content.Length) return null;
            var type = System.Text.Encoding.ASCII.GetString(content, i + 4, 4);
            // eXIf = EXIF/GPS; tEXt/iTXt/zTXt = free text (GPS, device,
            // software strings hide there). Everything else — IHDR,
            // PLTE, IDAT, tRNS, colour chunks — is rendering data.
            var drop = type is "eXIf" or "tEXt" or "iTXt" or "zTXt";
            if (!drop) output.Write(content, i, 12 + length);
            i += 12 + length;
            if (type == "IEND") { sawIend = true; break; }
        }
        return sawIend ? output.ToArray() : null;
    }

    // ---- WebP -------------------------------------------------------

    private static byte[]? StripWebP(byte[] content)
    {
        if (content.Length < 12
            || System.Text.Encoding.ASCII.GetString(content, 0, 4) != "RIFF"
            || System.Text.Encoding.ASCII.GetString(content, 8, 4) != "WEBP") return null;

        using var output = new MemoryStream(content.Length);
        output.Write(content, 0, 12); // RIFF size patched below
        var i = 12;
        while (i + 8 <= content.Length)
        {
            var type = System.Text.Encoding.ASCII.GetString(content, i, 4);
            var length = BitConverter.ToInt32(content, i + 4);
            if (length < 0 || i + 8 + length > content.Length) return null;
            var padded = length + (length & 1); // chunks are even-aligned
            if (i + 8 + padded > content.Length) return null;
            var drop = type is "EXIF" or "XMP ";
            if (!drop)
            {
                var start = (int)output.Position;
                output.Write(content, i, 8 + padded);
                if (type == "VP8X" && length >= 1)
                {
                    // Clear the EXIF (0x08) and XMP (0x04) feature flags
                    // so decoders do not expect chunks we removed.
                    var bytes = output.GetBuffer();
                    bytes[start + 8] &= unchecked((byte)~(0x08 | 0x04));
                }
            }
            i += 8 + padded;
        }
        if (i != content.Length) return null;
        var result = output.ToArray();
        BitConverter.GetBytes(result.Length - 8).CopyTo(result, 4); // RIFF size
        return result;
    }

    // ---- orientation ------------------------------------------------

    private static SKEncodedOrigin? EncodedOriginOf(byte[] content)
    {
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(content));
            return codec?.EncodedOrigin;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Decode, rotate/flip upright per the EXIF origin, and
    /// re-encode in the same format (metadata-free by construction).
    /// Dimension/pixel caps mirror the variant generator's bomb guard.</summary>
    private static byte[]? ReencodeUpright(byte[] content, SKEncodedImageFormat format, SKEncodedOrigin origin)
    {
        using var codec = SKCodec.Create(new MemoryStream(content));
        if (codec is null) return null;
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0
            || info.Width > 8000 || info.Height > 8000
            || (long)info.Width * info.Height > 40_000_000) return null;
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null) return null;

        var (w, h) = (bitmap.Width, bitmap.Height);
        var swapped = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        using var upright = new SKBitmap(swapped ? h : w, swapped ? w : h);
        using (var canvas = new SKCanvas(upright))
        {
            canvas.SetMatrix(matrix);
            canvas.DrawBitmap(bitmap, 0, 0);
            canvas.Flush();
        }
        using var image = SKImage.FromBitmap(upright);
        using var data = image.Encode(format, 90);
        return data is { Size: > 0 } ? data.ToArray() : null;
    }
}
