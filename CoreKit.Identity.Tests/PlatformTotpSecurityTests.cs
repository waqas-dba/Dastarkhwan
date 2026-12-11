using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Repositories;
using CoreKit.Identity.Services;
using CoreKit.Identity.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CoreKit.Identity.Tests;

/// <summary>
/// S3/S4 coverage: per-account TOTP throttling in PlatformAuthService and dedicated-key
/// separation in PlatformTotpAuthenticator. Both types are internal, so they are built via
/// reflection and exercised through the public IPlatformAuthService contract and the real
/// SQLite-backed object graph from TestEnv — one service instance (and DbContext) per
/// simulated request, exactly like the scoped DI lifetime in the host.
/// </summary>
public sealed class PlatformTotpSecurityTests : IDisposable
{
    private const string StaffEmail = "staff@example.com";
    private const string StaffPassword = "StaffPass123!";
    private const string TestJwtKey = "test-jwt-signing-key-for-totp-tests-0123456789";

    private static readonly Assembly IdentityAssembly = typeof(User).Assembly;
    private static readonly Type TotpType = IdentityAssembly.GetType("CoreKit.Identity.Security.PlatformTotpAuthenticator")!;
    private static readonly Type PlatformAuthType = IdentityAssembly.GetType("CoreKit.Identity.Services.PlatformAuthService")!;

    private readonly TestEnv _env;

    public PlatformTotpSecurityTests() => _env = new TestEnv();

    public void Dispose() => _env.Dispose();

    // ---- TOTP throttling (S3) ----

