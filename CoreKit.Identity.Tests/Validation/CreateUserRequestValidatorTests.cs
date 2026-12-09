namespace CoreKit.Identity.Tests.Validation;

public sealed class CreateUserRequestValidatorTests
{
    private readonly CreateUserRequestValidator _validator = new();

    private static CreateUserRequest Valid() => new()
    {
        Email = "user@example.com",
        Password = "ValidPass123!",
        Mobile = "03001234567",
        DisplayName = "Test User"
    };

    [Fact]
    public void ValidRequest_Passes() => Assert.True(_validator.Validate(Valid()).IsValid);

    [Fact]
    public void NullDisplayName_Passes()
    {
        var request = Valid(); request.DisplayName = null;
        Assert.True(_validator.Validate(request).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-email")]
    public void InvalidEmail_Fails(string email)
    {
        var request = Valid(); request.Email = email;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(CreateUserRequest.Email));
    }

    [Fact]
    public void MissingMobile_FailsWithRequiredMessage()
    {
        var request = Valid(); request.Mobile = "";
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "A mobile number is required.");
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("04235781234")]
    public void InvalidMobile_Fails(string mobile)
    {
        var request = Valid(); request.Mobile = mobile;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(CreateUserRequest.Mobile));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Short1!")]
    public void WeakPassword_Fails(string password)
    {
        var request = Valid(); request.Password = password;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(CreateUserRequest.Password));
    }

    [Fact]
    public void PasswordEqualToEmail_Fails()
    {
        var request = Valid();
        request.Email = "someone@example.com";
        request.Password = "someone@example.com";
        Assert.False(_validator.Validate(request).IsValid);
    }

    [Fact]
    public void DisplayNameAtMaxLength_Passes_OverMaxLength_Fails()
    {
        var ok = Valid(); ok.DisplayName = new string('a', DisplayNameValidator.MaxLength);
        Assert.True(_validator.Validate(ok).IsValid);
        var over = Valid(); over.DisplayName = new string('a', DisplayNameValidator.MaxLength + 1);
        Assert.False(_validator.Validate(over).IsValid);
    }
}
