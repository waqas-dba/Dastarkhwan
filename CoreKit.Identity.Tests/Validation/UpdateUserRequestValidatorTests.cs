namespace CoreKit.Identity.Tests.Validation;

public sealed class UpdateUserRequestValidatorTests
{
    private readonly UpdateUserRequestValidator _validator = new();

    [Fact]
    public void EmptyRequest_Passes_AllFieldsOptional()
        => Assert.True(_validator.Validate(new UpdateUserRequest()).IsValid);

    [Fact]
    public void PresentEmail_Fails_EmailIsImmutable()
    {
        var result = _validator.Validate(new UpdateUserRequest { Email = "new@example.com" });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "The email address cannot be changed after account creation.");
    }

    [Fact]
    public void ValidMobile_Passes_InvalidMobile_Fails()
    {
        Assert.True(_validator.Validate(new UpdateUserRequest { Mobile = "03001234567" }).IsValid);
        var result = _validator.Validate(new UpdateUserRequest { Mobile = "12345" });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(UpdateUserRequest.Mobile));
    }

    [Fact]
    public void EmptyDisplayName_Passes_ClearsName()
        => Assert.True(_validator.Validate(new UpdateUserRequest { DisplayName = "" }).IsValid);

    [Fact]
    public void DisplayNameAtMaxLength_Passes_OverMaxLength_Fails()
    {
        Assert.True(_validator.Validate(new UpdateUserRequest { DisplayName = new string('a', DisplayNameValidator.MaxLength) }).IsValid);
        Assert.False(_validator.Validate(new UpdateUserRequest { DisplayName = new string('a', DisplayNameValidator.MaxLength + 1) }).IsValid);
    }

    [Fact]
    public void PresentPassword_ValidPasses_WeakFails()
    {
        Assert.True(_validator.Validate(new UpdateUserRequest { Password = "ValidPass123!" }).IsValid);
        var result = _validator.Validate(new UpdateUserRequest { Password = "Short1!" });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(UpdateUserRequest.Password));
    }
}
