namespace CoreKit.Identity.Tests.Validation;

public sealed class ChangePasswordRequestValidatorTests
{
    private readonly ChangePasswordRequestValidator _validator = new();

    private static ChangePasswordRequest Valid() => new()
    {
        CurrentPassword = "CurrentPass123!",
        NewPassword = "BrandNewPass123!"
    };

    [Fact]
    public void ValidRequest_Passes() => Assert.True(_validator.Validate(Valid()).IsValid);

    [Fact]
    public void MissingCurrentPassword_Fails()
    {
        var request = Valid(); request.CurrentPassword = "";
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(ChangePasswordRequest.CurrentPassword));
    }

    [Fact]
    public void CurrentPasswordOverMaxLength_Fails()
    {
        var request = Valid(); request.CurrentPassword = new string('a', PasswordPolicy.MaxLength + 1);
        Assert.False(_validator.Validate(request).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Short1!")]
    public void WeakNewPassword_Fails(string password)
    {
        var request = Valid(); request.NewPassword = password;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(ChangePasswordRequest.NewPassword));
    }

    [Fact]
    public void NewPasswordEqualToCurrent_Fails()
    {
        var request = Valid(); request.NewPassword = request.CurrentPassword;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "The new password must be different from the current one.");
    }
}
