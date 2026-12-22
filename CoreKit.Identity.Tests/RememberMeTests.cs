using System.Buffers.Binary;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CoreKit.Identity.Tests;

/// <summary>
/// T5 remember-me (2026-12-13) at the service layer, over the real
/// SQLite object graph with a real TokenService + SessionIssuer (the
/// fakes insert no rows, so family purpose/persistence assertions
/// would see nothing): tenant absent-flag = persistent, explicit
/// false = session-only family; platform absent-flag = no family at
/// all, explicit true/false = platform-purpose family in that mode;
/// rotation preserves mode+purpose; cross-purpose presentation is
/// refused without revoking the other surface's family; logout
/// revokes in both modes; platform refresh re-proves membership and
/// MFA posture (D-145). Cookie attributes are pinned over HTTP in
/// CookieSessionHttpTests.
/// </summary>
public sealed class RememberMeTests : IDisposable
{
    private const string StaffEmail = "staff@example.com";
    private const string StaffPassword = "StaffPass123!";
    private const string TestJwtKey = "test-jwt-signing-key-for-remember-me-0123456789";

    private static readonly Assembly IdentityAssembly = typeof(User).Assembly;
    private static readonly Type TotpType = IdentityAssembly.GetType("CoreKit.Identity.Security.PlatformTotpAuthenticator")!;
    private static readonly Type PlatformAuthType = IdentityAssembly.GetType("CoreKit.Identity.Services.PlatformAuthService")!;

    private readonly TestEnv _env;
    private readonly ToggleMemberProvider _members = new();

    public RememberMeTests() => _env = new TestEnv();

    public void Dispose() => _env.Dispose();

    // ---- tenant ----

