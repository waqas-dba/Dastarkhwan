using Xunit;
using CoreKit.Store.Contracts;
using CoreKit.Store.Validation;

namespace CoreKit.Store.Tests.Validation;

// Validator unit tests for the store/branch/settings request shapes
// (FluentValidation Stage 4). The limits asserted here are the ones lifted
// verbatim from StoreService and its partials (name 160, slug 3–80,
// description 300/2000, tax/service-charge/discount 0–100 at 2dp, radius
// positive to 20,000, session lifetime 1–720, capacity 1–100, notes 500) —
// never invented.
public sealed class StoreRequestValidatorTests
{
    private readonly CreateStoreRequestValidator _createStore = new();
    private readonly UpdateStoreProfileRequestValidator _profile = new();
    private readonly UpdateStoreBrandingRequestValidator _branding = new();
    private readonly ChangeStoreSlugRequestValidator _slug = new();
    private readonly CreateBranchRequestValidator _createBranch = new();
    private readonly UpdateBranchRequestValidator _updateBranch = new();
    private readonly UpdateBranchAddressRequestValidator _address = new();
    private readonly UpdateBranchLocationRequestValidator _location = new();
    private readonly UpdateStoreTaxRequestValidator _tax = new();
    private readonly UpdateStoreServiceChargeRequestValidator _serviceCharge = new();
    private readonly UpdateStoreDiscountThresholdRequestValidator _threshold = new();
    private readonly UpdateBranchDeliverySettingsRequestValidator _delivery = new();
    private readonly UpdateBranchSessionSettingsRequestValidator _session = new();
    private readonly CreateBranchSectionRequestValidator _createSection = new();
    private readonly CreateBranchTableRequestValidator _createTable = new();

    private static UpdateStoreProfileRequest ValidProfile() => new(
        "Shop", null, null, null, null, null, null, "PKR", "en-PK", true);

    private static StoreBranchAddressDto ValidAddress() => new(
        "PK", "Punjab", "Rawalpindi", "Rawalpindi", null, "Main Street", null, null, null);

    // --- CreateStore -------------------------------------------------------

