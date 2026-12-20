using System.Text;
using Dastarkhwan.Web.Media;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// MVP-02 EXIF/GPS stripping on public originals (fixtures carry a
/// GPS-like payload in each format's metadata container) and MVP-03
/// per-tenant quota accounting on the local-disk storage.
/// </summary>
public sealed class MediaMetadataAndQuotaTests
{
    private const string GpsPayload = "GPSLatitude=33.7294 GPSLongitude=73.0931 SECRET-DEVICE";

    private static byte[] ImageOf(SKEncodedImageFormat format, int width = 64, int height = 48)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.DarkGreen);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }

    private static bool Contains(byte[] haystack, string needle)
        => Encoding.ASCII.GetString(haystack).Contains(needle, StringComparison.Ordinal);

    [Fact]
    public void Jpeg_exif_app1_segment_is_stripped_and_image_still_decodes()
    {
        var jpeg = ImageOf(SKEncodedImageFormat.Jpeg);
        // Insert an APP1 Exif segment right after SOI, as a phone camera does.
        var payload = Encoding.ASCII.GetBytes("Exif\0\0" + GpsPayload);
        var segment = new List<byte> { 0xFF, 0xE1, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2) };
        segment.AddRange(payload);
        var withExif = jpeg[..2].Concat(segment).Concat(jpeg[2..]).ToArray();
        Assert.True(Contains(withExif, GpsPayload));

        var cleaned = MediaMetadataStripper.Strip(withExif, MediaKind.Jpeg);

        Assert.NotNull(cleaned);
        Assert.False(Contains(cleaned!, "Exif"));
        Assert.False(Contains(cleaned!, GpsPayload));
        Assert.Equal(MediaKind.Jpeg, MediaFileValidator.Detect(cleaned!));
        using var decoded = SKBitmap.Decode(cleaned);
        Assert.NotNull(decoded);
        Assert.Equal(64, decoded!.Width);
    }

    private static byte[] JpegSegment(byte marker, string payloadText)
    {
        var payload = Encoding.ASCII.GetBytes(payloadText);
        var segment = new List<byte> { 0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2) };
        segment.AddRange(payload);
        return segment.ToArray();
    }

    [Fact]
    public void Jpeg_other_appn_metadata_and_comment_are_stripped_icc_kept()
    {
        var jpeg = ImageOf(SKEncodedImageFormat.Jpeg);
        // APP12 (camera PictureInfo), APP3, COM free-text: all can carry
        // location/device data. APP2 ICC profile is rendering data.
        var withMeta = jpeg[..2]
            .Concat(JpegSegment(0xEC, "Ducky\0" + GpsPayload))
            .Concat(JpegSegment(0xE3, GpsPayload))
            .Concat(JpegSegment(0xFE, GpsPayload))
            .Concat(JpegSegment(0xE2, "ICC_PROFILE\0\x01\x01profile-bytes"))
            .Concat(jpeg[2..]).ToArray();
        Assert.True(Contains(withMeta, GpsPayload));

        var cleaned = MediaMetadataStripper.Strip(withMeta, MediaKind.Jpeg);

        Assert.NotNull(cleaned);
        Assert.False(Contains(cleaned!, GpsPayload));
        Assert.True(Contains(cleaned!, "ICC_PROFILE"));
        using var decoded = SKBitmap.Decode(cleaned);
        Assert.NotNull(decoded);
        Assert.Equal(64, decoded!.Width);
    }

    [Fact]
    public void Jpeg_bytes_trailing_after_eoi_are_dropped()
    {
        var jpeg = ImageOf(SKEncodedImageFormat.Jpeg);
        var withTrailing = jpeg.Concat(Encoding.ASCII.GetBytes(GpsPayload)).ToArray();

        var cleaned = MediaMetadataStripper.Strip(withTrailing, MediaKind.Jpeg);

        Assert.NotNull(cleaned);
        Assert.False(Contains(cleaned!, GpsPayload));
        Assert.True(cleaned!.Length <= jpeg.Length);
        Assert.Equal(0xFF, cleaned[^2]);
        Assert.Equal(0xD9, cleaned[^1]); // ends at EOI, nothing after
        using var decoded = SKBitmap.Decode(cleaned);
        Assert.NotNull(decoded);
    }

    [Fact]
    public void Png_exif_and_text_chunks_are_stripped()
    {
        var png = ImageOf(SKEncodedImageFormat.Png);
        static byte[] Chunk(string type, byte[] data)
        {
            var chunk = new List<byte>();
            chunk.AddRange(BitConverter.GetBytes(data.Length).Reverse());
            chunk.AddRange(Encoding.ASCII.GetBytes(type));
            chunk.AddRange(data);
            chunk.AddRange(new byte[4]); // CRC ignored by the stripper
            return chunk.ToArray();
        }
        // Insert eXIf + tEXt after IHDR (8-byte signature + 25-byte IHDR chunk).
        var withMeta = png[..33]
            .Concat(Chunk("eXIf", Encoding.ASCII.GetBytes(GpsPayload)))
            .Concat(Chunk("tEXt", Encoding.ASCII.GetBytes("Comment\0" + GpsPayload)))
            .Concat(png[33..]).ToArray();
        Assert.True(Contains(withMeta, GpsPayload));

        var cleaned = MediaMetadataStripper.Strip(withMeta, MediaKind.Png);

        Assert.NotNull(cleaned);
        Assert.False(Contains(cleaned!, GpsPayload));
        Assert.Equal(MediaKind.Png, MediaFileValidator.Detect(cleaned!));
        using var decoded = SKBitmap.Decode(cleaned);
        Assert.NotNull(decoded);
    }

    [Fact]
    public void Webp_exif_chunk_is_stripped_and_riff_size_fixed()
    {
        var webp = ImageOf(SKEncodedImageFormat.Webp);
        var payload = Encoding.ASCII.GetBytes(GpsPayload);
        var chunk = new List<byte>();
        chunk.AddRange(Encoding.ASCII.GetBytes("EXIF"));
        chunk.AddRange(BitConverter.GetBytes(payload.Length));
        chunk.AddRange(payload);
        if (payload.Length % 2 == 1) chunk.Add(0);
        var withMeta = webp.Concat(chunk).ToArray();
        BitConverter.GetBytes(withMeta.Length - 8).CopyTo(withMeta, 4);
        Assert.True(Contains(withMeta, GpsPayload));

        var cleaned = MediaMetadataStripper.Strip(withMeta, MediaKind.WebP);

        Assert.NotNull(cleaned);
        Assert.False(Contains(cleaned!, GpsPayload));
        Assert.Equal(cleaned!.Length - 8, BitConverter.ToInt32(cleaned, 4));
        Assert.Equal(MediaKind.WebP, MediaFileValidator.Detect(cleaned));
        using var decoded = SKBitmap.Decode(cleaned);
        Assert.NotNull(decoded);
    }

    [Fact]
    public void Uncleanable_bytes_are_refused_not_passed_through()
    {
        Assert.Null(MediaMetadataStripper.Strip(new byte[] { 0xFF, 0xD8, 0x00 }, MediaKind.Jpeg));
        Assert.Null(MediaMetadataStripper.Strip(new byte[] { 1, 2, 3 }, MediaKind.Png));
        Assert.Null(MediaMetadataStripper.Strip(new byte[] { 1, 2, 3 }, MediaKind.WebP));
        Assert.Null(MediaMetadataStripper.Strip(ImageOf(SKEncodedImageFormat.Jpeg), MediaKind.Pdf));
    }

    [Fact]
    public async Task Tenant_usage_counts_originals_and_variants_not_sidecars()
    {
        var root = Path.Combine(Path.GetTempPath(), "dk-media-quota-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new LocalFileStorage(
                Options.Create(new MediaOptions { StoragePath = root }),
                new TestHostEnvironment(root));
            var scope = Guid.NewGuid().ToString("N");
            Assert.Equal(0, await storage.GetTenantUsageBytesAsync(scope));

            await storage.SaveAsync($"{scope}/a.jpg", new byte[1000], "menu-item");
            await storage.SaveAsync($"{scope}/a-320.webp", new byte[200], "menu-item");
            Assert.Equal(1200, await storage.GetTenantUsageBytesAsync(scope));

            var other = Guid.NewGuid().ToString("N");
            await storage.SaveAsync($"{other}/b.pdf", new byte[500], "payment-proof");
            Assert.Equal(1200, await storage.GetTenantUsageBytesAsync(scope));
            Assert.Equal(500, await storage.GetTenantUsageBytesAsync(other));

            var rootUsage = await storage.GetRootUsageAsync();
            Assert.NotNull(rootUsage);
            Assert.Equal(1700, rootUsage!.TotalBytes);
            Assert.Equal(2, rootUsage.TenantCount);
            Assert.Equal(1200, rootUsage.LargestTenantBytes);

            // A non-scope value is unknown usage, never a path escape.
            Assert.Null(await storage.GetTenantUsageBytesAsync("../etc"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Quota_default_is_500_mb_and_never_unlimited_shaped()
    {
        Assert.Equal(500L * 1024 * 1024, new MediaOptions().TenantQuotaBytes);
    }

    private sealed class TestHostEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
