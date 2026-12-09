namespace CoreKit.Identity.Tests.Validation;

/// <summary>Dedicated tests for the D-089 registration validator (Stage 4 closes its
/// "focused test coverage outstanding" note).</summary>
public sealed class RegisterRequestValidatorTests
{
    private readonly RegisterRequestValidator _validator = new();

    private static RegisterRequest Valid() => new()
    {
        Email = "user@example.com",
        Password = "ValidPass123!",
        DisplayName = "Test User",
        Mobile = "03001234567"
    };

    [Fact]
    public void ValidRequest_Passes()
        => Assert.True(_validator.Validate(Valid()).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("not-an-email")]
    [InlineData("user@example")]
    [InlineData("user@.com")]
    public void InvalidEmail_Fails(string email)
    {
        var request = Valid(); request.Email = email;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(RegisterRequest.Email));
    }

    [Fact]
    public void EmailAtMaxLength_Passes_OverMaxLength_Fails()
    {
        // 320 characters exactly: "a" * 308 + "@example.com" (12) = 320.
        var ok = Valid(); ok.Email = new string('a', 308) + "@example.com";
        Assert.True(_validator.Validate(ok).IsValid);
        var tooLong = Valid(); tooLong.Email = new string('a', 309) + "@example.com";
        Assert.False(_validator.Validate(tooLong).IsValid);
    }

    [Theory]
    [InlineData("03001234567")]
    [InlineData("923001234567")]
    [InlineData("+923001234567")]
    public void AcceptedMobileSpellings_Pass(string mobile)
    {
        var request = Valid(); request.Mobile = mobile;
        Assert.True(_validator.Validate(request).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("04235781234")] // landline, not a mobile
    [InlineData("+14155552671")] // foreign number
    public void InvalidMobile_Fails(string mobile)
    {
        var request = Valid(); request.Mobile = mobile;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(RegisterRequest.Mobile));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Short1!")] // under PasswordPolicy.MinLength (10)
    public void WeakPassword_Fails(string password)
    {
        var request = Valid(); request.Password = password;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(RegisterRequest.Password));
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
    public void PasswordAtMinLength_Passes_AtMaxLength_Passes_OverMaxLength_Fails()
    {
        var min = Valid(); min.Password = new string('a', PasswordPolicy.MinLength);
        Assert.True(_validator.Validate(min).IsValid);
        var max = Valid(); max.Password = new string('a', PasswordPolicy.MaxLength);
        Assert.True(_validator.Validate(max).IsValid);
        var over = Valid(); over.Password = new string('a', PasswordPolicy.MaxLength + 1);
        Assert.False(_validator.Validate(over).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingDisplayName_Fails(string name)
    {
        var request = Valid(); request.DisplayName = name;
        var result = _validator.Validate(request);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(RegisterRequest.DisplayName));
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