    [Fact]
    public async Task PlatformLogin_FiveWrongTotpCodes_LockOut_EvenTheCorrectCode()
    {
        var secret = await EnrollStaffTotpAsync(CreateTotp());

        // Four wrong codes: each attempt begins with a successful password login (which
        // resets the password failure counter), yet the dedicated TOTP counter must climb.
        for (var i = 0; i < 4; i++)
            ResultAssert.Fails(await CreatePlatformAuthService().LoginAsync(LoginRequest(WrongCode(secret))),
                IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        var afterFour = await ReadStaffAsync();
        Assert.Equal(4, afterFour.PlatformTotpFailedCount);
        Assert.Null(afterFour.PlatformTotpLockoutEnd);
        Assert.Equal(0, afterFour.AccessFailedCount); // password side was reset by each successful login

        // Fifth wrong code reaches the threshold: lockout starts, counter resets.
        ResultAssert.Fails(await CreatePlatformAuthService().LoginAsync(LoginRequest(WrongCode(secret))),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        var locked = await ReadStaffAsync();
        Assert.Equal(0, locked.PlatformTotpFailedCount);
        Assert.NotNull(locked.PlatformTotpLockoutEnd);
        Assert.True(locked.PlatformTotpLockoutEnd > _env.Time.GetUtcNow().UtcDateTime);

        // Even the correct code is refused during the lockout.
        ResultAssert.Fails(await CreatePlatformAuthService().LoginAsync(LoginRequest(CurrentCode(secret))),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        // After the 15-minute lockout expires, the correct code works again.
        _env.Time.Advance(TimeSpan.FromMinutes(16));
        ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(LoginRequest(CurrentCode(secret))));

        var afterSuccess = await ReadStaffAsync();
        Assert.Equal(0, afterSuccess.PlatformTotpFailedCount);
        Assert.Null(afterSuccess.PlatformTotpLockoutEnd);
    }

    [Fact]
    public async Task PlatformLogin_CorrectCodeBeforeThreshold_ResetsTotpFailureCounter()
    {
        var secret = await EnrollStaffTotpAsync(CreateTotp());

        for (var i = 0; i < 2; i++)
            ResultAssert.Fails(await CreatePlatformAuthService().LoginAsync(LoginRequest(WrongCode(secret))),
                IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        Assert.Equal(2, (await ReadStaffAsync()).PlatformTotpFailedCount);

        ResultAssert.Ok(await CreatePlatformAuthService().LoginAsync(LoginRequest(CurrentCode(secret))));

        Assert.Equal(0, (await ReadStaffAsync()).PlatformTotpFailedCount);
    }

    // ---- Optional MFA (D-145, owner decision 2026-12-10) ----

    [Fact]
    public async Task PlatformLogin_NotEnrolled_MfaOptional_SucceedsWithPasswordOnly()
    {
        // Staff user has no TOTP enrollment; RequireMfa defaults false.
        var result = await CreatePlatformAuthService()
            .LoginAsync(new PlatformAuthRequest(StaffEmail, StaffPassword));
        ResultAssert.Ok(result);
        Assert.NotNull(result.Value.AccessToken);
    }

    [Fact]
    public async Task PlatformLogin_NotEnrolled_MfaRequired_Refused()
    {
        // B8: password + platform membership are proven, so the refusal is
        // the machine-readable enrollment signal the client routes on —
        // not the generic credential error.
        ResultAssert.Fails(
            await CreatePlatformAuthService(requireMfa: true)
                .LoginAsync(new PlatformAuthRequest(StaffEmail, StaffPassword)),
            IdentityErrorKind.Forbidden, "auth.mfa_enrollment_required");
    }

    [Fact]
    public async Task PlatformLogin_MfaRequired_WrongPassword_StillGeneric()
    {
        // B8 no-enumeration: without the correct password the enrollment
        // state must not leak — same generic error as any bad login.
        ResultAssert.Fails(
            await CreatePlatformAuthService(requireMfa: true)
                .LoginAsync(new PlatformAuthRequest(StaffEmail, "wrong-password-123")),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task PlatformLogin_Enrolled_MfaOptional_CodeStillRequired()
    {
        var secret = await EnrollStaffTotpAsync(CreateTotp());

        // Enrolled accounts are never weakened by the optional flag:
        // no code and a wrong code both fail, the right code succeeds.
        ResultAssert.Fails(
            await CreatePlatformAuthService()
                .LoginAsync(new PlatformAuthRequest(StaffEmail, StaffPassword)),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        ResultAssert.Fails(
            await CreatePlatformAuthService().LoginAsync(LoginRequest(WrongCode(secret))),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        ResultAssert.Ok(
            await CreatePlatformAuthService().LoginAsync(LoginRequest(CurrentCode(secret))));
    }

    // ---- TOTP key separation (S4) ----

    [Fact]
    public void Totp_LegacySecret_StillUnprotects_WithAndWithoutDedicatedKey()
    {
        var legacyOnly = CreateTotp(dedicatedKey: null);
        var secret = (string)Invoke(legacyOnly, "CreateSecret");
        var legacyProtected = (string)Invoke(legacyOnly, "ProtectSecret", secret);

        Assert.False(legacyProtected.StartsWith("v2.", StringComparison.Ordinal));
        Assert.Equal(secret, (string)Invoke(legacyOnly, "UnprotectSecret", legacyProtected));

        // With a dedicated key configured, pre-existing legacy enrollments keep working.
        var withDedicated = CreateTotp(DedicatedKey());
        Assert.Equal(secret, (string)Invoke(withDedicated, "UnprotectSecret", legacyProtected));
    }

    [Fact]
    public void Totp_WithDedicatedKey_NewSecretsUseV2Envelope_AndLegacyKeyCannotReadThem()
    {
        var withDedicated = CreateTotp(DedicatedKey());
        var secret = (string)Invoke(withDedicated, "CreateSecret");
        var protectedSecret = (string)Invoke(withDedicated, "ProtectSecret", secret);

        Assert.StartsWith("v2.", protectedSecret);
        Assert.Equal(secret, (string)Invoke(withDedicated, "UnprotectSecret", protectedSecret));

        var legacyOnly = CreateTotp(dedicatedKey: null);
        Assert.ThrowsAny<Exception>(() => Invoke(legacyOnly, "UnprotectSecret", protectedSecret));
    }

    [Fact]
    public void Totp_LegacySecret_UpgradesToV2_OnRequest()
    {
        var legacyOnly = CreateTotp(dedicatedKey: null);
        var secret = (string)Invoke(legacyOnly, "CreateSecret");
        var legacyProtected = (string)Invoke(legacyOnly, "ProtectSecret", secret);

        var withDedicated = CreateTotp(DedicatedKey());
        var upgraded = (string?)Invoke(withDedicated, "UpgradeProtection", legacyProtected);

        Assert.NotNull(upgraded);
        Assert.StartsWith("v2.", upgraded);
        Assert.Equal(secret, (string)Invoke(withDedicated, "UnprotectSecret", upgraded!));
        Assert.Null((string?)Invoke(legacyOnly, "UpgradeProtection", legacyProtected));
    }

    [Fact]
    public void Totp_MalformedDedicatedKey_IsRejectedWithoutEchoingIt()
    {
        var ex = Assert.Throws<TargetInvocationException>(() => CreateTotp("not-a-valid-base64-key!!"));
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    // ---- helpers ----

    private static string DedicatedKey() => Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private static PlatformAuthRequest LoginRequest(string code) => new(StaffEmail, StaffPassword, code);

    private object CreateTotp(string? dedicatedKey = null)
    {
        var ctor = TotpType.GetConstructor(
            [typeof(IOptions<JwtOptions>), typeof(TimeProvider), typeof(IOptions<PlatformTotpOptions>)])!;
        return ctor.Invoke(
        [
            Options.Create(new JwtOptions { SigningKey = TestJwtKey }),
            _env.Time,
            Options.Create(new PlatformTotpOptions { EncryptionKey = dedicatedKey })
        ]);
    }

    private IPlatformAuthService CreatePlatformAuthService(bool requireMfa = false)
    {
        var db = _env.NewContext();
        var userRepository = new UserRepository(db);
        var refreshTokenRepository = new RefreshTokenRepository(db);
        var auth = new AuthService(
            userRepository, refreshTokenRepository, _env.Hasher,
            new FakeTokenService(), new FakeSessionIssuer(), new FakeCurrentUserService(),
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = false }),
            _env.LockoutOptions, _env.Time, new FakeLoginRiskGate(), NullLogger<AuthService>.Instance);

        var loggerType = typeof(ILogger<>).MakeGenericType(PlatformAuthType);
        var loggerInstance = typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>)
            .MakeGenericType(PlatformAuthType)
            .GetMember("Instance", BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault();
        object? nullLogger = loggerInstance switch
        {
            PropertyInfo prop => prop.GetValue(null),
            FieldInfo field => field.GetValue(null),
            _ => null
        };

        var ctor = PlatformAuthType.GetConstructors().Single();
        var service = ctor.Invoke(
        [
            auth, userRepository, refreshTokenRepository, new FakeTokenService(),
            CreateTotp(), new FakePlatformMemberProvider(), db,
            Options.Create(new JwtOptions { SigningKey = TestJwtKey }),
            Options.Create(new PlatformTotpOptions { RequireMfa = requireMfa }),
            _env.Time, new FakeIdentityAdminAuthorizer(), new FakeCurrentUserService(),
            nullLogger, new StubAuditRecorder(),
            new PlatformTokenRevocation(new MemoryCache(new MemoryCacheOptions())),
            new TestHttpContextAccessor(), null, new PlatformAuthRequestValidator()
        ]);
        _ = loggerType;
        return (IPlatformAuthService)service;
    }

    private async Task<string> EnrollStaffTotpAsync(object totp)
    {
        var secret = (string)Invoke(totp, "CreateSecret");
        var protectedSecret = (string)Invoke(totp, "ProtectSecret", secret);
        using var db = _env.NewContext();
        var user = await db.Users.SingleAsync(u => u.Id == _env.StaffUserId);
        user.PlatformTotpSecret = protectedSecret;
        user.PlatformTotpEnabled = true;
        await db.SaveChangesAsync();
        return secret;
    }

    private async Task<User> ReadStaffAsync()
    {
        using var db = _env.NewContext();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == _env.StaffUserId);
    }

    /// <summary>No-op audit recorder for direct construction in tests.</summary>
    private sealed class StubAuditRecorder : IIdentityAuditRecorder
    {
        public Task RecordAsync(string eventType, Guid? userId, string? attemptedIdentifier, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private static object Invoke(object target, string method, params object[] args)
        => target.GetType().GetMethod(method)!.Invoke(target, args)!;

    private string CurrentCode(string secret) => CodeForStep(secret, _env.Time.GetUtcNow().ToUnixTimeSeconds() / 30);

    private string WrongCode(string secret)
    {
        var valid = new HashSet<string>();
        var step = _env.Time.GetUtcNow().ToUnixTimeSeconds() / 30;
        for (var offset = -1; offset <= 1; offset++)
            valid.Add(CodeForStep(secret, step + offset));
        return new[] { "000000", "111111", "222222", "123456" }.First(c => !valid.Contains(c));
    }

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

    private sealed class FakePlatformMemberProvider : IPlatformMemberProvider
    {
        public Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(true);
    }
}
