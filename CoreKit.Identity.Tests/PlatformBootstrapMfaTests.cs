using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using CoreKit.Identity.Repositories;
using CoreKit.Identity.Seeding;
using CoreKit.Identity.Tests.Support;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CoreKit.Identity.Tests;

/// <summary>
/// Phase 2 Lane C: the first-platform-admin MFA bootstrap. Production runs
/// with Identity:PlatformTotp:RequireMfa on (D-145), so the first admin
/// could neither sign in (not enrolled) nor enroll (enrollment needs an
/// existing platform session or a DIFFERENT admin's token). The seed
/// ceremony now provisions a one-time, operator-generated enrollment
/// token — hash-only at rest, expiring, single-use, audited — and refuses
/// to create the admin at all when RequireMfa is on and no token was
/// supplied. No RequireMfa-off window, no password-only enrollment
/// (audit A-04 stands), no default password.
/// </summary>
public sealed class PlatformBootstrapMfaTests : IDisposable
{
    private const string AdminEmail = "first-admin@example.com";
    private const string AdminPassword = "FirstAdminPass123!";
    private const string AdminMobile = "+923001000099";
    // Runtime-constructed, never a committed literal (secret-scanner
    // discipline, the PlatformEnrollmentTokenTests pattern).
    private static readonly string BootstrapToken =
        Convert.ToBase64String(Enumerable.Repeat((byte)11, 32).ToArray());
    private static readonly string TestJwtKey =
        Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private static readonly Assembly IdentityAssembly = typeof(User).Assembly;
    private static readonly Type PlatformAuthType =
        IdentityAssembly.GetType("CoreKit.Identity.Services.PlatformAuthService")!;
    private static readonly Type TotpType =
        IdentityAssembly.GetType("CoreKit.Identity.Security.PlatformTotpAuthenticator")!;

    private readonly TestEnv _env;
    private readonly TestMemberProvider _members = new();
    private readonly RecordingAuditRecorder _audit = new();

    public PlatformBootstrapMfaTests() => _env = new TestEnv();

    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Seed_with_require_mfa_and_token_stores_only_the_hash_with_expiry_and_audits()
    {
        var adminId = await SeedAsync(requireMfa: true, BootstrapToken);

        Assert.NotNull(adminId);
        var admin = await ReadUserAsync(adminId!.Value);
        Assert.NotNull(admin.EnrollmentToken);
        Assert.NotEqual(BootstrapToken, admin.EnrollmentToken);
        Assert.Equal(OpaqueToken.Hash(BootstrapToken), admin.EnrollmentToken);
        Assert.Equal(_env.Time.GetUtcNow().UtcDateTime.AddHours(24), admin.EnrollmentTokenExpiresAt);
        Assert.False(admin.PlatformTotpEnabled);
        // AUTH-PL-04 (auth mission): the seed password must be rotated
        // before any platform path, setup-with-token included.
        Assert.True(admin.MustChangePassword);
        Assert.Contains(IdentityAuditEventTypes.EnrollmentInitiated, _audit.Events);
        Assert.DoesNotContain(_audit.Identifiers, id => id is not null && id.Contains(BootstrapToken));
    }

    [Fact]
    public async Task Seed_with_require_mfa_but_no_token_refuses_and_creates_nobody()
    {
        var seeder = CreateSeeder(requireMfa: true, token: null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => seeder.SeedAsync());

        Assert.Contains("MfaEnrollmentToken", error.Message);
        using var db = _env.NewContext();
        Assert.False(await db.Users.AnyAsync(
            u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail(AdminEmail)));
    }

    [Fact]
    public async Task Seed_with_a_weak_bootstrap_token_refuses_and_creates_nobody()
    {
        var seeder = CreateSeeder(requireMfa: true, token: "too-short");

        await Assert.ThrowsAsync<InvalidOperationException>(() => seeder.SeedAsync());

        using var db = _env.NewContext();
        Assert.False(await db.Users.AnyAsync(
            u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail(AdminEmail)));
    }

    [Fact]
    public async Task Seed_without_require_mfa_and_no_token_still_works_for_development()
    {
        var adminId = await SeedAsync(requireMfa: false, token: null);

        Assert.NotNull(adminId);
        var admin = await ReadUserAsync(adminId!.Value);
        Assert.Null(admin.EnrollmentToken);
    }

