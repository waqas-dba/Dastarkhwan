using System.Reflection;
using CoreKit.Identity.Repositories;
using CoreKit.Identity.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CoreKit.Identity.Tests;

/// <summary>
/// SEC-04 (D-102) coverage: the MFA enrollment token on the house stored-token
/// standard — SHA-256 hash at rest, options-driven expiry, single-use atomic
/// consumption, admin issuance gated exactly like MFA reset, and the SAME
/// password + captcha + membership + active authentication as the password
/// path before enrollment begins. PlatformAuthService is internal, so it is
/// built via reflection over the real SQLite object graph from TestEnv — one
/// service instance (and DbContext) per simulated request, exactly like the
/// scoped DI lifetime in the host (the PlatformTotpSecurityTests pattern).
/// </summary>
public sealed class PlatformEnrollmentTokenTests : IDisposable
{
    private const string StaffEmail = "staff@example.com";
    private const string StaffPassword = "StaffPass123!";
    // Runtime-constructed, never a committed literal — the DedicatedKey pattern
    // in PlatformTotpSecurityTests: a high-entropy key literal in source trips
    // the secret scanner even though this is a throwaway test-only key.
    private static readonly string TestJwtKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private static readonly Assembly IdentityAssembly = typeof(User).Assembly;
    private static readonly Type PlatformAuthType = IdentityAssembly.GetType("CoreKit.Identity.Services.PlatformAuthService")!;
    private static readonly Type TotpType = IdentityAssembly.GetType("CoreKit.Identity.Security.PlatformTotpAuthenticator")!;

    private readonly TestEnv _env;
    private readonly TestMemberProvider _members = new();
    private readonly RecordingAuditRecorder _audit = new();

    public PlatformEnrollmentTokenTests()
    {
        _env = new TestEnv();
        _members.Members.Add(_env.OwnerUserId);
        _members.Members.Add(_env.StaffUserId);
    }

    public void Dispose() => _env.Dispose();

    // ---- issuance ----

    [Fact]
    public async Task Issue_stores_the_hash_not_the_raw_token_with_a_24h_expiry()
    {
        var raw = ResultAssert.Ok(await CreateService(actorId: _env.OwnerUserId)
            .IssueEnrollmentTokenAsync(_env.StaffUserId));

        Assert.False(string.IsNullOrWhiteSpace(raw));
        var staff = await ReadUserAsync(_env.StaffUserId);
        Assert.NotNull(staff.EnrollmentToken);
        Assert.NotEqual(raw, staff.EnrollmentToken);
        Assert.Equal(OpaqueToken.Hash(raw), staff.EnrollmentToken);
        Assert.Equal(_env.Time.GetUtcNow().UtcDateTime.AddHours(24), staff.EnrollmentTokenExpiresAt);
        Assert.Contains(IdentityAuditEventTypes.EnrollmentInitiated, _audit.Events);
    }

    [Fact]
    public async Task Issue_is_forbidden_without_the_admin_operation()
    {
        var result = await CreateService(actorId: _env.OwnerUserId, adminAllowed: false)
            .IssueEnrollmentTokenAsync(_env.StaffUserId);

        ResultAssert.Fails(result, IdentityErrorKind.Forbidden, "forbidden");
        Assert.Null((await ReadUserAsync(_env.StaffUserId)).EnrollmentToken);
    }

    [Fact]
    public async Task Issue_is_forbidden_for_the_actor_themselves()
    {
        var result = await CreateService(actorId: _env.OwnerUserId)
            .IssueEnrollmentTokenAsync(_env.OwnerUserId);

        ResultAssert.Fails(result, IdentityErrorKind.Forbidden, "forbidden");
        Assert.Null((await ReadUserAsync(_env.OwnerUserId)).EnrollmentToken);
    }

    [Fact]
    public async Task Issue_is_not_found_for_a_non_member_target()
    {
        var result = await CreateService(actorId: _env.OwnerUserId)
            .IssueEnrollmentTokenAsync(_env.InactiveUserId);

        ResultAssert.Fails(result, IdentityErrorKind.NotFound, "not_found");
        Assert.Null((await ReadUserAsync(_env.InactiveUserId)).EnrollmentToken);
    }

