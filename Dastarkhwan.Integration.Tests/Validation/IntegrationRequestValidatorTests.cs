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
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void TableQr_RuleFree_EveryTokenPasses(string? token)
        => Assert.True(_tableQr.Validate(new ValidateTableQrRequest(token)).IsValid);
}
