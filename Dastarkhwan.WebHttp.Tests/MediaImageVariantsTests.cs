using Dastarkhwan.Web.Media;
using SkiaSharp;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Q-15a (L10-05): upload-time WebP variants — widths below the
/// original only, never upscale, undecodable input yields none (the
/// original still serves), and variant names parse strictly.
/// </summary>
public sealed class MediaImageVariantsTests
{
    private static byte[] PngOf(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.DarkGreen);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void Large_image_gets_all_three_webp_variants()
    {
        var variants = MediaImageVariants.Generate(PngOf(1600, 900));
        Assert.Equal(new[] { 320, 640, 1200 }, variants.Select(v => v.Width).ToArray());
        foreach (var (_, bytes) in variants)
            Assert.Equal(MediaKind.WebP, MediaFileValidator.Detect(bytes));
    }

    [Fact]
    public void Small_image_is_never_upscaled()
    {
        Assert.Empty(MediaImageVariants.Generate(PngOf(300, 200)));
        var one = MediaImageVariants.Generate(PngOf(500, 300));
        Assert.Equal(new[] { 320 }, one.Select(v => v.Width).ToArray());
    }

    [Fact]
    public void Undecodable_input_yields_no_variants_and_never_throws()
    {
        Assert.Empty(MediaImageVariants.Generate(new byte[] { 1, 2, 3, 4 }));
        Assert.Empty(MediaImageVariants.Generate(Array.Empty<byte>()));
    }

    [Fact]
    public void Variant_names_round_trip_and_parse_strictly()
    {
        var stem = Guid.NewGuid().ToString("N");
        var name = MediaImageVariants.VariantFileName($"{stem}.jpg", 640);
        Assert.Equal($"{stem}-640.webp", name);
        Assert.True(MediaImageVariants.TryParseVariant(name, out var parsedStem, out var width));
        Assert.Equal(stem, parsedStem);
        Assert.Equal(640, width);

        Assert.False(MediaImageVariants.TryParseVariant($"{stem}-999.webp", out _, out _));
        Assert.False(MediaImageVariants.TryParseVariant($"{stem}.webp", out _, out _));
        Assert.False(MediaImageVariants.TryParseVariant("not-a-guid-320.webp", out _, out _));
        Assert.False(MediaImageVariants.TryParseVariant($"{stem}-320.jpg", out _, out _));
    }
}
