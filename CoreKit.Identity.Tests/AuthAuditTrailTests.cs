using System.Security.Claims;
using CoreKit.Identity.Repositories;
using CoreKit.Identity.Tests.Support;
using Microsoft.Extensions.Caching.Memory;

namespace CoreKit.Identity.Tests;

/// <summary>
/// SEC-4 (D-064): authentication events are persisted to Identity_AuditLogs, not
/// just logged. Each fact pins one event type with its user/identifier linkage,
/// plus the write discipline: a failed audit write never changes the auth
/// outcome. Assertions read back through a fresh context, so nothing is served
/// from a tracker.
/// </summary>
public sealed class AuthAuditTrailTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private async Task<List<IdentityAuditLog>> AuditRowsAsync()
    {
        using var db = _env.NewContext();
        return await db.IdentityAuditLogs.AsNoTracking()
            .OrderBy(x => x.CreatedAtUtc)
            .ToListAsync();
    }

    private static LoginRequest Login(string identifier, string password) => new()
    {
        Email = identifier,
        Password = password
    };

    [Fact]
    public async Task SuccessfulLogin_PersistsLoginSucceeded_WithUserAndNormalizedIdentifier()
    {
        var result = await _env.AuthService.LoginAsync(Login("owner@example.com", "OwnerPass123!"));

        Assert.True(result.IsSuccess);
        var row = Assert.Single(await AuditRowsAsync());
        Assert.Equal(IdentityAuditEventTypes.LoginSucceeded, row.EventType);
        Assert.Equal(_env.OwnerUserId, row.UserId);
        Assert.Equal(IdentityNormalizer.NormalizeEmail("owner@example.com"), row.AttemptedIdentifier);
        Assert.Equal(_env.Time.GetUtcNow().UtcDateTime, row.CreatedAtUtc);
    }

    [Fact]
    public async Task MobileLogin_PersistsTheNormalizedMobileAsAttemptedIdentifier()
    {
        var result = await _env.AuthService.LoginAsync(Login("03001000001", "OwnerPass123!"));

        Assert.True(result.IsSuccess);
        var row = Assert.Single(await AuditRowsAsync());
        Assert.Equal(IdentityAuditEventTypes.LoginSucceeded, row.EventType);
        Assert.Equal(_env.OwnerUserId, row.UserId);
        Assert.Equal("+923001000001", row.AttemptedIdentifier);
    }

    [Fact]
    public async Task UnknownIdentifierFailure_PersistsLoginFailed_WithoutUserButWithAttemptedIdentifier()
    {
        var result = await _env.AuthService.LoginAsync(Login("ghost@example.com", "Whatever123!"));

        Assert.True(result.IsFailure);
        var row = Assert.Single(await AuditRowsAsync());
        Assert.Equal(IdentityAuditEventTypes.LoginFailed, row.EventType);
        Assert.Null(row.UserId);
        Assert.Equal(IdentityNormalizer.NormalizeEmail("ghost@example.com"), row.AttemptedIdentifier);
    }

    [Fact]
    public async Task WrongPassword_PersistsLoginFailed_WithUser()
    {
        var result = await _env.AuthService.LoginAsync(Login("staff@example.com", "WrongPass123!"));

        Assert.True(result.IsFailure);
        var row = Assert.Single(await AuditRowsAsync());
        Assert.Equal(IdentityAuditEventTypes.LoginFailed, row.EventType);
        Assert.Equal(_env.StaffUserId, row.UserId);
        Assert.Equal(IdentityNormalizer.NormalizeEmail("staff@example.com"), row.AttemptedIdentifier);
    }

    [Fact]
    public async Task RepeatedFailures_PersistLockoutTriggered_AndLockedAttemptsPersistLoginLocked()
    {
        // TestEnv lockout threshold is 5.
        for (var i = 0; i < 5; i++)
            Assert.True((await _env.AuthService.LoginAsync(Login("staff@example.com", "WrongPass123!"))).IsFailure);

        var rows = await AuditRowsAsync();
        Assert.Equal(5, rows.Count(r => r.EventType == IdentityAuditEventTypes.LoginFailed));
        var triggered = Assert.Single(rows, r => r.EventType == IdentityAuditEventTypes.LockoutTriggered);
        Assert.Equal(_env.StaffUserId, triggered.UserId);

        // Even the correct password is now refused, and the refusal is its own event.
        var locked = await _env.AuthService.LoginAsync(Login("staff@example.com", "StaffPass123!"));
        Assert.True(locked.IsFailure);

        rows = await AuditRowsAsync();
        var lockedRow = Assert.Single(rows, r => r.EventType == IdentityAuditEventTypes.LoginLocked);
        Assert.Equal(_env.StaffUserId, lockedRow.UserId);
    }

    [Fact]
    public async Task WrongCurrentPassword_PersistsCredentialChangeRejected()
    {
        _env.SignInOwner();

        var result = await _env.AuthService.ChangePasswordAsync(new ChangePasswordRequest
        {
            CurrentPassword = "NotTheCurrent123!",
            NewPassword = "BrandNewPass123!"
        });

        Assert.True(result.IsFailure);
        var row = Assert.Single(await AuditRowsAsync());
        Assert.Equal(IdentityAuditEventTypes.CredentialChangeRejected, row.EventType);
        Assert.Equal(_env.OwnerUserId, row.UserId);
        Assert.Null(row.AttemptedIdentifier);
    }

    private PasswordResetService NewPasswordResetService(PasswordResetTokenProtector protector) =>
        new(
            _env.UserRepository,
            new UserLockoutRepository(_env.Db),
            _env.Hasher,
            protector,
            new FakeIdentityEmailQueue(),
            new MemoryCache(Options.Create(new MemoryCacheOptions())),
            Options.Create(new IdentityPasswordResetOptions()),
            _env.Time,
            NullLogger<PasswordResetService>.Instance,
            audit: _env.AuditRecorder,
            forgotValidator: new ForgotPasswordRequestValidator(),
            resetValidator: new ResetPasswordRequestValidator());

    [Fact]
    public async Task PasswordResetCompletion_PersistsPasswordResetCompleted()
    {
        var protector = new PasswordResetTokenProtector("audit-trail-test-signing-key-0123456789abcdef");
        var service = NewPasswordResetService(protector);

        var owner = await _env.UserRepository.FindByIdAsync(_env.OwnerUserId);
        Assert.NotNull(owner);
        var token = protector.Create(owner!, _env.Time.GetUtcNow().UtcDateTime.AddMinutes(30));

        var result = await service.ResetAsync(new ResetPasswordRequest
        {
            Token = token,
            NewPassword = "ResetNewPass123!"
        });

        Assert.True(result.IsSuccess, result.Error?.Message);
        var row = Assert.Single(await AuditRowsAsync());
        Assert.Equal(IdentityAuditEventTypes.PasswordResetCompleted, row.EventType);
        Assert.Equal(_env.OwnerUserId, row.UserId);
        Assert.Null(row.AttemptedIdentifier);
    }

    [Fact]
    public async Task PasswordResetExpiredToken_IsRejected()
    {
        var protector = new PasswordResetTokenProtector("audit-trail-test-signing-key-0123456789abcdef");
        var service = NewPasswordResetService(protector);

        var owner = await _env.UserRepository.FindByIdAsync(_env.OwnerUserId);
        Assert.NotNull(owner);
        var token = protector.Create(owner!, _env.Time.GetUtcNow().UtcDateTime.AddMinutes(-1));

        var result = await service.ResetAsync(new ResetPasswordRequest
        {
            Token = token,
            NewPassword = "ResetNewPass123!"
        });

        Assert.True(result.IsFailure);
        Assert.Equal("auth.invalid_reset_token", result.Error!.Code);
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact]
    public async Task PasswordResetToken_CannotBeReusedAfterASuccessfulReset()
    {
        var protector = new PasswordResetTokenProtector("audit-trail-test-signing-key-0123456789abcdef");
        var service = NewPasswordResetService(protector);

        var owner = await _env.UserRepository.FindByIdAsync(_env.OwnerUserId);
        Assert.NotNull(owner);
        var token = protector.Create(owner!, _env.Time.GetUtcNow().UtcDateTime.AddMinutes(30));

        var first = await service.ResetAsync(new ResetPasswordRequest
        {
            Token = token,
            NewPassword = "ResetNewPass123!"
        });
        Assert.True(first.IsSuccess, first.Error?.Message);

        // The protector's MAC covers the security version and password
        // hash, so the same link is dead once the reset has committed.
        var replay = await service.ResetAsync(new ResetPasswordRequest
        {
            Token = token,
            NewPassword = "AnotherReset456!"
        });

        Assert.True(replay.IsFailure);
        Assert.Equal("auth.invalid_reset_token", replay.Error!.Code);
        var row = Assert.Single(await AuditRowsAsync());
        Assert.Equal(IdentityAuditEventTypes.PasswordResetCompleted, row.EventType);
    }

    [Fact]
    public async Task RefreshTokenReuse_PersistsReuseDetected()
    {
        using var db = _env.NewContext();
        var tokens = new UniqueTokenService();
        var issuer = new SessionIssuer(
            tokens,
            new RefreshTokenRepository(db),
            _env.Time,
            Enumerable.Empty<ITokenClaimsContributor>(),
            Options.Create(new JwtOptions { RefreshReuseGraceSeconds = 0 }),
            audit: new IdentityAuditRecorder(new TestScopeFactory(db), _env.Time, NullLogger<IdentityAuditRecorder>.Instance));

        var owner = await new UserRepository(db).FindByIdAsync(_env.OwnerUserId);
        Assert.NotNull(owner);

        var login = await issuer.IssueForLoginAsync(owner!, owner!.SecurityVersion);
        Assert.True(login.IsSuccess);

        var first = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.UserId == _env.OwnerUserId);

        var rotated = await issuer.RotateAsync(owner, owner.SecurityVersion, first.Id, first.FamilyId, first.FamilyStartedAt);
        Assert.True(rotated.IsSuccess);

        // Replaying the rotated-out token outside the grace window is reuse: the
        // family is revoked by the repository and the event is persisted.
        var replay = await issuer.RotateAsync(owner, owner.SecurityVersion, first.Id, first.FamilyId, first.FamilyStartedAt);
        Assert.True(replay.IsFailure);

        using var read = _env.NewContext();
        var row = Assert.Single(await read.IdentityAuditLogs.AsNoTracking().ToListAsync());
        Assert.Equal(IdentityAuditEventTypes.RefreshTokenReuseDetected, row.EventType);
        Assert.Equal(_env.OwnerUserId, row.UserId);

        var family = await read.RefreshTokens.AsNoTracking()
            .Where(t => t.FamilyId == first.FamilyId)
            .ToListAsync();
        Assert.All(family, t => Assert.NotNull(t.RevokedAt));
    }

    [Fact]
    public async Task AuditWriteFailure_DoesNotChangeTheLoginOutcome()
    {
        // A real recorder over a database with NO schema: every audit save throws
        // inside the recorder, which must swallow it (D-064). The logins below run
        // against the environment's real repositories — only the audit write fails.
        var brokenPath = Path.Combine(Path.GetTempPath(), $"corekit_identity_audit_broken_{Guid.NewGuid():N}.db");
        var connection = new SqliteConnection($"Data Source={brokenPath}");
        connection.Open();
        try
        {
            var brokenDb = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
                .UseSqlite(connection)
                .Options);
            var brokenRecorder = new IdentityAuditRecorder(
                new TestScopeFactory(brokenDb), _env.Time, NullLogger<IdentityAuditRecorder>.Instance);

            var auth = new AuthService(
                _env.UserRepository, _env.RefreshTokenRepository, _env.Hasher,
                new FakeTokenService(), new FakeSessionIssuer(),
                _env.CurrentUser,
                Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = false }),
                _env.LockoutOptions, _env.Time,
                new FakeLoginRiskGate(),
                NullLogger<AuthService>.Instance,
                audit: brokenRecorder);

            var success = await auth.LoginAsync(Login("owner@example.com", "OwnerPass123!"));
            Assert.True(success.IsSuccess);

            var failure = await auth.LoginAsync(Login("owner@example.com", "WrongPass123!"));
            Assert.True(failure.IsFailure);
            Assert.Equal(IdentityErrors.InvalidCredentials.Code, failure.Error!.Code);
        }
        finally
        {
            connection.Dispose();
            try { File.Delete(brokenPath); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>ITokenService whose refresh tokens are unique per call — the shared
    /// FakeTokenService returns one constant hash, which cannot rotate.</summary>
    private sealed class UniqueTokenService : ITokenService
    {
        public AccessTokenResult CreateAccessToken(User user, IEnumerable<Claim>? extraClaims = null, string? audience = null, int? lifetimeMinutes = null)
            => new("access-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddMinutes(5));

        public GeneratedRefreshToken CreateRefreshToken()
        {
            var raw = "raw-" + Guid.NewGuid().ToString("N");
            return new GeneratedRefreshToken(raw, HashRefreshToken(raw), DateTime.UtcNow.AddDays(7));
        }

        public string HashRefreshToken(string rawToken) => "hash-" + rawToken;
    }

}