    [Fact]
    public async Task First_admin_completes_mandatory_enrollment_with_the_bootstrap_token()
    {
        var adminId = (await SeedAsync(requireMfa: true, BootstrapToken))!.Value;
        _members.Members.Add(adminId);
        var request = new PlatformAuthRequest(AdminEmail, AdminPassword);

        // AUTH-PL-04 first: the seed password must be rotated (tenant
        // login -> change-password; pinned over HTTP in
        // AuthMissionBootstrapCeremonyHttpTests) before ANY platform
        // path. The refusal is distinct and the token is preserved.
        ResultAssert.Fails(await CreateService().LoginAsync(request),
            IdentityErrorKind.Forbidden, "auth.must_change_password");
        ResultAssert.Fails(
            await CreateService().BeginMfaEnrollmentWithTokenAsync(request, BootstrapToken),
            IdentityErrorKind.Forbidden, "auth.must_change_password");
        Assert.NotNull((await ReadUserAsync(adminId)).EnrollmentToken);
        await RotateSeedPasswordAsync(adminId);

        // The deadlock state, honestly reported: correct password +
        // membership, but sign-in is refused until MFA is enrolled.
        ResultAssert.Fails(await CreateService().LoginAsync(request),
            IdentityErrorKind.Forbidden, "auth.mfa_enrollment_required");

        // Password alone still cannot enroll (audit A-04): no session
        // exists, so the session path refuses.
        ResultAssert.Fails(await CreateService().BeginMfaEnrollmentAsync(request),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        // A wrong bootstrap token refuses generically and does not
        // consume the real one.
        ResultAssert.Fails(
            await CreateService().BeginMfaEnrollmentWithTokenAsync(request, "wrong-" + BootstrapToken),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        Assert.NotNull((await ReadUserAsync(adminId)).EnrollmentToken);

        // The operator-supplied token + password begins enrollment.
        var begun = ResultAssert.Ok(
            await CreateService().BeginMfaEnrollmentWithTokenAsync(request, BootstrapToken));
        Assert.False(string.IsNullOrWhiteSpace(begun.EnrollmentUri));
        // Defect D: the manual-entry key is the same secret the QR URI
        // carries, disclosed explicitly so the setup screen never has
        // to parse it back out of the URI.
        Assert.Equal(SecretFromUri(begun.EnrollmentUri!), begun.ManualEntryKey);
        var afterBegin = await ReadUserAsync(adminId);
        Assert.Null(afterBegin.EnrollmentToken); // single-use: consumed
        Assert.False(afterBegin.PlatformTotpEnabled); // enabled only at confirmation

        // The same token can never be used again.
        ResultAssert.Fails(
            await CreateService().BeginMfaEnrollmentWithTokenAsync(request, BootstrapToken),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        // Confirmation with a real authenticator code enables MFA and
        // issues the first platform session.
        var secret = SecretFromUri(begun.EnrollmentUri!);
        var confirmed = ResultAssert.Ok(await CreateService().ConfirmMfaEnrollmentAsync(
            new PlatformAuthRequest(AdminEmail, AdminPassword, CodeForStep(secret, CurrentStep()))));
        Assert.False(string.IsNullOrWhiteSpace(confirmed.AccessToken));
        Assert.True((await ReadUserAsync(adminId)).PlatformTotpEnabled);

        // From here the ordinary rule applies: password alone is not
        // enough, password + fresh code signs in.
        ResultAssert.Fails(await CreateService().LoginAsync(request),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        var login = ResultAssert.Ok(await CreateService().LoginAsync(
            new PlatformAuthRequest(AdminEmail, AdminPassword, CodeForStep(secret, CurrentStep() + 1))));
        Assert.False(string.IsNullOrWhiteSpace(login.AccessToken));
    }

    [Fact]
    public async Task Rerunning_the_seed_ceremony_never_reissues_a_token()
    {
        var adminId = (await SeedAsync(requireMfa: true, BootstrapToken))!.Value;
        _members.Members.Add(adminId);
        var request = new PlatformAuthRequest(AdminEmail, AdminPassword);
        await RotateSeedPasswordAsync(adminId);
        ResultAssert.Ok(await CreateService().BeginMfaEnrollmentWithTokenAsync(request, BootstrapToken));

        // Seed variables left set by mistake: the identity already
        // exists, so the seeder creates nothing and issues nothing —
        // the bootstrap is self-disabling (the host additionally stops
        // calling the seeder once any platform member exists).
        var second = await SeedAsync(requireMfa: true, BootstrapToken);

        Assert.Null(second);
        Assert.Null((await ReadUserAsync(adminId)).EnrollmentToken);
    }

    // ---- helpers ----

    private async Task<Guid?> SeedAsync(bool requireMfa, string? token)
        => await CreateSeeder(requireMfa, token).SeedAsync();

    private IdentitySeeder CreateSeeder(bool requireMfa, string? token)
        => new(
            _env.NewContext(),
            _env.Hasher,
            _env.Time,
            Options.Create(new IdentitySeedOptions
            {
                Enabled = true,
                AdminEmail = AdminEmail,
                AdminMobile = AdminMobile,
                AdminPassword = AdminPassword,
                MfaEnrollmentToken = token,
            }),
            NullLogger<IdentitySeeder>.Instance,
            Options.Create(new PlatformTotpOptions { RequireMfa = requireMfa }),
            _audit);

    /// <summary>Simulates the tenant-surface change-password rotation
    /// (AUTH-PL-04) that precedes setup-with-token in the ceremony; the
    /// real rotation is pinned over HTTP in the WebHttp ceremony test.</summary>
    private async Task RotateSeedPasswordAsync(Guid id)
    {
        using var db = _env.NewContext();
        var user = await db.Users.SingleAsync(u => u.Id == id);
        user.MustChangePassword = false;
        await db.SaveChangesAsync();
    }

    private async Task<User> ReadUserAsync(Guid id)
    {
        using var db = _env.NewContext();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == id);
    }

    private IPlatformAuthService CreateService()
    {
        var db = _env.NewContext();
        var userRepository = new UserRepository(db);
        var refreshTokenRepository = new RefreshTokenRepository(db);
        var auth = new AuthService(
            userRepository, refreshTokenRepository, _env.Hasher,
            new FakeTokenService(), new FakeSessionIssuer(), new FakeCurrentUserService(),
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = false }),
            _env.LockoutOptions, _env.Time, new FakeLoginRiskGate(), NullLogger<AuthService>.Instance);

        var totpOptions = Options.Create(new PlatformTotpOptions { RequireMfa = true });
        var totpCtor = TotpType.GetConstructor(
            [typeof(IOptions<JwtOptions>), typeof(TimeProvider), typeof(IOptions<PlatformTotpOptions>)])!;
        var totp = totpCtor.Invoke(
            [Options.Create(new JwtOptions { SigningKey = TestJwtKey }), _env.Time, totpOptions]);

        var ctor = PlatformAuthType.GetConstructors().Single();
        var service = ctor.Invoke(
        [
            auth, userRepository, refreshTokenRepository, new FakeTokenService(),
            totp, _members, db,
            Options.Create(new JwtOptions { SigningKey = TestJwtKey }),
            totpOptions,
            _env.Time, new FakeIdentityAdminAuthorizer(), new FakeCurrentUserService(),
            NullLoggerFor(PlatformAuthType), _audit,
            new PlatformTokenRevocation(new MemoryCache(new MemoryCacheOptions())),
            new TestHttpContextAccessor(), null, new PlatformAuthRequestValidator()
        ]);
        return (IPlatformAuthService)service;
    }

    private static object NullLoggerFor(Type type)
    {
        var loggerType = typeof(NullLogger<>).MakeGenericType(type);
        return loggerType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
            ?? loggerType.GetField("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
    }

    private static string SecretFromUri(string uri)
    {
        var query = uri[(uri.IndexOf('?') + 1)..];
        foreach (var pair in query.Split('&'))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2 && parts[0] == "secret")
                return Uri.UnescapeDataString(parts[1]);
        }
        throw new InvalidOperationException("Enrollment URI carried no secret.");
    }

    private long CurrentStep() => _env.Time.GetUtcNow().ToUnixTimeSeconds() / 30;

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

    private sealed class TestMemberProvider : IPlatformMemberProvider
    {
        public HashSet<Guid> Members { get; } = new();

        public Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(Members.Contains(userId));
    }

    private sealed class RecordingAuditRecorder : IIdentityAuditRecorder
    {
        public List<string> Events { get; } = new();
        public List<string?> Identifiers { get; } = new();

        public Task RecordAsync(string eventType, Guid? userId, string? attemptedIdentifier, CancellationToken ct = default)
        {
            Events.Add(eventType);
            Identifiers.Add(attemptedIdentifier);
            return Task.CompletedTask;
        }
    }
}
