namespace CoreKit.Identity.Tests.Validation;

public sealed class RefreshTokenRequestValidatorTests
{
    private readonly RefreshTokenRequestValidator _validator = new();

    [Fact]
    public void ValidToken_Passes()
        => Assert.True(_validator.Validate(new RefreshTokenRequest { RefreshToken = "some-token" }).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingToken_Fails(string token)
    {
        var result = _validator.Validate(new RefreshTokenRequest { RefreshToken = token });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(RefreshTokenRequest.RefreshToken));
    }
}
