namespace CoreKit.Identity.Tests;

/// <summary>
/// Since D-044 the mobile is normalized to Pakistani E.164 and is a login
/// identifier alongside the email. The three accepted spellings of the same
/// number — local 03…, international 923…, and E.164 +923… — all normalize to
/// the single stored +92… form. Anything else (foreign numbers, landlines,
/// wrong lengths, letters, symbols, a misplaced '+') is rejected, never
/// silently stripped or stored in a second form. The phone is collected at
/// signup but never verified; verification is by email only.
/// </summary>
public sealed class MobileValidatorTests
{
    // ---- Valid input: the three spellings of one Pakistani mobile ----

    [Theory]
    [InlineData("03001234567")]
    [InlineData("0300 1234567")]
    [InlineData("0300-1234567")]
    [InlineData("(0300) 1234567")]
    [InlineData("923001234567")]
    [InlineData("+923001234567")]
    [InlineData("+92 300 1234567")]
    [InlineData("+92-300-1234567")]
    [InlineData("(+92) 300 1234567")]
    [InlineData("+92.300.1234567")]
    public void IsValid_AcceptsPakistaniMobileSpellings(string mobile)
    {
        Assert.True(MobileValidator.IsValid(mobile));
    }

    // ---- Invalid input ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-phone")]
    [InlineData("abc")]
    [InlineData("abc1234567")]
    [InlineData("123abc4567")]
    [InlineData("123456")]
    [InlineData("+123456")]
    [InlineData("1234567890123456")]
    [InlineData("+1234567890123456")]
    [InlineData("+1+2345678")]
    [InlineData("1+2345678")]
    [InlineData("++923001234567")]
    [InlineData("٠١٢٣٤٥٦")]
    [InlineData("+٠١٢٣٤٥٦٧")]
    // Foreign numbers are not Pakistani mobiles, however well formed.
    [InlineData("+15551000001")]
    [InlineData("+44 7700 900123")]
    [InlineData("5551000001")]
    // A Pakistani landline (area code, not a 3… mobile) is not a mobile.
    [InlineData("04235781234")]
    [InlineData("+924235781234")]
    // Wrong lengths / wrong national prefix.
    [InlineData("0300123456")]
    [InlineData("030012345678")]
    [InlineData("02001234567")]
    [InlineData("+922001234567")]
    [InlineData("9203001234567")]
    public void IsValid_RejectsMissingOrInvalidMobileNumbers(string? mobile)
    {
        Assert.False(MobileValidator.IsValid(mobile));
    }

    // ---- Canonical output: every spelling lands on the one E.164 form ----

    [Theory]
    [InlineData("03001234567", "+923001234567")]
    [InlineData("0300 1234567", "+923001234567")]
    [InlineData("0300-1234567", "+923001234567")]
    [InlineData("(0300) 1234567", "+923001234567")]
    [InlineData("923001234567", "+923001234567")]
    [InlineData("+923001234567", "+923001234567")]
    [InlineData("+92 300 1234567", "+923001234567")]
    [InlineData("+92-300-1234567", "+923001234567")]
    [InlineData("(+92) 300 1234567", "+923001234567")]
    [InlineData("+92.300.1234567", "+923001234567")]
    public void Normalize_ReturnsE164Form(string mobile, string expected)
    {
        Assert.Equal(expected, MobileValidator.Normalize(mobile));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-phone")]
    [InlineData("abc1234567")]
    [InlineData("+1+2345678")]
    [InlineData("+15551000001")]
    [InlineData("04235781234")]
    [InlineData("٠١٢٣٤٥٦")]
    [InlineData("+٠١٢٣٤٥٦٧")]
    public void Normalize_ReturnsNullForInvalid(string? mobile)
    {
        Assert.Null(MobileValidator.Normalize(mobile));
    }

    [Fact]
    public void Normalize_AllSpellingsOfOneNumber_AreTheSameStoredForm()
    {
        // Uniqueness and phone login both key off this single form: the three
        // spellings must collide, so a duplicate signup or a login typed in a
        // different spelling resolves to the same account.
        var expected = MobileValidator.Normalize("+923001234567");
        Assert.Equal(expected, MobileValidator.Normalize("03001234567"));
        Assert.Equal(expected, MobileValidator.Normalize("923001234567"));
    }

    [Fact]
    public void Normalize_RejectsMisplacedPlusSign()
    {
        Assert.Null(MobileValidator.Normalize("+92+3001234567"));
        Assert.Null(MobileValidator.Normalize("92+3001234567"));
        Assert.Null(MobileValidator.Normalize("++923001234567"));
    }

    [Fact]
    public void Normalize_RejectsAlphabeticCharacters()
    {
        Assert.Null(MobileValidator.Normalize("abc1234567"));
        Assert.Null(MobileValidator.Normalize("123abc4567"));
    }

    [Fact]
    public void Normalize_RejectsNonAsciiDecimalDigits()
    {
        // Arabic-Indic digits (٠١٢٣٤٥٦٧٨٩) are Unicode decimal digits but not ASCII 0–9.
        // They must be rejected, not silently converted or stored inconsistently.
        Assert.Null(MobileValidator.Normalize("٠١٢٣٤٥٦"));
        Assert.Null(MobileValidator.Normalize("+٠١٢٣٤٥٦٧"));
        Assert.Null(MobileValidator.Normalize("030012345٦٧"));
    }
}

/// <summary>
/// Q-16 (L10-14/L10-10): the shared kernel behind Identity/Orders/Store
/// phone normalization and the Store/Catalog currency registry.
/// Behaviour pinned identical to the copies it replaced.
/// </summary>
public sealed class SharedKernelTests
{
    [Theory]
    [InlineData("03001234567", "+923001234567")]
    [InlineData("923001234567", "+923001234567")]
    [InlineData("+92 300 1234567", "+923001234567")]
    [InlineData("04235781234", null)] // landline
    [InlineData("+14155552671", null)] // foreign
    [InlineData("+03001234567", null)] // plus with local trunk
    [InlineData(null, null)]
    public void PhoneNumbers_normalizes_pakistani_mobiles_only(string? input, string? expected)
        => Assert.Equal(expected, CoreKit.Shared.PhoneNumbers.Normalize(input));

    [Fact]
    public void Currencies_registry_is_pkr_only_with_two_minor_digits()
    {
        Assert.True(CoreKit.Shared.Currencies.IsSupported("PKR"));
        Assert.False(CoreKit.Shared.Currencies.IsSupported("USD"));
        Assert.False(CoreKit.Shared.Currencies.IsSupported(null));
        Assert.Equal("PKR", CoreKit.Shared.Currencies.Normalize(null));
        Assert.Equal("PKR", CoreKit.Shared.Currencies.Normalize(" pkr "));
        Assert.Equal(2, CoreKit.Shared.Currencies.MinorUnitDigits("PKR"));
    }
}
