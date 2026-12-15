using Dastarkhwan.Integration.Endpoints;
using Dastarkhwan.Integration.Validation;
using Xunit;

namespace Dastarkhwan.Integration.Tests.Validation;

// Validator unit tests for Integration's OWN three request shapes
// (FluentValidation Stage 4). Integration owns no validators for other
// modules' DTOs — its Store/Catalog/Orders references are Contracts-only
// and those validators live in their owning modules. The limits asserted
// here are lifted verbatim: the tenant-name rules from TenantValidation
// (required, max 200 — the same source Tenant's own validator lifts) and
// the switch-tenant message from the endpoint's former inline check. The
// QR validator is rule-free BY DESIGN (ST-08 oracle-free surface): every
// token value must pass, so no distinguishable failure can ever arise.
public sealed class IntegrationRequestValidatorTests
{
    private readonly CreateOnboardingBusinessRequestValidator _onboarding = new();
    private readonly SwitchTenantRequestValidator _switchTenant = new();
    private readonly ValidateTableQrRequestValidator _tableQr = new();
    private readonly CreateEmployeeRequestValidator _createEmployee = new();
    private readonly UpdateEmployeeRequestValidator _updateEmployee = new();
    private readonly CreatePlatformStaffRequestValidator _createPlatformStaff = new();

