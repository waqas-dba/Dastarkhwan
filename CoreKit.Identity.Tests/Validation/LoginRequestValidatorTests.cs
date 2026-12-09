namespace CoreKit.Identity.Tests.Validation;

public sealed class LoginRequestValidatorTests
{
    private readonly LoginRequestValidator _validator = new();

    [Fact]
    public void ValidEmailLogin_Passes()
        => Assert.True(_validator.Validate(new LoginRequest { Email = "user@example.com", Password = "anything" }).IsValid);

    [Fact]
    public void ValidMobileLogin_Passes()
        => Assert.True(_validator.Validate(new LoginRequest { Email = "03001234567", Password = "anything" }).IsValid);

    [Fact]
    public void ShortPassword_Passes_LoginDoesNotApplyPasswordPolicy()
        => Assert.True(_validator.Validate(new LoginRequest { Email = "user@example.com", Password = "x" }).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-email")]
    [InlineData("12345")]
    public void InvalidIdentifier_Fails(string identifier)
    {
        var result = _validator.Validate(new LoginRequest { Email = identifier, Password = "anything" });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(LoginRequest.Email));
    }

    [Fact]
    public void IdentifierOverMaxLength_Fails()
    {
        var result = _validator.Validate(new LoginRequest { Email = new string('a', 309) + "@example.com", Password = "anything" });
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("")]
    public void MissingPassword_Fails(string password)
    {
        var result = _validator.Validate(new LoginRequest { Email = "user@example.com", Password = password });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(LoginRequest.Password));
    }

    [Fact]
    public void PasswordAtMaxLength_Passes_OverMaxLength_Fails()
    {
        Assert.True(_validator.Validate(new LoginRequest { Email = "user@example.com", Password = new string('a', PasswordPolicy.MaxLength) }).IsValid);
        Assert.False(_validator.Validate(new LoginRequest { Email = "user@example.com", Password = new string('a', PasswordPolicy.MaxLength + 1) }).IsValid);
    }
}
