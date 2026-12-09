using CoreKit.Tenant.Validation;
using Xunit;

namespace CoreKit.Tenant.Tests.Validation;

// Validator unit tests for the Tenant request shapes (FluentValidation
// Stage 4). The limits asserted here are the ones lifted verbatim from
// TenantValidation and TenantSettingsService (tenant name 200, reason
// 500, setting key 100, setting value 4000, the service's key pattern) —
// never invented. Ownership, membership and transition rules stay in
// the services by design.
public sealed class TenantRequestValidatorTests
{
    private readonly CreateTenantRequestValidator _create = new();
    private readonly UpdateTenantRequestValidator _update = new();
    private readonly ChangeTenantStatusRequestValidator _changeStatus = new();
    private readonly SetTenantSettingsRequestValidator _setSettings = new();
    private readonly AddTenantMemberRequestValidator _addMember = new();
    private readonly SetTenantOwnerRequestValidator _setOwner = new();

    [Fact]
    public void Create_Valid_Passes()
        => Assert.True(_create.Validate(new CreateTenantRequest
        {
            Name = "Acme Foods",
            OwnerUserId = Guid.NewGuid()
        }).IsValid);

    [Fact]
    public void Create_NoOwner_Passes()
        => Assert.True(_create.Validate(new CreateTenantRequest { Name = "Acme Foods" }).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_NameMissing_Fails(string name)
    {
        var result = _create.Validate(new CreateTenantRequest { Name = name });
        Assert.False(result.IsValid);
        Assert.Equal("A tenant name is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Create_NameLengthBoundary_200Passes_201Fails()
    {
        Assert.True(_create.Validate(new CreateTenantRequest { Name = new string('a', 200) }).IsValid);
        var over = _create.Validate(new CreateTenantRequest { Name = new string('a', 201) });
        Assert.False(over.IsValid);
        Assert.Equal("The tenant name is too long (max 200 characters).", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Create_EmptyOwnerUserId_Fails()
    {
        var result = _create.Validate(new CreateTenantRequest
        {
            Name = "Acme Foods",
            OwnerUserId = Guid.Empty
        });
        Assert.False(result.IsValid);
        Assert.Equal("The owner user id is not valid.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Update_AbsentName_Passes_PresentWhitespaceName_Fails()
    {
        Assert.True(_update.Validate(new UpdateTenantRequest()).IsValid);
        var result = _update.Validate(new UpdateTenantRequest { Name = " " });
        Assert.False(result.IsValid);
        Assert.Equal("A tenant name is required.", result.Errors[0].ErrorMessage);
        Assert.False(_update.Validate(new UpdateTenantRequest { Name = new string('a', 201) }).IsValid);
    }

    [Fact]
    public void ChangeStatus_ReasonBoundaries()
    {
        Assert.True(_changeStatus.Validate(new ChangeTenantStatusRequest()).IsValid);
        Assert.True(_changeStatus.Validate(new ChangeTenantStatusRequest { Reason = "   " }).IsValid);
        Assert.True(_changeStatus.Validate(new ChangeTenantStatusRequest { Reason = new string('a', 500) }).IsValid);
        var over = _changeStatus.Validate(new ChangeTenantStatusRequest { Reason = new string('a', 501) });
        Assert.False(over.IsValid);
        Assert.Equal("The reason is too long (max 500 characters).", over.Errors[0].ErrorMessage);
    }

    private static SetTenantSettingsRequest Settings(params (string Key, string Value)[] entries)
        => new() { Values = entries.ToDictionary(e => e.Key, e => e.Value) };

    [Fact]
    public void SetSettings_Valid_Passes()
        => Assert.True(_setSettings.Validate(Settings(
            ("general.timezone", "Asia/Karachi"),
            ("Receipt_Header", "Acme"))).IsValid);

    [Fact]
    public void SetSettings_EmptyOrNull_Fails()
    {
        var empty = _setSettings.Validate(new SetTenantSettingsRequest());
        Assert.False(empty.IsValid);
        Assert.Equal("At least one setting is required.", empty.Errors[0].ErrorMessage);
        Assert.False(_setSettings.Validate(new SetTenantSettingsRequest { Values = null! }).IsValid);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("double..dot")]
    [InlineData("-leading")]
    [InlineData("trailing.")]
    public void SetSettings_BadKeyPattern_Fails(string key)
    {
        var result = _setSettings.Validate(Settings((key, "v")));
        Assert.False(result.IsValid);
        Assert.Equal(
            "A setting key may only contain lowercase letters, digits and the separators . _ -, for example 'general.timezone'.",
            result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void SetSettings_KeyLengthBoundary_100Passes_101Fails()
    {
        Assert.True(_setSettings.Validate(Settings((new string('a', 100), "v"))).IsValid);
        var over = _setSettings.Validate(Settings((new string('a', 101), "v")));
        Assert.False(over.IsValid);
        Assert.Equal("The setting key is too long (max 100 characters).", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void SetSettings_NullValue_FailsWithKeyBearingMessage()
    {
        var result = _setSettings.Validate(new SetTenantSettingsRequest
        {
            Values = new Dictionary<string, string> { ["general.timezone"] = null! }
        });
        Assert.False(result.IsValid);
        Assert.Equal("The setting 'general.timezone' needs a value.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void SetSettings_ValueLengthBoundary_4000Passes_4001Fails()
    {
        Assert.True(_setSettings.Validate(Settings(("k", new string('v', 4000)))).IsValid);
        var over = _setSettings.Validate(Settings(("k", new string('v', 4001))));
        Assert.False(over.IsValid);
        Assert.Equal("The value of 'k' is too long (max 4000 characters).", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void SetSettings_DuplicateAfterNormalization_Fails()
    {
        var result = _setSettings.Validate(new SetTenantSettingsRequest
        {
            Values = new Dictionary<string, string> { ["General.Timezone"] = "a", ["general.timezone"] = "b" }
        });
        Assert.False(result.IsValid);
        Assert.Equal("The setting 'general.timezone' appears more than once.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void AddMember_EmptyUserId_Fails()
    {
        var result = _addMember.Validate(new AddTenantMemberRequest { UserId = Guid.Empty });
        Assert.False(result.IsValid);
        Assert.Equal("A user id is required.", result.Errors[0].ErrorMessage);
        Assert.True(_addMember.Validate(new AddTenantMemberRequest { UserId = Guid.NewGuid() }).IsValid);
    }

    [Fact]
    public void SetOwner_RuleFree_BothValuesPass()
    {
        Assert.True(_setOwner.Validate(new SetTenantOwnerRequest { IsOwner = true }).IsValid);
        Assert.True(_setOwner.Validate(new SetTenantOwnerRequest { IsOwner = false }).IsValid);
    }
}
