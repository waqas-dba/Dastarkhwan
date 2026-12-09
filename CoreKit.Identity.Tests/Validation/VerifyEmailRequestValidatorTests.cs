namespace CoreKit.Identity.Tests.Validation;

public sealed class VerifyEmailRequestValidatorTests
{
    private readonly VerifyEmailRequestValidator _validator = new();

    [Fact]
    public void ValidToken_Passes()
        => Assert.True(_validator.Validate(new VerifyEmailRequest { Token = "some-token" }).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingToken_Fails(string token)
    {
        var result = _validator.Validate(new VerifyEmailRequest { Token = token });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(VerifyEmailRequest.Token));
    }

    [Fact]
    public void TokenAtMaxLength_Passes_OverMaxLength_Fails()
    {
        Assert.True(_validator.Validate(new VerifyEmailRequest { Token = new string('a', VerifyEmailRequestValidator.MaxTokenLength) }).IsValid);
        Assert.False(_validator.Validate(new VerifyEmailRequest { Token = new string('a', VerifyEmailRequestValidator.MaxTokenLength + 1) }).IsValid);
    }
}
