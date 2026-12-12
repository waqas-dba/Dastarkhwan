using Dastarkhwan.Web.Media;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Upload validation (D-1xx, completion A1): the magic-byte rules are the
/// security core of POST /media/upload — the served type must be what the
/// bytes ARE, never what the client claims. These tests pin accept/reject
/// for every kind, the PDF-only-for-proof rule, the SVG refusal, the size
/// ceiling and the claimed-vs-actual mismatch.
/// </summary>
public sealed class MediaFileValidatorTests
{
    private const long Max = 5L * 1024 * 1024;

    private static readonly byte[] Jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46 };
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };
    private static readonly byte[] WebP =
        { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P' };
    private static readonly byte[] Pdf = { (byte)'%', (byte)'P', (byte)'D', (byte)'F', (byte)'-', (byte)'1', (byte)'.', (byte)'7' };
    private static readonly byte[] Svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray();
    private static readonly byte[] Html = "<html><body>not an image</body></html>"u8.ToArray();

    [Theory]
    [InlineData("store-logo")]
    [InlineData("store-cover")]
    [InlineData("menu-item")]
    [InlineData("payment-proof")]
    public void Real_images_are_accepted_for_every_purpose(string purpose)
    {
        Assert.Equal(MediaKind.Jpeg, MediaFileValidator.Validate(purpose, "image/jpeg", Jpeg, Max).Kind);
        Assert.Equal(MediaKind.Png, MediaFileValidator.Validate(purpose, "image/png", Png, Max).Kind);
        Assert.Equal(MediaKind.WebP, MediaFileValidator.Validate(purpose, "image/webp", WebP, Max).Kind);
    }

    [Fact]
    public void Pdf_is_accepted_only_as_payment_proof()
    {
        Assert.Equal(MediaKind.Pdf, MediaFileValidator.Validate("payment-proof", "application/pdf", Pdf, Max).Kind);
        var logo = MediaFileValidator.Validate("store-logo", "application/pdf", Pdf, Max);
        Assert.False(logo.IsValid);
        Assert.Equal("media.unsupported_type", logo.ErrorCode);
    }

    [Fact]
    public void Svg_is_rejected_even_when_it_claims_to_be_svg()
    {
        var byClaim = MediaFileValidator.Validate("menu-item", "image/svg+xml", Svg, Max);
        Assert.False(byClaim.IsValid);
        Assert.Equal("media.svg_not_allowed", byClaim.ErrorCode);
        // And disguised: SVG bytes under an image claim fail the magic check too.
        var disguised = MediaFileValidator.Validate("menu-item", "image/png", Svg, Max);
        Assert.False(disguised.IsValid);
    }

    [Fact]
    public void Magic_bytes_must_match_the_claimed_type()
    {
        // PNG bytes claiming to be a JPEG: rejected, never silently re-labelled.
        var mismatch = MediaFileValidator.Validate("menu-item", "image/jpeg", Png, Max);
        Assert.False(mismatch.IsValid);
        Assert.Equal("media.type_mismatch", mismatch.ErrorCode);
        // HTML claiming to be a PNG: no known magic at all.
        var html = MediaFileValidator.Validate("menu-item", "image/png", Html, Max);
        Assert.False(html.IsValid);
        Assert.Equal("media.unsupported_type", html.ErrorCode);
    }

    [Fact]
    public void Oversize_and_empty_files_are_rejected()
    {
        var big = new byte[Max + 1];
        Jpeg.CopyTo(big, 0);
        var oversize = MediaFileValidator.Validate("menu-item", "image/jpeg", big, Max);
        Assert.False(oversize.IsValid);
        Assert.Equal("media.file_too_large", oversize.ErrorCode);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, oversize.StatusCode);

        var empty = MediaFileValidator.Validate("menu-item", "image/png", Array.Empty<byte>(), Max);
        Assert.False(empty.IsValid);
        Assert.Equal("media.empty_file", empty.ErrorCode);
    }

    [Fact]
    public void Unknown_purpose_is_rejected()
    {
        var result = MediaFileValidator.Validate("avatar", "image/png", Png, Max);
        Assert.False(result.IsValid);
        Assert.Equal("media.invalid_purpose", result.ErrorCode);
    }

    // Audit T-01/C-A01: every purpose maps to the write permission that
    // owns the surface it feeds; unknown purposes map to null (refused).
    [Theory]
    [InlineData("store-logo", "store.manage")]
    [InlineData("store-cover", "store.manage")]
    [InlineData("menu-item", "catalog.manage")]
    [InlineData("payment-proof", "subscription.payments.submit")]
    public void Purpose_maps_to_its_write_permission(string purpose, string permission)
        => Assert.Equal(permission, MediaFileValidator.RequiredPermissionForPurpose(purpose));

    [Theory]
    [InlineData("avatar")]
    [InlineData("")]
    [InlineData(null)]
    public void Unknown_purpose_has_no_permission(string? purpose)
        => Assert.Null(MediaFileValidator.RequiredPermissionForPurpose(purpose));

    // Review R3 (H-1): private by default — only logo/cover/menu purposes
    // are public; payment-proof and unknown/legacy (null) are private.
    [Theory]
    [InlineData("store-logo", true)]
    [InlineData("store-cover", true)]
    [InlineData("menu-item", true)]
    [InlineData("payment-proof", false)]
    [InlineData("avatar", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_public_purposes_serve_anonymously(string? purpose, bool expected)
        => Assert.Equal(expected, MediaFileValidator.IsPublicPurpose(purpose));
}