    [Fact]
    public async Task TenantLogin_AbsentRememberMe_IssuesPersistentTenantFamily()
    {
        var login = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword }));

        Assert.True(login.RefreshPersistent);
        var row = await SingleTokenRowAsync(login.RefreshToken);
        Assert.Equal(RefreshTokenPurposes.Tenant, row.Purpose);
        Assert.True(row.Persistent);
        Assert.Null(row.RevokedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TenantLogin_RememberMeMode_RefreshRotatesAndPreservesMode(bool rememberMe)
    {
        var login = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword, RememberMe = rememberMe }));
        Assert.Equal(rememberMe, login.RefreshPersistent);

        var refreshed = ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken }));

        Assert.NotEqual(login.RefreshToken, refreshed.RefreshToken);
        Assert.Equal(rememberMe, refreshed.RefreshPersistent);
        var oldRow = await SingleTokenRowAsync(login.RefreshToken);
        var newRow = await SingleTokenRowAsync(refreshed.RefreshToken);
        Assert.Equal(oldRow.FamilyId, newRow.FamilyId);
        Assert.Equal(RefreshTokenPurposes.Tenant, newRow.Purpose);
        Assert.Equal(rememberMe, newRow.Persistent);
        Assert.NotNull(oldRow.RevokedAt);
        Assert.Null(newRow.RevokedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TenantLogout_RevokesFamily_InBothModes(bool rememberMe)
    {
        var login = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword, RememberMe = rememberMe }));

        ResultAssert.Ok(await CreateAuthService().LogoutAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken }));

        ResultAssert.Fails(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken }),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
        Assert.NotNull((await SingleTokenRowAsync(login.RefreshToken)).RevokedAt);
    }

    // ---- platform ----

    [Fact]
    public async Task PlatformLogin_AbsentRememberMe_IssuesNoRefreshFamily()
    {
        var login = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword)));

        Assert.False(string.IsNullOrWhiteSpace(login.AccessToken));
        Assert.Null(login.RefreshToken);
        // No platform family; the inner tenant-purpose token was issued
        // by the password login and revoked as before T5.
        var rows = await AllTokenRowsAsync();
        Assert.DoesNotContain(rows, r => r.Purpose == RefreshTokenPurposes.Platform);
        Assert.Contains(rows, r => r.Purpose == RefreshTokenPurposes.Tenant
            && r.RevokedReason == "platform_login");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlatformLogin_RememberMeMode_IssuesPlatformFamily_RefreshRotatesAndPreservesMode(bool rememberMe)
    {
        var login = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: rememberMe)));

        Assert.False(string.IsNullOrWhiteSpace(login.RefreshToken));
        Assert.Equal(rememberMe, login.RefreshPersistent);
        var row = await SingleTokenRowAsync(login.RefreshToken!);
        Assert.Equal(RefreshTokenPurposes.Platform, row.Purpose);
        Assert.Equal(rememberMe, row.Persistent);
        Assert.Null(row.RevokedAt);
        // The inner tenant-purpose token is still revoked, never usable.
        Assert.Contains(await AllTokenRowsAsync(), r =>
            r.Purpose == RefreshTokenPurposes.Tenant && r.RevokedReason == "platform_login");

        var refreshed = ResultAssert.Ok(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken));

        Assert.False(string.IsNullOrWhiteSpace(refreshed.AccessToken));
        Assert.NotEqual(login.RefreshToken, refreshed.RefreshToken);
        Assert.Equal(rememberMe, refreshed.RefreshPersistent);
        var newRow = await SingleTokenRowAsync(refreshed.RefreshToken!);
        Assert.Equal(row.FamilyId, newRow.FamilyId);
        Assert.Equal(RefreshTokenPurposes.Platform, newRow.Purpose);
        Assert.Equal(rememberMe, newRow.Persistent);
        Assert.NotNull((await SingleTokenRowAsync(login.RefreshToken!)).RevokedAt);
        Assert.Null(newRow.RevokedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlatformLogoutFamily_RevokesFamily_InBothModes(bool rememberMe)
    {
        var login = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: rememberMe)));

        ResultAssert.Ok(await CreatePlatformAuthService()
            .RevokePlatformRefreshFamilyAsync(login.RefreshToken));

        ResultAssert.Fails(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
        var row = await SingleTokenRowAsync(login.RefreshToken!);
        Assert.NotNull(row.RevokedAt);
        Assert.Equal(RefreshTokenRevokedReasons.Logout, row.RevokedReason);
    }

    [Fact]
    public async Task PlatformRefresh_RefusesNonMember()
    {
        var login = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)));

        _members.IsMember = false;
        ResultAssert.Fails(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
    }

    [Fact]
    public async Task PlatformRefresh_RefusesMfaPostureViolation()
    {
        // Staff is not MFA-enrolled; login under the D-145 optional
        // posture, then refresh under RequireMfa must refuse with the
        // enrollment signal, exactly like login (B8).
        var login = ResultAssert.Ok(await CreatePlatformAuthService(requireMfa: false).LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)));

        ResultAssert.Fails(await CreatePlatformAuthService(requireMfa: true).RefreshAsync(login.RefreshToken),
            IdentityErrorKind.Forbidden, "auth.mfa_enrollment_required");
    }

    // ---- AUTH-BE-01: concurrent rotation is a retryable 409 ----

    [Fact]
    public async Task TenantRefresh_ConcurrentRotationWithinGrace_Is409_FamilyAlive_RetryWithRotatedTokenSucceeds()
    {
        var login = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword }));
        var rotated = ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken }));

        // The losing tab re-presents the just-rotated token inside grace.
        ResultAssert.Fails(await CreateAuthService().RefreshAsync(
                new RefreshTokenRequest { RefreshToken = login.RefreshToken }),
            IdentityErrorKind.Conflict, "auth.refresh_concurrent");

        // Family alive: retrying with the rotated token succeeds.
        ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = rotated.RefreshToken }));
    }

    [Fact]
    public async Task TenantRefresh_ReplayAfterGrace_Is401_AndFamilyRevoked()
    {
        var login = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword }));
        var rotated = ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken }));

        _env.Time.Advance(TimeSpan.FromSeconds(31)); // beyond the 30s grace (B-6)
        ResultAssert.Fails(await CreateAuthService().RefreshAsync(
                new RefreshTokenRequest { RefreshToken = login.RefreshToken }),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");

        // Replay revoked the whole family, successor included.
        ResultAssert.Fails(await CreateAuthService().RefreshAsync(
                new RefreshTokenRequest { RefreshToken = rotated.RefreshToken }),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
    }

    [Fact]
    public async Task PlatformRefresh_ConcurrentRotationWithinGrace_Is409_FamilyAlive()
    {
        var login = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)));
        var rotated = ResultAssert.Ok(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken));

        ResultAssert.Fails(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken),
            IdentityErrorKind.Conflict, "auth.refresh_concurrent");

        ResultAssert.Ok(await CreatePlatformAuthService().RefreshAsync(rotated.RefreshToken));
    }

    [Fact]
    public async Task PlatformRefresh_ReplayAfterGrace_Is401_AndFamilyRevoked()
    {
        var login = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)));
        var rotated = ResultAssert.Ok(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken));

        _env.Time.Advance(TimeSpan.FromSeconds(31)); // beyond the 30s grace (B-6)
        ResultAssert.Fails(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
        ResultAssert.Fails(await CreatePlatformAuthService().RefreshAsync(rotated.RefreshToken),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
    }

    // ---- MFA confirm: AUTH-BE-02 rememberMe + AUTH-PL-10 revocation ----

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlatformConfirm_RememberMeMode_IssuesLikeLogin_AndRevokesPreEnrollmentFamily(bool? rememberMe)
    {
        // A remembered platform family minted under password-only trust.
        var preEnrollment = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)));
        var secret = await StageEnrollmentSecretAsync();

        var confirmed = ResultAssert.Ok(await CreatePlatformAuthService().ConfirmMfaEnrollmentAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, CurrentCode(secret), RememberMe: rememberMe)));

        Assert.False(string.IsNullOrWhiteSpace(confirmed.AccessToken));
        if (rememberMe is null)
        {
            Assert.Null(confirmed.RefreshToken);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(confirmed.RefreshToken));
            Assert.Equal(rememberMe.Value, confirmed.RefreshPersistent);
            var row = await SingleTokenRowAsync(confirmed.RefreshToken!);
            Assert.Equal(RefreshTokenPurposes.Platform, row.Purpose);
            Assert.Equal(rememberMe.Value, row.Persistent);
            Assert.Null(row.RevokedAt);
            // The post-enrollment family refreshes.
            ResultAssert.Ok(await CreatePlatformAuthService().RefreshAsync(confirmed.RefreshToken));
        }

        // AUTH-PL-10: the pre-enrollment cookie is dead after confirm.
        var preRow = await SingleTokenRowAsync(preEnrollment.RefreshToken!);
        Assert.NotNull(preRow.RevokedAt);
        Assert.Equal(RefreshTokenRevokedReasons.MfaEnrolled, preRow.RevokedReason);
        ResultAssert.Fails(await CreatePlatformAuthService().RefreshAsync(preEnrollment.RefreshToken),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
    }

    [Fact]
    public async Task PlatformConfirm_WithTenantAudienceSessionPresented_IsRefused()
    {
        // AUTH-PL-01 defense-in-depth: anonymous confirm is the
        // setup-with-token flow, but a presented tenant-audience session
        // (even carrying platform_admin) must not confirm enrollment.
        var secret = await StageEnrollmentSecretAsync();

        ResultAssert.Fails(
            await CreatePlatformAuthService(sessionAudience: "remember-me-tests")
                .ConfirmMfaEnrollmentAsync(new PlatformAuthRequest(
                    StaffEmail, StaffPassword, CurrentCode(secret))),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        using var db = _env.NewContext();
        var staff = await db.Users.AsNoTracking().SingleAsync(u => u.Id == _env.StaffUserId);
        Assert.False(staff.PlatformTotpEnabled);
    }

    // ---- REV-C-02: confirm bumps SecurityVersion atomically ----

    [Fact]
    public async Task PlatformConfirm_BumpsSecurityVersion_PreEnrollmentAccessTokenStale_TenantFamilySurvives()
    {
        var preEnrollment = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)));
        var tenant = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword, RememberMe = true }));
        var preSecVer = SecVerClaim(preEnrollment.AccessToken!);

        var cache = new MemoryCache(new MemoryCacheOptions());
        cache.Set(SecurityVersionCacheKeys.For(_env.StaffUserId),
            (preSecVer, true, false), TimeSpan.FromMinutes(5));

        var secret = await StageEnrollmentSecretAsync();
        var confirmed = ResultAssert.Ok(await CreatePlatformAuthService(cache: cache)
            .ConfirmMfaEnrollmentAsync(new PlatformAuthRequest(
                StaffEmail, StaffPassword, CurrentCode(secret), RememberMe: true)));

        // The enable update bumped the version: the pre-enrollment access
        // token's secver no longer matches the account (validation fails
        // closed), the confirmed session carries the new version, and the
        // cached triple was dropped.
        using (var db = _env.NewContext())
        {
            var staff = await db.Users.AsNoTracking().SingleAsync(u => u.Id == _env.StaffUserId);
            Assert.Equal(preSecVer + 1, staff.SecurityVersion);
            Assert.True(staff.PlatformTotpEnabled);
        }
        Assert.Equal(preSecVer + 1, SecVerClaim(confirmed.AccessToken!));
        Assert.False(cache.TryGetValue(SecurityVersionCacheKeys.For(_env.StaffUserId), out _));

        // Pre-enrollment platform family is dead; the TENANT family
        // survives (refresh re-reads the current version and rotates).
        ResultAssert.Fails(await CreatePlatformAuthService().RefreshAsync(preEnrollment.RefreshToken),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
        ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = tenant.RefreshToken }));
        ResultAssert.Ok(await CreatePlatformAuthService().RefreshAsync(confirmed.RefreshToken));
    }

    // ---- REV-C-06: must-change refusals, distinct, no session ----

    [Fact]
    public async Task PlatformLogin_MustChangePassword_IsDistinctRefusal_NoFamilyIssued()
    {
        await SetMustChangePasswordAsync(true);
        ResultAssert.Fails(await CreatePlatformAuthService(requireMfa: true).LoginAsync(
                new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)),
            IdentityErrorKind.Forbidden, "auth.must_change_password");
        Assert.DoesNotContain(await AllTokenRowsAsync(),
            r => r.Purpose == RefreshTokenPurposes.Platform && r.RevokedAt is null);
    }

    [Fact]
    public async Task PlatformRefresh_MustChangePassword_IsDistinctRefusal()
    {
        var login = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)));
        await SetMustChangePasswordAsync(true);
        ResultAssert.Fails(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken),
            IdentityErrorKind.Forbidden, "auth.must_change_password");
    }

    [Fact]
    public async Task PlatformConfirm_MustChangePassword_RefusesBeforeConsumingCode()
    {
        var secret = await StageEnrollmentSecretAsync();
        await SetMustChangePasswordAsync(true);
        ResultAssert.Fails(await CreatePlatformAuthService().ConfirmMfaEnrollmentAsync(
                new PlatformAuthRequest(StaffEmail, StaffPassword, CurrentCode(secret))),
            IdentityErrorKind.Forbidden, "auth.must_change_password");
        using (var db = _env.NewContext())
            Assert.False((await db.Users.AsNoTracking()
                .SingleAsync(u => u.Id == _env.StaffUserId)).PlatformTotpEnabled);

        // The TOTP step was not consumed: after rotation the same code confirms.
        await SetMustChangePasswordAsync(false);
        ResultAssert.Ok(await CreatePlatformAuthService().ConfirmMfaEnrollmentAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, CurrentCode(secret))));
    }

    private async Task SetMustChangePasswordAsync(bool value)
    {
        using var db = _env.NewContext();
        var staff = await db.Users.SingleAsync(u => u.Id == _env.StaffUserId);
        staff.MustChangePassword = value;
        await db.SaveChangesAsync();
    }

    private static int SecVerClaim(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
        var claim = doc.RootElement.GetProperty("secver");
        return claim.ValueKind == JsonValueKind.Number
            ? claim.GetInt32()
            : int.Parse(claim.GetString()!);
    }

    // ---- REV-A-03: 409 only while the family is alive; skew clamp ----

    [Fact]
    public async Task TenantRefresh_ConcurrentToken_ButFamilyDead_Is401Not409()
    {
        var login = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword }));
        var rotated = ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken }));
        // Family ends (logout with the successor) inside the grace window.
        ResultAssert.Ok(await CreateAuthService().LogoutAsync(
            new RefreshTokenRequest { RefreshToken = rotated.RefreshToken }));

        ResultAssert.Fails(await CreateAuthService().RefreshAsync(
                new RefreshTokenRequest { RefreshToken = login.RefreshToken }),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
    }

    [Fact]
    public async Task TenantRefresh_FutureRevokedAtWithinGrace_IsStill409()
    {
        var login = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword }));
        var rotated = ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken }));
        await ShiftRevokedAtAsync(login.RefreshToken, TimeSpan.FromSeconds(5));

        ResultAssert.Fails(await CreateAuthService().RefreshAsync(
                new RefreshTokenRequest { RefreshToken = login.RefreshToken }),
            IdentityErrorKind.Conflict, "auth.refresh_concurrent");
        ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = rotated.RefreshToken }));
    }

    [Fact]
    public async Task TenantRefresh_FutureRevokedAtBeyondGrace_IsReplay401()
    {
        var login = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword }));
        var rotated = ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken }));
        await ShiftRevokedAtAsync(login.RefreshToken, TimeSpan.FromSeconds(60));

        ResultAssert.Fails(await CreateAuthService().RefreshAsync(
                new RefreshTokenRequest { RefreshToken = login.RefreshToken }),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
        ResultAssert.Fails(await CreateAuthService().RefreshAsync(
                new RefreshTokenRequest { RefreshToken = rotated.RefreshToken }),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");
    }

    private async Task ShiftRevokedAtAsync(string rawToken, TimeSpan shift)
    {
        var hash = CreateTokens().HashRefreshToken(rawToken);
        using var db = _env.NewContext();
        var row = await db.RefreshTokens.SingleAsync(t => t.TokenHash == hash);
        row.RevokedAt = _env.Time.GetUtcNow().UtcDateTime + shift;
        await db.SaveChangesAsync();
    }

    // ---- cross-purpose ----

    [Fact]
    public async Task CrossPurpose_TenantTokenAtPlatformRefresh_Refused_FamilyStaysAlive()
    {
        var login = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword, RememberMe = true }));

        ResultAssert.Fails(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");

        // Refusal only: the tenant family was not revoked and still refreshes.
        ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken }));
    }

    [Fact]
    public async Task CrossPurpose_PlatformTokenAtTenantRefresh_Refused_FamilyStaysAlive()
    {
        var login = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: false)));

        ResultAssert.Fails(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = login.RefreshToken! }),
            IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token");

        ResultAssert.Ok(await CreatePlatformAuthService().RefreshAsync(login.RefreshToken));
    }

    [Fact]
    public async Task CrossPurpose_LogoutSurfaces_DoNotRevokeTheOtherFamily()
    {
        var tenant = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword }));
        var platform = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)));

        // Each logout surface presented with the other surface's token.
        ResultAssert.Ok(await CreateAuthService().LogoutAsync(
            new RefreshTokenRequest { RefreshToken = platform.RefreshToken! }));
        ResultAssert.Ok(await CreatePlatformAuthService()
            .RevokePlatformRefreshFamilyAsync(tenant.RefreshToken));

        Assert.Null((await SingleTokenRowAsync(tenant.RefreshToken)).RevokedAt);
        Assert.Null((await SingleTokenRowAsync(platform.RefreshToken!)).RevokedAt);
    }

    [Fact]
    public async Task RefreshTokens_NeverSerializeIntoJsonBodies()
    {
        var tenant = ResultAssert.Ok(await CreateAuthService().LoginAsync(
            new LoginRequest { Email = StaffEmail, Password = StaffPassword, RememberMe = false }));
        var platform = ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(
            new PlatformAuthRequest(StaffEmail, StaffPassword, RememberMe: true)));

        var tenantJson = JsonSerializer.Serialize(tenant);
        var platformJson = JsonSerializer.Serialize(platform);
        Assert.DoesNotContain(tenant.RefreshToken, tenantJson);
        Assert.DoesNotContain(platform.RefreshToken!, platformJson);
        Assert.DoesNotContain("RefreshToken", tenantJson);
        Assert.DoesNotContain("RefreshToken", platformJson);

        // FA-SEC-08: the REFRESH responses (same DTOs the endpoints return
        // after setting the rotated HttpOnly cookie) are equally clean —
        // neither the field name nor the rotated token value appears.
        var tenantRefreshed = ResultAssert.Ok(await CreateAuthService().RefreshAsync(
            new RefreshTokenRequest { RefreshToken = tenant.RefreshToken }));
        var platformRefreshed = ResultAssert.Ok(
            await CreatePlatformAuthService().RefreshAsync(platform.RefreshToken));
        var tenantRefreshJson = JsonSerializer.Serialize(tenantRefreshed);
        var platformRefreshJson = JsonSerializer.Serialize(platformRefreshed);
        Assert.DoesNotContain(tenantRefreshed.RefreshToken, tenantRefreshJson);
        Assert.DoesNotContain(platformRefreshed.RefreshToken!, platformRefreshJson);
        Assert.DoesNotContain("RefreshToken", tenantRefreshJson);
        Assert.DoesNotContain("RefreshToken", platformRefreshJson);
        Assert.DoesNotContain("refreshToken", tenantRefreshJson);
        Assert.DoesNotContain("refreshToken", platformRefreshJson);

        // FA-SEC-08 contract the FE session layer relies on: removing the
        // refresh token from the body must not take the rest of the
        // session payload with it — access token (and, tenant-side, the
        // user) still serialize on login AND refresh, both planes.
        foreach (var json in new[] { tenantJson, tenantRefreshJson })
        {
            using var doc = JsonDocument.Parse(json);
            Assert.False(string.IsNullOrWhiteSpace(
                doc.RootElement.GetProperty("AccessToken").GetString()));
            Assert.True(doc.RootElement.TryGetProperty("User", out _));
            Assert.False(doc.RootElement.TryGetProperty("RefreshToken", out _));
            Assert.False(doc.RootElement.TryGetProperty("RefreshTokenExpiresAt", out _));
        }
        foreach (var json in new[] { platformJson, platformRefreshJson })
        {
            using var doc = JsonDocument.Parse(json);
            Assert.False(string.IsNullOrWhiteSpace(
                doc.RootElement.GetProperty("AccessToken").GetString()));
            Assert.False(doc.RootElement.TryGetProperty("RefreshToken", out _));
            Assert.False(doc.RootElement.TryGetProperty("RefreshTokenExpiresAt", out _));
        }
    }

    // ---- harness ----

    private JwtOptions Jwt() => new()
    {
        SigningKey = TestJwtKey,
        Issuer = "remember-me-tests",
        Audience = "remember-me-tests",
        PlatformAudience = "platform",
    };

    private TokenService CreateTokens() => new(Options.Create(Jwt()), _env.Time);

    private IAuthService CreateAuthService()
    {
        var db = _env.NewContext();
        var tokens = CreateTokens();
        var sessions = new SessionIssuer(
            tokens, new RefreshTokenRepository(db), _env.Time,
            Enumerable.Empty<ITokenClaimsContributor>(), Options.Create(Jwt()));
        return new AuthService(
            new UserRepository(db), new RefreshTokenRepository(db), _env.Hasher,
            tokens, sessions, new FakeCurrentUserService(),
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = false }),
            _env.LockoutOptions, _env.Time, new FakeLoginRiskGate(),
            NullLogger<AuthService>.Instance);
    }

    private IPlatformAuthService CreatePlatformAuthService(bool requireMfa = false, string? sessionAudience = null, IMemoryCache? cache = null)
    {
        var db = _env.NewContext();
        var userRepository = new UserRepository(db);
        var refreshTokenRepository = new RefreshTokenRepository(db);
        var tokens = CreateTokens();
        var sessions = new SessionIssuer(
            tokens, refreshTokenRepository, _env.Time,
            Enumerable.Empty<ITokenClaimsContributor>(), Options.Create(Jwt()));
        var auth = new AuthService(
            userRepository, refreshTokenRepository, _env.Hasher,
            tokens, sessions, new FakeCurrentUserService(),
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = false }),
            _env.LockoutOptions, _env.Time, new FakeLoginRiskGate(),
            NullLogger<AuthService>.Instance);

        var totpCtor = TotpType.GetConstructor(
            [typeof(IOptions<JwtOptions>), typeof(TimeProvider), typeof(IOptions<PlatformTotpOptions>)])!;
        var totp = totpCtor.Invoke(
        [
            Options.Create(Jwt()), _env.Time,
            Options.Create(new PlatformTotpOptions { RequireMfa = requireMfa })
        ]);

        var loggerMember = typeof(NullLogger<>).MakeGenericType(PlatformAuthType)
            .GetMember("Instance", BindingFlags.Public | BindingFlags.Static).First();
        object? nullLogger = loggerMember switch
        {
            PropertyInfo prop => prop.GetValue(null),
            FieldInfo field => field.GetValue(null),
            _ => null
        };

        var ctor = PlatformAuthType.GetConstructors().Single();
        var service = ctor.Invoke(
        [
            auth, userRepository, refreshTokenRepository, tokens,
            totp, _members, db,
            Options.Create(Jwt()),
            Options.Create(new PlatformTotpOptions { RequireMfa = requireMfa }),
            _env.Time, new FakeIdentityAdminAuthorizer(), new FakeCurrentUserService(),
            nullLogger, new StubAuditRecorder(),
            new PlatformTokenRevocation(new MemoryCache(new MemoryCacheOptions())),
            SessionAccessor(sessionAudience), cache, new PlatformAuthRequestValidator()
        ]);
        return (IPlatformAuthService)service;
    }

    private TestHttpContextAccessor SessionAccessor(string? audience)
    {
        if (audience is null)
            return new TestHttpContextAccessor();
        return new TestHttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[]
                    {
                        new Claim("sub", _env.StaffUserId.ToString()),
                        new Claim("aud", audience),
                        new Claim("platform_admin", "true"),
                    }, "test"))
            }
        };
    }

    /// <summary>Stages a not-yet-enabled TOTP secret exactly as
    /// BeginEnrollmentCoreAsync leaves it, returning the raw secret.</summary>
    private async Task<string> StageEnrollmentSecretAsync()
    {
        var totpCtor = TotpType.GetConstructor(
            [typeof(IOptions<JwtOptions>), typeof(TimeProvider), typeof(IOptions<PlatformTotpOptions>)])!;
        var totp = totpCtor.Invoke(
        [
            Options.Create(Jwt()), _env.Time,
            Options.Create(new PlatformTotpOptions())
        ]);
        var secret = (string)TotpType.GetMethod("CreateSecret")!.Invoke(totp, null)!;
        var protectedSecret = (string)TotpType.GetMethod("ProtectSecret")!.Invoke(totp, [secret])!;
        using var db = _env.NewContext();
        var staff = await db.Users.SingleAsync(u => u.Id == _env.StaffUserId);
        staff.PlatformTotpSecret = protectedSecret;
        staff.PlatformTotpEnabled = false;
        staff.PlatformTotpLastUsedStep = null;
        await db.SaveChangesAsync();
        return secret;
    }

    private string CurrentCode(string secret)
        => CodeForStep(secret, _env.Time.GetUtcNow().ToUnixTimeSeconds() / 30);

    private static string CodeForStep(string secret, long step)
    {
        var key = Base32Decode(secret);
        var counter = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        var hash = HMACSHA1.HashData(key, counter);
        var index = hash[^1] & 0x0f;
        var value = (BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(index, 4)) & 0x7fffffff) % 1_000_000;
        return value.ToString("D6");
    }

    private static byte[] Base32Decode(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        uint buffer = 0;
        var bits = 0;
        foreach (var raw in text.TrimEnd('='))
        {
            buffer = (buffer << 5) | (uint)alphabet.IndexOf(char.ToUpperInvariant(raw));
            bits += 5;
            if (bits < 8) continue;
            bytes.Add((byte)(buffer >> (bits - 8)));
            bits -= 8;
        }
        return bytes.ToArray();
    }

    private async Task<RefreshToken> SingleTokenRowAsync(string rawToken)
    {
        var hash = CreateTokens().HashRefreshToken(rawToken);
        using var db = _env.NewContext();
        return await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == hash);
    }

    private async Task<List<RefreshToken>> AllTokenRowsAsync()
    {
        using var db = _env.NewContext();
        return await db.RefreshTokens.AsNoTracking()
            .Where(t => t.UserId == _env.StaffUserId).ToListAsync();
    }

    private sealed class ToggleMemberProvider : IPlatformMemberProvider
    {
        public bool IsMember { get; set; } = true;
        public Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(IsMember);
    }

    private sealed class StubAuditRecorder : IIdentityAuditRecorder
    {
        public Task RecordAsync(string eventType, Guid? userId, string? attemptedIdentifier, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
