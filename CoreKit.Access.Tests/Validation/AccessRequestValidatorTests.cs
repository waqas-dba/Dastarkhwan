using CoreKit.Access.Validation;
using Xunit;

namespace CoreKit.Access.Tests.Validation;

// Validator unit tests for the Access request shapes (FluentValidation
// Stage 4). The limits asserted here are the ones lifted verbatim from
// AccessValidation (role name 100, description 500) and
// PlatformMembershipService (user id required) — never invented. The
// catalog/scope permission checks and the concurrency-stamp checks stay
// in the services by design and are pinned as passing here.
public sealed class AccessRequestValidatorTests
{
    private readonly CreateAccessRoleRequestValidator _create = new();
    private readonly UpdateAccessRoleRequestValidator _update = new();
    private readonly SetAccessRolePermissionsRequestValidator _setPermissions = new();
    private readonly SetAccessUserRolesRequestValidator _setUserRoles = new();
    private readonly AddPlatformMemberRequestValidator _addMember = new();

    [Fact]
    public void Create_Valid_Passes()
        => Assert.True(_create.Validate(new CreateAccessRoleRequest
        {
            Name = "Cashier",
            Description = "At the till",
            Permissions = { "sales.create" }
        }).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_NameMissing_Fails(string name)
    {
        var result = _create.Validate(new CreateAccessRoleRequest { Name = name });
        Assert.False(result.IsValid);
        Assert.Equal("A role name is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Create_NameLengthBoundary_100Passes_101Fails()
    {
        Assert.True(_create.Validate(new CreateAccessRoleRequest { Name = new string('a', 100) }).IsValid);
        var over = _create.Validate(new CreateAccessRoleRequest { Name = new string('a', 101) });
        Assert.False(over.IsValid);
        Assert.Equal("The role name is too long (max 100 characters).", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Create_NameIsTrimmedBeforeLengthCheck()
        => Assert.True(_create.Validate(new CreateAccessRoleRequest
        {
            Name = "  " + new string('a', 100) + "  "
        }).IsValid);

    [Fact]
    public void Create_DescriptionLengthBoundary_500Passes_501Fails()
    {
        Assert.True(_create.Validate(new CreateAccessRoleRequest
        {
            Name = "Ok",
            Description = new string('a', 500)
        }).IsValid);
        var over = _create.Validate(new CreateAccessRoleRequest
        {
            Name = "Ok",
            Description = new string('a', 501)
        });
        Assert.False(over.IsValid);
        Assert.Equal("The description is too long (max 500 characters).", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Create_UnknownPermissionName_PassesValidator_CatalogCheckStaysInService()
        => Assert.True(_create.Validate(new CreateAccessRoleRequest
        {
            Name = "Odd",
            Permissions = { "made.up" }
        }).IsValid);

    [Fact]
    public void Update_AllAbsent_Passes()
        => Assert.True(_update.Validate(new UpdateAccessRoleRequest()).IsValid);

    [Fact]
    public void Update_EmptyName_Fails()
    {
        var result = _update.Validate(new UpdateAccessRoleRequest { Name = " " });
        Assert.False(result.IsValid);
        Assert.Equal("A role name is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Update_NameTooLong_Fails_AndEmptyDescriptionClears()
    {
        var over = _update.Validate(new UpdateAccessRoleRequest { Name = new string('a', 101) });
        Assert.False(over.IsValid);
        Assert.True(_update.Validate(new UpdateAccessRoleRequest { Description = "" }).IsValid);
        var overDescription = _update.Validate(new UpdateAccessRoleRequest { Description = new string('a', 501) });
        Assert.False(overDescription.IsValid);
        Assert.Equal("The description is too long (max 500 characters).", overDescription.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Update_EmptyConcurrencyStamp_PassesValidator_StampCheckStaysInService()
        => Assert.True(_update.Validate(new UpdateAccessRoleRequest { Name = "Teller" }).IsValid);

    [Fact]
    public void SetPermissions_AnyList_PassesValidator_CatalogAndStampChecksStayInService()
    {
        Assert.True(_setPermissions.Validate(new SetAccessRolePermissionsRequest()).IsValid);
        Assert.True(_setPermissions.Validate(new SetAccessRolePermissionsRequest
        {
            Permissions = { "made.up", "" }
        }).IsValid);
    }

    [Fact]
    public void SetUserRoles_ToleratedShapes_Pass()
    {
        Assert.True(_setUserRoles.Validate(new SetAccessUserRolesRequest()).IsValid);
        Assert.True(_setUserRoles.Validate(new SetAccessUserRolesRequest
        {
            RoleIds = { Guid.Empty, Guid.NewGuid(), Guid.NewGuid() }
        }).IsValid);
        Assert.True(_setUserRoles.Validate(new SetAccessUserRolesRequest { RoleIds = null! }).IsValid);
    }

    [Fact]
    public void AddMember_EmptyUserId_Fails()
    {
        var result = _addMember.Validate(new AddPlatformMemberRequest { UserId = Guid.Empty });
        Assert.False(result.IsValid);
        Assert.Equal("A user id is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void AddMember_RealUserId_Passes()
        => Assert.True(_addMember.Validate(new AddPlatformMemberRequest { UserId = Guid.NewGuid() }).IsValid);
}
