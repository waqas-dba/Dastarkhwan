using System.Reflection;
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

    private IPlatformAuthService CreatePlatformAuthService(bool requireMfa = false)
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
            new TestHttpContextAccessor(), null, new PlatformAuthRequestValidator()
        ]);
        return (IPlatformAuthService)service;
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
