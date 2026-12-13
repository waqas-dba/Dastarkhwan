namespace CoreKit.Identity.Settings;

public sealed class JwtOptions
{
    public const string SectionName = "Identity:Jwt";

    public string SigningKey { get; set; } = string.Empty;
    public string KeyId { get; set; } = "legacy"; // kid claim value; rotate via config
    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    public string PlatformAudience { get; set; } = "platform";
    public int PlatformAccessTokenMinutes { get; set; } = 10;
    public int AccessTokenMinutes { get; set; } = 15;

    /// <summary>Sliding lifetime of each refresh token (14d, AUTH-BE-06).</summary>
    public int RefreshTokenDays { get; set; } = 14;

    /// <summary>
    /// Absolute cap on a session (refresh-token family) measured from the original login, so a session that is
    /// used regularly still ends eventually. 0 disables the cap.
    /// </summary>
    public int RefreshTokenAbsoluteDays { get; set; } = 90;

    /// <summary>
    /// How long after a rotation the previous token may be presented again without being treated as theft
    /// (two tabs, a retried request). The late caller gets a retryable 409
    /// (auth.refresh_concurrent, AUTH-BE-01) and the family stays alive.
    /// </summary>
    public int RefreshReuseGraceSeconds { get; set; } = 10;

    /// <summary>How long a user's security version is cached for JWT validation (0 = look up every request).</summary>
    public int SecurityVersionCacheSeconds { get; set; } = 30;
}
