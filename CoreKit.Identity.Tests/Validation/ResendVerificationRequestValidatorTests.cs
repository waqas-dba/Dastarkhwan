namespace CoreKit.Identity.Tests.Validation;

public sealed class ResendVerificationRequestValidatorTests
{
    private readonly ResendVerificationRequestValidator _validator = new();

    [Fact]
    public void ValidEmail_Passes()
        => Assert.True(_validator.Validate(new ResendVerificationRequest { Email = "user@example.com" }).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("not-an-email")]
    public void InvalidEmail_Fails(string email)
    {
        var result = _validator.Validate(new ResendVerificationRequest { Email = email });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(ResendVerificationRequest.Email));
    }
}