    [Fact]
    public void CreateStore_Valid_Passes()
        => Assert.True(_createStore.Validate(new CreateStoreRequest("My Shop")).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CreateStore_NameMissing_Fails(string name)
    {
        var result = _createStore.Validate(new CreateStoreRequest(name));
        Assert.False(result.IsValid);
        Assert.Equal("A store name of at most 160 characters is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateStore_NameLengthBoundary_160Passes_161Fails()
    {
        Assert.True(_createStore.Validate(new CreateStoreRequest(new string('N', 160))).IsValid);
        Assert.False(_createStore.Validate(new CreateStoreRequest(new string('N', 161))).IsValid);
    }

    // --- UpdateStoreProfile -------------------------------------------------

    [Fact]
    public void Profile_Valid_Passes()
        => Assert.True(_profile.Validate(ValidProfile()).IsValid);

    [Fact]
    public void Profile_NameTooLong_Fails()
        => Assert.False(_profile.Validate(ValidProfile() with { Name = new string('N', 161) }).IsValid);

    [Fact]
    public void Profile_ShortDescriptionBoundary_300Passes_301Fails()
    {
        Assert.True(_profile.Validate(ValidProfile() with { DescriptionShort = new string('D', 300) }).IsValid);
        var over = _profile.Validate(ValidProfile() with { DescriptionShort = new string('D', 301) });
        Assert.False(over.IsValid);
        Assert.Equal("The short description must be at most 300 characters.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Profile_InvalidEmail_Fails()
    {
        var result = _profile.Validate(ValidProfile() with { Email = "not-an-email" });
        Assert.False(result.IsValid);
        Assert.Equal("The public email address is not a valid email address.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Profile_ImplausiblePhone_Fails()
        => Assert.False(_profile.Validate(ValidProfile() with { Phone = "call-me" }).IsValid);

    [Fact]
    public void Profile_UnsupportedCurrency_Fails()
    {
        var result = _profile.Validate(ValidProfile() with { DefaultCurrency = "USD" });
        Assert.False(result.IsValid);
        Assert.Equal("The default currency is not supported by the platform yet.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Profile_WebsiteMustBeAbsoluteHttps()
    {
        Assert.True(_profile.Validate(ValidProfile() with { WebsiteUrl = "https://example.com" }).IsValid);
        Assert.False(_profile.Validate(ValidProfile() with { WebsiteUrl = "http://example.com" }).IsValid);
        Assert.False(_profile.Validate(ValidProfile() with { WebsiteUrl = "example.com" }).IsValid);
    }

    // --- UpdateStoreBranding ------------------------------------------------

    [Fact]
    public void Branding_NullsAndHttps_Pass()
    {
        Assert.True(_branding.Validate(new UpdateStoreBrandingRequest(null, null)).IsValid);
        Assert.True(_branding.Validate(new UpdateStoreBrandingRequest("https://example.com/logo.png", null)).IsValid);
    }

    [Fact]
    public void Branding_NonHttps_FailsWithServiceMessage()
    {
        var result = _branding.Validate(new UpdateStoreBrandingRequest("http://example.com/logo.png", null));
        Assert.False(result.IsValid);
        Assert.Equal("Logo and cover must be uploaded pictures or absolute https URLs.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Branding_PlatformMediaUrl_Passes_OtherRelativeAndSchemes_Fail()
    {
        // D-146B: the exact shape POST /media/upload returns must save on
        // any origin (http/dev included) — it is a relative URL.
        var scope = new string('a', 32);
        var file = Guid.NewGuid().ToString("N");
        Assert.True(_branding.Validate(new UpdateStoreBrandingRequest(
            $"/media/files/{scope}/{file}.png", $"/media/files/{scope}/{file}.webp")).IsValid);
        // Anything that is not exactly that shape stays refused.
        foreach (var bad in new[]
        {
            "/media/files/logo.png",                       // no scope/guid shape
            $"/media/files/{scope}/{file}.pdf",            // PDF is not branding
            $"/media/files/{scope}/{file}.png?x=1",        // query smuggling
            $"/media/files/{scope}/../{file}.png",         // traversal
            "/other/logo.png",                             // arbitrary relative
            "//example.com/logo.png",                      // protocol-relative
            "data:image/png;base64,AAAA",                  // data scheme
            "javascript:alert(1)",                         // script scheme
        })
            Assert.False(_branding.Validate(new UpdateStoreBrandingRequest(bad, null)).IsValid, bad);
    }

    // --- ChangeStoreSlug ------------------------------------------------------

    [Theory]
    [InlineData("my-shop")]
    [InlineData("abc")]
    public void Slug_Valid_Passes(string slug)
        => Assert.True(_slug.Validate(new ChangeStoreSlugRequest(slug)).IsValid);

    [Theory]
    [InlineData("ab")]
    [InlineData("!!!")]
    [InlineData("")]
    public void Slug_Invalid_FailsWithServiceMessage(string slug)
    {
        var result = _slug.Validate(new ChangeStoreSlugRequest(slug));
        Assert.False(result.IsValid);
        Assert.Equal("The slug must be 3-80 characters of letters, digits and hyphens.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Slug_LengthBoundary_80Passes_81Fails()
    {
        Assert.True(_slug.Validate(new ChangeStoreSlugRequest(new string('a', 80))).IsValid);
        Assert.False(_slug.Validate(new ChangeStoreSlugRequest(new string('a', 81))).IsValid);
    }

    // --- CreateBranch ---------------------------------------------------------

    [Fact]
    public void CreateBranch_Valid_Passes()
        => Assert.True(_createBranch.Validate(new CreateBranchRequest("Main Branch")).IsValid);

    [Fact]
    public void CreateBranch_NameMissing_Fails()
    {
        var result = _createBranch.Validate(new CreateBranchRequest(" "));
        Assert.False(result.IsValid);
        Assert.Equal("A branch name of at most 160 characters is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateBranch_CodeTooShort_Fails()
    {
        var result = _createBranch.Validate(new CreateBranchRequest("Main Branch", Code: "ab"));
        Assert.False(result.IsValid);
        Assert.Equal("The branch code must be 3-80 characters of letters, digits and hyphens; supply an explicit code if the name does not produce one.",
            result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateBranch_ImplausiblePhone_Fails()
    {
        var result = _createBranch.Validate(new CreateBranchRequest("Main Branch", Phone: "call-me"));
        Assert.False(result.IsValid);
        Assert.Equal("The branch contact phone number is not a plausible phone number.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateBranch_AddressMissingProvince_Fails()
    {
        var address = ValidAddress() with { Province = null };
        var result = _createBranch.Validate(new CreateBranchRequest("Main Branch", Address: address));
        Assert.False(result.IsValid);
        Assert.Equal("The address province or region is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CreateBranch_LoneCoordinate_Fails_AndBoundaryPair_Passes()
    {
        Assert.False(_createBranch.Validate(new CreateBranchRequest("Main Branch", Latitude: 33.5m)).IsValid);
        Assert.True(_createBranch.Validate(new CreateBranchRequest("Main Branch", Latitude: -90m, Longitude: 180m)).IsValid);
    }

    [Fact]
    public void CreateBranch_UnrecognizedTimezone_Fails()
    {
        var result = _createBranch.Validate(new CreateBranchRequest("Main Branch", Timezone: "Not/AZone"));
        Assert.False(result.IsValid);
        Assert.Equal("The branch timezone is not a recognized IANA timezone.", result.Errors[0].ErrorMessage);
        Assert.True(_createBranch.Validate(new CreateBranchRequest("Main Branch", Timezone: "Asia/Karachi")).IsValid);
    }

    // --- UpdateBranch -----------------------------------------------------------

    [Fact]
    public void UpdateBranch_Valid_Passes()
        => Assert.True(_updateBranch.Validate(new UpdateBranchRequest("Branch", null, null, null, null)).IsValid);

    [Fact]
    public void UpdateBranch_NameMissing_AndBadTimezone_Fail()
    {
        Assert.False(_updateBranch.Validate(new UpdateBranchRequest("", null, null, null, null)).IsValid);
        Assert.False(_updateBranch.Validate(new UpdateBranchRequest("Branch", null, null, null, "Not/AZone")).IsValid);
    }

    // --- UpdateBranchAddress ------------------------------------------------------

    [Fact]
    public void Address_Valid_Passes()
        => Assert.True(_address.Validate(new UpdateBranchAddressRequest(ValidAddress())).IsValid);

    [Fact]
    public void Address_NullOrEmpty_IsTheClear_AndPasses()
    {
        // D-146A: the branch address is optional at creation, so a null or
        // all-empty address on the full-replace PUT clears it. A partially
        // filled address still fails the STR-FR-010 required set.
        Assert.True(_address.Validate(new UpdateBranchAddressRequest(null)).IsValid);
        Assert.True(_address.Validate(new UpdateBranchAddressRequest(
            new StoreBranchAddressDto(null, null, null, null, null, null, null, null, null))).IsValid);
        Assert.False(_address.Validate(new UpdateBranchAddressRequest(
            new StoreBranchAddressDto(null, null, null, "Muzaffarabad", null, null, null, null, null))).IsValid);
    }

    [Fact]
    public void Address_CountryMustBeTwoLetters_AndPostalCodeCapped()
    {
        var badCountry = _address.Validate(new UpdateBranchAddressRequest(ValidAddress() with { Country = "PAK" }));
        Assert.False(badCountry.IsValid);
        Assert.Equal("The address country must be a two-letter country code.", badCountry.Errors[0].ErrorMessage);
        Assert.False(_address.Validate(new UpdateBranchAddressRequest(
            ValidAddress() with { PostalCode = new string('1', 17) })).IsValid);
        Assert.True(_address.Validate(new UpdateBranchAddressRequest(
            ValidAddress() with { PostalCode = new string('1', 16) })).IsValid);
    }

    [Fact]
    public void Address_StreetLengthBoundary_200Passes_201Fails()
    {
        Assert.True(_address.Validate(new UpdateBranchAddressRequest(
            ValidAddress() with { Street = new string('S', 200) })).IsValid);
        Assert.False(_address.Validate(new UpdateBranchAddressRequest(
            ValidAddress() with { Street = new string('S', 201) })).IsValid);
    }

    // --- UpdateBranchLocation -------------------------------------------------------

    [Fact]
    public void Location_BothOrNeither_Pass()
    {
        Assert.True(_location.Validate(new UpdateBranchLocationRequest(33.5m, 73.1m)).IsValid);
        Assert.True(_location.Validate(new UpdateBranchLocationRequest(null, null)).IsValid);
    }

    [Fact]
    public void Location_LoneCoordinate_Fails()
    {
        var result = _location.Validate(new UpdateBranchLocationRequest(33.5m, null));
        Assert.False(result.IsValid);
        Assert.Equal("Latitude and longitude must be supplied together, or both omitted.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Location_Ranges_AndZeroZero()
    {
        Assert.Equal("Latitude must be between -90 and 90.",
            _location.Validate(new UpdateBranchLocationRequest(90.01m, 10m)).Errors[0].ErrorMessage);
        Assert.Equal("Longitude must be between -180 and 180.",
            _location.Validate(new UpdateBranchLocationRequest(10m, 180.01m)).Errors[0].ErrorMessage);
        Assert.Equal("The location marker cannot be (0, 0); supply the branch's real coordinates or none.",
            _location.Validate(new UpdateBranchLocationRequest(0m, 0m)).Errors[0].ErrorMessage);
        Assert.True(_location.Validate(new UpdateBranchLocationRequest(-90m, -180m)).IsValid);
    }

    // --- Tax / service charge / discount threshold -----------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(17.5)]
    public void Tax_ValidRates_Pass(decimal rate)
        => Assert.True(_tax.Validate(new UpdateStoreTaxRequest(rate)).IsValid);

    [Theory]
    [InlineData(-0.01)]
    [InlineData(100.01)]
    [InlineData(10.999)]
    public void Tax_InvalidRates_Fail(decimal rate)
    {
        var result = _tax.Validate(new UpdateStoreTaxRequest(rate));
        Assert.False(result.IsValid);
        Assert.Equal("The tax rate must be a percentage between 0 and 100 with at most two decimal places.",
            result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void ServiceCharge_Boundaries()
    {
        Assert.True(_serviceCharge.Validate(new UpdateStoreServiceChargeRequest(100m)).IsValid);
        var over = _serviceCharge.Validate(new UpdateStoreServiceChargeRequest(100.01m));
        Assert.False(over.IsValid);
        Assert.Equal("The service charge rate must be a percentage between 0 and 100 with at most two decimal places.",
            over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Threshold_NullClears_AndRangeEnforced()
    {
        Assert.True(_threshold.Validate(new UpdateStoreDiscountThresholdRequest(null)).IsValid);
        Assert.True(_threshold.Validate(new UpdateStoreDiscountThresholdRequest(0m)).IsValid);
        Assert.True(_threshold.Validate(new UpdateStoreDiscountThresholdRequest(100m)).IsValid);
        var over = _threshold.Validate(new UpdateStoreDiscountThresholdRequest(100.01m));
        Assert.False(over.IsValid);
        Assert.Equal("The discount approval threshold must be a percentage between 0 and 100 with at most two decimal places, or null to clear it.",
            over.Errors[0].ErrorMessage);
        Assert.False(_threshold.Validate(new UpdateStoreDiscountThresholdRequest(5.555m)).IsValid);
    }

    // --- Delivery settings --------------------------------------------------------------

    [Fact]
    public void Delivery_Valid_Passes()
    {
        Assert.True(_delivery.Validate(new UpdateBranchDeliverySettingsRequest(0m, null)).IsValid);
        Assert.True(_delivery.Validate(new UpdateBranchDeliverySettingsRequest(250m, 20000m)).IsValid);
    }

    [Fact]
    public void Delivery_FeeMoneyRule()
    {
        Assert.Equal("The delivery fee must be between zero and the supported maximum.",
            _delivery.Validate(new UpdateBranchDeliverySettingsRequest(-1m, null)).Errors[0].ErrorMessage);
        Assert.Equal("The delivery fee must have at most two decimal places.",
            _delivery.Validate(new UpdateBranchDeliverySettingsRequest(10.999m, null)).Errors[0].ErrorMessage);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(20000.01)]
    [InlineData(5.555)]
    public void Delivery_RadiusInvalid_Fails(decimal radius)
    {
        var result = _delivery.Validate(new UpdateBranchDeliverySettingsRequest(100m, radius));
        Assert.False(result.IsValid);
        Assert.Equal("The delivery radius must be a positive number of kilometres up to 20,000 with at most two decimal places.",
            result.Errors[0].ErrorMessage);
    }

    // --- Session settings -------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    [InlineData(720)]
    public void Session_Valid_Passes(int hours)
        => Assert.True(_session.Validate(new UpdateBranchSessionSettingsRequest(hours)).IsValid);

    [Theory]
    [InlineData(0)]
    [InlineData(721)]
    public void Session_OutOfRange_Fails(int hours)
    {
        var result = _session.Validate(new UpdateBranchSessionSettingsRequest(hours));
        Assert.False(result.IsValid);
        Assert.Equal("The table-session lifetime must be between 1 and 720 hours.", result.Errors[0].ErrorMessage);
    }

    // --- Sections and tables -------------------------------------------------------------------

    [Fact]
    public void Section_Valid_AndBoundaries()
    {
        Assert.True(_createSection.Validate(new CreateBranchSectionRequest("Family Hall")).IsValid);
        Assert.True(_createSection.Validate(new CreateBranchSectionRequest(new string('S', 160), 0)).IsValid);
        Assert.False(_createSection.Validate(new CreateBranchSectionRequest(new string('S', 161))).IsValid);
        var order = _createSection.Validate(new CreateBranchSectionRequest("Hall", -1));
        Assert.False(order.IsValid);
        Assert.Equal("The section display order cannot be negative.", order.Errors[0].ErrorMessage);
        Assert.False(new UpdateBranchSectionRequestValidator().Validate(
            new UpdateBranchSectionRequest("", 0)).IsValid);
    }

    [Fact]
    public void Table_Valid_AndBoundaries()
    {
        Assert.True(_createTable.Validate(new CreateBranchTableRequest("T1")).IsValid);
        Assert.True(_createTable.Validate(new CreateBranchTableRequest("T1", Capacity: 100)).IsValid);
        Assert.Equal("The table capacity, when given, must be between 1 and 100 seats.",
            _createTable.Validate(new CreateBranchTableRequest("T1", Capacity: 0)).Errors[0].ErrorMessage);
        Assert.False(_createTable.Validate(new CreateBranchTableRequest("T1", Capacity: 101)).IsValid);
        Assert.True(_createTable.Validate(new CreateBranchTableRequest("T1", Notes: new string('n', 500))).IsValid);
        Assert.False(_createTable.Validate(new CreateBranchTableRequest("T1", Notes: new string('n', 501))).IsValid);
        Assert.False(new UpdateBranchTableRequestValidator().Validate(
            new UpdateBranchTableRequest(" ", Capacity: null)).IsValid);
    }

    // --- Rule-free validators (documented non-rules) ----------------------------------------------

    [Fact]
    public void RuleFreeValidators_AcceptEveryShape()
    {
        // Channels / payment methods: every boolean combination is legal; the
        // entitlement gating and the all-off posture are service business rules.
        var channels = new UpdateBranchChannelsRequestValidator();
        Assert.True(channels.Validate(new UpdateBranchChannelsRequest(false, false, false, false)).IsValid);
        Assert.True(channels.Validate(new UpdateBranchChannelsRequest(true, true, true, true)).IsValid);
        var payments = new UpdateBranchPaymentMethodsRequestValidator();
        Assert.True(payments.Validate(new UpdateBranchPaymentMethodsRequest(false, false, false)).IsValid);

        // Status requests: the reason is truncated by CleanReason, never rejected.
        Assert.True(new ChangeStoreStatusRequestValidator().Validate(
            new ChangeStoreStatusRequest(new string('x', 1000))).IsValid);
        Assert.True(new ChangeBranchStatusRequestValidator().Validate(
            new ChangeBranchStatusRequest()).IsValid);

        // QR revocations (oracle-free, ST-08/A-02): no per-field failure may exist.
        Assert.True(new RevokeBranchTableQrRequestValidator().Validate(
            new RevokeBranchTableQrRequest(new string('x', 1000))).IsValid);
        Assert.True(new RevokeStoreQrRequestValidator().Validate(
            new RevokeStoreQrRequest()).IsValid);
    }
}
