namespace CoreKit.Identity.Tests.Validation;

public sealed class ResetPasswordRequestValidatorTests
{
    private readonly ResetPasswordRequestValidator _validator = new();

    private static ResetPasswordRequest Valid() => new() { Token = "some-token", NewPassword = "ValidPass123!" };

    [Fact]
    public void ValidRequest_Passes() => Assert.True(_validator.Validate(Valid()).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingToken_Fails(string token)
    {
        var request = Valid(); request.Token = token;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(ResetPasswordRequest.Token));
    }

    [Fact]
    public void TokenAtMaxLength_Passes_OverMaxLength_Fails()
    {
        var ok = Valid(); ok.Token = new string('a', ResetPasswordRequestValidator.MaxTokenLength);
        Assert.True(_validator.Validate(ok).IsValid);
        var over = Valid(); over.Token = new string('a', ResetPasswordRequestValidator.MaxTokenLength + 1);
        Assert.False(_validator.Validate(over).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Short1!")]
    public void WeakNewPassword_Fails(string password)
    {
        var request = Valid(); request.NewPassword = password;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(ResetPasswordRequest.NewPassword));
    }

    [Fact]
    public void NewPasswordOverMaxLength_Fails()
    {
        var request = Valid(); request.NewPassword = new string('a', PasswordPolicy.MaxLength + 1);
        Assert.False(_validator.Validate(request).IsValid);
    }
}