    [Fact]
    public void Onboarding_Valid_Passes()
        => Assert.True(_onboarding.Validate(
            new CreateOnboardingBusinessRequest { Name = "Acme Foods" }).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Onboarding_NameMissing_Fails(string name)
    {
        var result = _onboarding.Validate(new CreateOnboardingBusinessRequest { Name = name });
        Assert.False(result.IsValid);
        Assert.Equal("A tenant name is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Onboarding_NameLengthBoundary_200Passes_201Fails()
    {
        Assert.True(_onboarding.Validate(
            new CreateOnboardingBusinessRequest { Name = new string('a', 200) }).IsValid);
        var over = _onboarding.Validate(
            new CreateOnboardingBusinessRequest { Name = new string('a', 201) });
        Assert.False(over.IsValid);
        Assert.Equal("The tenant name is too long (max 200 characters).", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void SwitchTenant_Valid_Passes()
        => Assert.True(_switchTenant.Validate(
            new TenantEndpointExtensions.SwitchTenantRequest(Guid.NewGuid())).IsValid);

    [Fact]
    public void SwitchTenant_EmptyTenantId_Fails()
    {
        var result = _switchTenant.Validate(
            new TenantEndpointExtensions.SwitchTenantRequest(Guid.Empty));
        Assert.False(result.IsValid);
        Assert.Equal("A valid tenantId is required.", result.Errors[0].ErrorMessage);
    }

    // The QR surface is oracle-free (ST-08): null, empty, malformed and
    // well-formed tokens must ALL pass the validator, so validation can
    // never split the route's one identical store.qr_invalid failure. The
    // resolver's syntactic gate remains the only shape check.
    // Employee create (01 §4.12): identity format rules early — name,
    // plain dotted-host email, Pakistani mobile in any accepted
    // spelling; branch/role required.
    [Fact]
    public void CreateEmployee_Valid_Passes()
        => Assert.True(_createEmployee.Validate(new EmployeeEndpointExtensions.CreateEmployeeRequest(
            "Ali Raza", "ali@example.com", "0300 1234567", Guid.NewGuid(), Guid.NewGuid())).IsValid);

    [Theory]
    [InlineData("", "ali@example.com", "03001234567", "The employee name is required.")]
    [InlineData("Ali", "not-an-email", "03001234567", "A valid email address is required.")]
    [InlineData("Ali", "Ali <ali@example.com>", "03001234567", "A valid email address is required.")]
    [InlineData("Ali", "ali@example.com", "04235781234", "A valid mobile number is required.")]
    [InlineData("Ali", "ali@example.com", "+14155552671", "A valid mobile number is required.")]
    public void CreateEmployee_BadFormats_FailWithIdentityMessages(
        string name, string email, string mobile, string message)
    {
        var result = _createEmployee.Validate(new EmployeeEndpointExtensions.CreateEmployeeRequest(
            name, email, mobile, Guid.NewGuid(), Guid.NewGuid()));
        Assert.False(result.IsValid);
        Assert.Equal(message, result.Errors[0].ErrorMessage);
    }

    // L5: a name over 200 chars is "too long", never "name is required".
    [Fact]
    public void CreateEmployee_NameTooLong_FailsWithTooLongMessage()
    {
        var result = _createEmployee.Validate(new EmployeeEndpointExtensions.CreateEmployeeRequest(
            new string('a', 201), "ali@example.com", "03001234567",
            Guid.NewGuid(), Guid.NewGuid()));
        Assert.False(result.IsValid);
        Assert.Equal(
            "The employee name is too long (max 200 characters).",
            result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateEmployee_NameTooLong_FailsWithTooLongMessage()
    {
        var result = _updateEmployee.Validate(
            new EmployeeEndpointExtensions.UpdateEmployeeRequest(new string('a', 201), null));
        Assert.False(result.IsValid);
        Assert.Equal(
            "The employee name is too long (max 200 characters).",
            result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateEmployee_MissingBranchOrRole_Fails()
    {
        var result = _createEmployee.Validate(new EmployeeEndpointExtensions.CreateEmployeeRequest(
            "Ali", "ali@example.com", "03001234567", Guid.Empty, Guid.Empty));
        Assert.False(result.IsValid);
        Assert.Equal("A branch and a role are required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void UpdateEmployee_OptionalFields_ValidatedWhenSent()
    {
        Assert.True(_updateEmployee.Validate(
            new EmployeeEndpointExtensions.UpdateEmployeeRequest(null, null)).IsValid);
        Assert.True(_updateEmployee.Validate(
            new EmployeeEndpointExtensions.UpdateEmployeeRequest("Ali", "+923001234567")).IsValid);
        Assert.False(_updateEmployee.Validate(
            new EmployeeEndpointExtensions.UpdateEmployeeRequest("  ", null)).IsValid);
        Assert.False(_updateEmployee.Validate(
            new EmployeeEndpointExtensions.UpdateEmployeeRequest(null, "12345")).IsValid);
    }

    // Platform-staff create (01 §4.12): same identity formats plus the
    // password policy, before any account/role work.
    [Fact]
    public void CreatePlatformStaff_Valid_Passes()
        => Assert.True(_createPlatformStaff.Validate(
            new PlatformStaffEndpointExtensions.CreatePlatformStaffRequest(
                "staff@example.com", "923001234567", "Staff One",
                "a-long-enough-password", new List<Guid> { Guid.NewGuid() })).IsValid);

    [Theory]
    [InlineData("not-an-email", "03001234567", "a-long-enough-password", "A valid email address is required.")]
    [InlineData("staff@example.com", "04235781234", "a-long-enough-password", "A valid mobile number is required.")]
    public void CreatePlatformStaff_BadFormats_Fail(
        string email, string mobile, string password, string message)
    {
        var result = _createPlatformStaff.Validate(
            new PlatformStaffEndpointExtensions.CreatePlatformStaffRequest(
                email, mobile, null, password, new List<Guid> { Guid.NewGuid() }));
        Assert.False(result.IsValid);
        Assert.Equal(message, result.Errors[0].ErrorMessage);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("password123")]
    [InlineData("staff@example.com")]
    public void CreatePlatformStaff_WeakPasswords_FailPolicy(string password)
    {
        var result = _createPlatformStaff.Validate(
            new PlatformStaffEndpointExtensions.CreatePlatformStaffRequest(
                "staff@example.com", "03001234567", null, password,
                new List<Guid> { Guid.NewGuid() }));
        Assert.False(result.IsValid);
    }

    [Fact]
    public void CreatePlatformStaff_NoRole_StillFails()
    {
        var result = _createPlatformStaff.Validate(
            new PlatformStaffEndpointExtensions.CreatePlatformStaffRequest(
                "staff@example.com", "03001234567", null,
                "a-long-enough-password", new List<Guid>()));
        Assert.False(result.IsValid);
        Assert.Equal("Choose at least one role for this staff member.",
            result.Errors[0].ErrorMessage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void TableQr_RuleFree_EveryTokenPasses(string? token)
        => Assert.True(_tableQr.Validate(new ValidateTableQrRequest(token)).IsValid);
}
