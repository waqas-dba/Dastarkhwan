namespace CoreKit.Identity.Tests.Validation;

public sealed class PlatformAuthRequestValidatorTests
{
    private readonly PlatformAuthRequestValidator _validator = new();

    [Fact]
    public void ValidRequest_Passes()
        => Assert.True(_validator.Validate(new PlatformAuthRequest("user@example.com", "anything")).IsValid);

    [Fact]
    public void ValidRequestWithCode_Passes()
        => Assert.True(_validator.Validate(new PlatformAuthRequest("user@example.com", "anything", "123456")).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("not-an-email")]
    public void InvalidEmail_Fails(string email)
    {
        var result = _validator.Validate(new PlatformAuthRequest(email, "anything"));
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(PlatformAuthRequest.Email));
    }

    [Fact]
    public void MissingPassword_Fails()
    {
        var result = _validator.Validate(new PlatformAuthRequest("user@example.com", ""));
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(PlatformAuthRequest.Password));
    }

    [Fact]
    public void PasswordOverMaxLength_Fails()
        => Assert.False(_validator.Validate(new PlatformAuthRequest("user@example.com", new string('a', PasswordPolicy.MaxLength + 1))).IsValid);
}