    // ---- completion ----

    [Fact]
    public async Task BeginWithToken_happy_path_returns_the_enrollment_uri_and_consumes_the_token()
    {
        var raw = await IssueForStaffAsync();

        var response = ResultAssert.Ok(await CreateService()
            .BeginMfaEnrollmentWithTokenAsync(StaffRequest(), raw));

        Assert.False(string.IsNullOrWhiteSpace(response.EnrollmentUri));
        var staff = await ReadUserAsync(_env.StaffUserId);
        Assert.Null(staff.EnrollmentToken);
        Assert.Null(staff.EnrollmentTokenExpiresAt);
        Assert.False(string.IsNullOrWhiteSpace(staff.PlatformTotpSecret));
        Assert.False(staff.PlatformTotpEnabled); // enabled only at confirmation
    }

    [Fact]
    public async Task BeginWithToken_expired_token_is_rejected_cleared_and_audited()
    {
        var raw = await IssueForStaffAsync();
        _env.Time.Advance(TimeSpan.FromHours(25));

        var result = await CreateService().BeginMfaEnrollmentWithTokenAsync(StaffRequest(), raw);

        ResultAssert.Fails(result, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        var staff = await ReadUserAsync(_env.StaffUserId);
        Assert.Null(staff.EnrollmentToken);
        Assert.Null(staff.EnrollmentTokenExpiresAt);
        Assert.Contains(IdentityAuditEventTypes.EnrollmentTokenExpired, _audit.Events);
    }

    [Fact]
    public async Task BeginWithToken_a_consumed_token_cannot_be_reused()
    {
        var raw = await IssueForStaffAsync();
        ResultAssert.Ok(await CreateService().BeginMfaEnrollmentWithTokenAsync(StaffRequest(), raw));

        var second = await CreateService().BeginMfaEnrollmentWithTokenAsync(StaffRequest(), raw);

        ResultAssert.Fails(second, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task BeginWithToken_wrong_token_and_unknown_email_answer_the_same_generic_error()
    {
        await IssueForStaffAsync();

        var wrongToken = await CreateService()
            .BeginMfaEnrollmentWithTokenAsync(StaffRequest(), "not-the-issued-token");
        var unknownEmail = await CreateService()
            .BeginMfaEnrollmentWithTokenAsync(new PlatformAuthRequest("ghost@example.com", StaffPassword), "not-the-issued-token");

        ResultAssert.Fails(wrongToken, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        ResultAssert.Fails(unknownEmail, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        // A wrong guess does not burn the real token.
        Assert.NotNull((await ReadUserAsync(_env.StaffUserId)).EnrollmentToken);
    }

    [Fact]
    public async Task BeginWithToken_valid_token_with_a_wrong_password_is_rejected()
    {
        var raw = await IssueForStaffAsync();

        var result = await CreateService()
            .BeginMfaEnrollmentWithTokenAsync(StaffRequest("WrongPass123!"), raw);

        ResultAssert.Fails(result, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        var staff = await ReadUserAsync(_env.StaffUserId);
        Assert.Null(staff.PlatformTotpSecret); // enrollment never began
        Assert.Null(staff.EnrollmentToken);    // the single-use token was consumed by the attempt
    }

    [Fact]
    public async Task BeginWithToken_valid_token_for_a_non_member_is_rejected()
    {
        var raw = await IssueForStaffAsync();
        _members.Members.Remove(_env.StaffUserId); // membership withdrawn after issuance

        var result = await CreateService().BeginMfaEnrollmentWithTokenAsync(StaffRequest(), raw);

        ResultAssert.Fails(result, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        Assert.Null((await ReadUserAsync(_env.StaffUserId)).PlatformTotpSecret);
    }

    // ---- revocation & the password path ----

    [Fact]
    public async Task Revoke_clears_the_token_and_a_revoked_token_can_no_longer_begin()
    {
        var raw = await IssueForStaffAsync();

        ResultAssert.Ok(await CreateService(actorId: _env.OwnerUserId).RevokeEnrollmentTokenAsync(raw));

        var staff = await ReadUserAsync(_env.StaffUserId);
        Assert.Null(staff.EnrollmentToken);
        Assert.Null(staff.EnrollmentTokenExpiresAt);
        Assert.Contains(IdentityAuditEventTypes.EnrollmentTokenRevoked, _audit.Events);

        var begin = await CreateService().BeginMfaEnrollmentWithTokenAsync(StaffRequest(), raw);
        ResultAssert.Fails(begin, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task Password_path_begin_clears_an_outstanding_enrollment_token()
    {
        await IssueForStaffAsync();

        var response = ResultAssert.Ok(await CreateService(actorId: _env.StaffUserId).BeginMfaEnrollmentAsync(StaffRequest()));

        Assert.False(string.IsNullOrWhiteSpace(response.EnrollmentUri));
        var staff = await ReadUserAsync(_env.StaffUserId);
        Assert.Null(staff.EnrollmentToken);
        Assert.Null(staff.EnrollmentTokenExpiresAt);
    }

    // ---- helpers ----

    private static PlatformAuthRequest StaffRequest(string password = StaffPassword) => new(StaffEmail, password);

    private async Task<string> IssueForStaffAsync()
        => ResultAssert.Ok(await CreateService(actorId: _env.OwnerUserId)
            .IssueEnrollmentTokenAsync(_env.StaffUserId));

    private async Task<User> ReadUserAsync(Guid id)
    {
        using var db = _env.NewContext();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == id);
    }

    private IPlatformAuthService CreateService(Guid? actorId = null, bool adminAllowed = true)
    {
        var db = _env.NewContext();
        var userRepository = new UserRepository(db);
        var refreshTokenRepository = new RefreshTokenRepository(db);
        var auth = new AuthService(
            userRepository, refreshTokenRepository, _env.Hasher,
            new FakeTokenService(), new FakeSessionIssuer(), new FakeCurrentUserService(),
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = false }),
            _env.LockoutOptions, _env.Time, new FakeLoginRiskGate(), NullLogger<AuthService>.Instance);

        var authorizer = new FakeIdentityAdminAuthorizer();
        if (adminAllowed) authorizer.Allow(IdentityAdminOperation.UpdateUsers);
        var currentUser = new FakeCurrentUserService { UserId = actorId };

        var ctor = PlatformAuthType.GetConstructors().Single();
        var service = ctor.Invoke(
        [
            auth, userRepository, refreshTokenRepository, new FakeTokenService(),
            CreateTotp(), _members, db,
            Options.Create(new JwtOptions { SigningKey = TestJwtKey }),
            Options.Create(new PlatformTotpOptions()),
            _env.Time, authorizer, currentUser,
            NullLoggerFor(PlatformAuthType), _audit,
            new PlatformTokenRevocation(new MemoryCache(new MemoryCacheOptions())),
            new TestHttpContextAccessor(), null, new PlatformAuthRequestValidator()
        ]);
        return (IPlatformAuthService)service;
    }

    private object CreateTotp()
    {
        var ctor = TotpType.GetConstructor(
            [typeof(IOptions<JwtOptions>), typeof(TimeProvider), typeof(IOptions<PlatformTotpOptions>)])!;
        return ctor.Invoke(
        [
            Options.Create(new JwtOptions { SigningKey = TestJwtKey }),
            _env.Time,
            Options.Create(new PlatformTotpOptions())
        ]);
    }

    private static object NullLoggerFor(Type type)
    {
        var loggerType = typeof(NullLogger<>).MakeGenericType(type);
        var instance = loggerType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
            ?? loggerType.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        return instance!;
    }

    /// <summary>Configurable platform-membership port for these facts.</summary>
    private sealed class TestMemberProvider : IPlatformMemberProvider
    {
        public HashSet<Guid> Members { get; } = new();

        public Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(Members.Contains(userId));
    }

    /// <summary>Audit recorder that keeps the event types for assertions.</summary>
    private sealed class RecordingAuditRecorder : IIdentityAuditRecorder
    {
        public List<string> Events { get; } = new();

        public Task RecordAsync(string eventType, Guid? userId, string? attemptedIdentifier, CancellationToken ct = default)
        {
            Events.Add(eventType);
            return Task.CompletedTask;
        }
    }
}
