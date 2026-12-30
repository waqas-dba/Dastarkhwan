using Xunit;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Validation;

namespace CoreKit.Subscription.Tests.Validation;

// Payment-proof URL validation (D-1xx, completion program): the optional
// ProofUrl on SubmitManualPaymentRequest — absent is fine; present must be
// an own-media path or an absolute http/https URL within the 2048 cap, so a
// stored proof can never become a javascript:/data: link in the operator's
// review queue.
public sealed class PaymentProofUrlValidatorTests
{
    private readonly SubmitManualPaymentRequestValidator _validator = new();

    private static SubmitManualPaymentRequest WithProof(string? proofUrl) => new(
        Guid.NewGuid(), "BankTransfer", "REF-123", DateTime.UtcNow, 1500m, null, "key-123", proofUrl,
        SenderName: "Test Sender", SenderMobile: "03001234567");

    [Fact]
    public void No_proof_is_valid()
        => Assert.True(_validator.Validate(WithProof(null)).IsValid);

    [Fact]
    public void Own_media_url_is_valid()
        => Assert.True(_validator.Validate(WithProof(
            "/media/files/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef.jpg")).IsValid);

    [Fact]
    public void Absolute_https_url_is_rejected_B09()
        // B-09: proof must be this tenant's uploaded media, never an
        // external URL the tenant controls.
        => Assert.False(_validator.Validate(WithProof("https://example.com/receipts/abc123.png")).IsValid);

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("receipts/abc.png")]
    [InlineData("ftp://example.com/proof.png")]
    [InlineData("/media/files/../../etc/passwd")]
    public void Non_url_and_wrong_scheme_proofs_are_rejected(string proofUrl)
        => Assert.False(_validator.Validate(WithProof(proofUrl)).IsValid);

    [Fact]
    public void Overlong_proof_is_rejected()
        => Assert.False(_validator.Validate(WithProof("/media/files/" + new string('a', 2100))).IsValid);
}
