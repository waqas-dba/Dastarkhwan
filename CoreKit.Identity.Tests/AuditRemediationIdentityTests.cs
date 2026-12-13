using CoreKit.Identity.Extensions;
using CoreKit.Identity.Repositories;
using CoreKit.Identity.Seeding;
using FluentValidation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CoreKit.Identity.Tests;

/// <summary>Audit remediation 2026-12-12: T-02/A-02 seed pre-hijack,
/// A-06 expired revoked-token replay, E-10 duplicate validators.</summary>
public sealed class AuditRemediationIdentityTests
{
    private static IdentitySeeder Seeder(TestEnv env, string email) => new(
        env.Db, env.Hasher, env.Time,
        Options.Create(new IdentitySeedOptions
        {
            Enabled = true,
            AdminEmail = email,
            AdminMobile = "03001999999",
            AdminPassword = "SeedPass123!x",
            AdminDisplayName = "Administrator"
        }),
        NullLogger<IdentitySeeder>.Instance);

    [Fact]
    public async Task Seeder_creates_and_returns_the_new_admin_id()
    {
        using var env = new TestEnv();
        var id = await Seeder(env, "root@example.com").SeedAsync();
        Assert.NotNull(id);
        var user = await env.Db.Users.SingleAsync(u => u.Id == id);
        Assert.Equal("root@example.com", user.Email);
        Assert.True(user.EmailConfirmed);
        // AUTH-PL-04: the bootstrap password must be rotated on first use.
        Assert.True(user.MustChangePassword);
    }

    [Fact]
    public async Task Seeder_stores_operator_bootstrap_token_hash_only_and_never_logs_it()
    {
        // REV-C-01 reconciled with Phase 2 Lane C: ONE ceremony. The
        // operator generates the one-time enrollment token and supplies
        // it via Identity:Seed:MfaEnrollmentToken; the seeder stores
        // only its hash + expiry, the raw value appears in NO log line,
        // and the admin is must-change-password (AUTH-PL-04). A later
        // start (user exists) issues nothing and changes nothing.
        using var env = new TestEnv();
        var logger = new CapturingLogger<IdentitySeeder>();
        var raw = Convert.ToBase64String(Enumerable.Repeat((byte)23, 32).ToArray());
        IdentitySeeder SeederWithLogger() => new(
            env.Db, env.Hasher, env.Time,
            Options.Create(new IdentitySeedOptions
            {
                Enabled = true,
                AdminEmail = "root@example.com",
                AdminMobile = "03001999999",
                AdminPassword = "SeedPass123!x",
                AdminDisplayName = "Administrator",
                MfaEnrollmentToken = raw
            }),
            logger,
            Options.Create(new CoreKit.Identity.Settings.PlatformTotpOptions
            {
                RequireMfa = true
            }));

        var id = await SeederWithLogger().SeedAsync();
        Assert.NotNull(id);
        var user = await env.Db.Users.AsNoTracking().SingleAsync(u => u.Id == id);
        Assert.Equal(OpaqueToken.Hash(raw), user.EnrollmentToken);
        Assert.Equal(env.Time.GetUtcNow().UtcDateTime.AddHours(24), user.EnrollmentTokenExpiresAt);
        Assert.True(user.MustChangePassword);
        Assert.DoesNotContain(logger.Lines,
            l => l.Message.Contains(raw, StringComparison.Ordinal));
        Assert.Contains(logger.Lines, l => l.Level == LogLevel.Warning
            && l.Message.Contains("setup-with-token", StringComparison.Ordinal));

        // Later start: no creation, no token issued/logged, hash untouched.
        logger.Lines.Clear();
        Assert.Null(await SeederWithLogger().SeedAsync());
        Assert.DoesNotContain(logger.Lines,
            l => l.Message.Contains(raw, StringComparison.Ordinal));
        var after = await env.Db.Users.AsNoTracking().SingleAsync(u => u.Id == id);
        Assert.Equal(user.EnrollmentToken, after.EnrollmentToken);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task Seeder_refuses_to_adopt_a_pre_existing_account()
    {
        using var env = new TestEnv();
        var before = await env.Db.Users.AsNoTracking()
            .SingleAsync(u => u.Id == env.OwnerUserId);

        // owner@example.com already exists (attacker-registered): the
        // seeder must create nothing and return null so startup cannot
        // bootstrap that account into platform Administrator.
        var id = await Seeder(env, "owner@example.com").SeedAsync();

        Assert.Null(id);
        var after = await env.Db.Users.AsNoTracking()
            .SingleAsync(u => u.Id == env.OwnerUserId);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(3, await env.Db.Users.CountAsync());
    }

    [Fact]
    public async Task Expired_revoked_token_replay_revokes_the_family()
    {
        using var env = new TestEnv();
        var now = env.Time.GetUtcNow().UtcDateTime;
        var family = Guid.NewGuid();
        var old = new RefreshToken
        {
            Id = Guid.NewGuid(), UserId = env.OwnerUserId,
            TokenHash = "hash-old", CreatedAt = now.AddDays(-2),
            ExpiresAt = now.AddMinutes(-30), // expired…
            RevokedAt = now.AddHours(-1),    // …and revoked by rotation
            RevokedReason = RefreshTokenRevokedReasons.Rotated,
            FamilyId = family, FamilyStartedAt = now.AddDays(-2)
        };
        var successor = new RefreshToken
        {
            Id = Guid.NewGuid(), UserId = env.OwnerUserId,
            TokenHash = "hash-successor", CreatedAt = now.AddHours(-1),
            ExpiresAt = now.AddDays(7), FamilyId = family,
            FamilyStartedAt = now.AddDays(-2)
        };
        env.Db.RefreshTokens.AddRange(old, successor);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var audit = new IdentityAuditRecorder(
            new TestScopeFactory(env.Db), env.Time,
            NullLogger<IdentityAuditRecorder>.Instance);
        var sessions = new SessionIssuer(
            new FakeTokenService(), new RefreshTokenRepository(env.Db),
            env.Time, Array.Empty<ITokenClaimsContributor>(),
            Options.Create(new JwtOptions()), audit);
        var auth = new AuthService(
            env.UserRepository, env.RefreshTokenRepository, env.Hasher,
            new FakeTokenService(), sessions, env.CurrentUser,
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = false }),
            env.LockoutOptions, env.Time, new FakeLoginRiskGate(),
            NullLogger<AuthService>.Instance, audit: audit,
            loginValidator: new LoginRequestValidator(),
            refreshTokenValidator: new RefreshTokenRequestValidator(),
            changePasswordValidator: new ChangePasswordRequestValidator());

        var result = await auth.RefreshAsync(new RefreshTokenRequest { RefreshToken = "old" });

        Assert.True(result.IsFailure);
        env.Db.ChangeTracker.Clear();
        var storedSuccessor = await env.Db.RefreshTokens.AsNoTracking()
            .SingleAsync(t => t.Id == successor.Id);
        Assert.NotNull(storedSuccessor.RevokedAt);
        Assert.Equal(RefreshTokenRevokedReasons.ReplayDetected, storedSuccessor.RevokedReason);
        Assert.Contains(await env.Db.IdentityAuditLogs.AsNoTracking().ToListAsync(),
            a => a.EventType == IdentityAuditEventTypes.RefreshTokenReuseDetected
                 && a.UserId == env.OwnerUserId);
    }

    [Fact]
    public void Identity_validators_are_registered_exactly_once()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=unused",
                ["Identity:Jwt:SigningKey"] = "audit-test-signing-key-at-least-32-bytes!!",
                ["Identity:Jwt:Issuer"] = "audit",
                ["Identity:Jwt:Audience"] = "audit-web",
                ["Identity:Jwt:PlatformAudience"] = "audit-platform"
            }).Build();
        var services = new ServiceCollection();
        services.AddIdentity(config);
        services.AddIdentityRegistration(config);

        var validators = services
            .Where(d => d.ServiceType.IsGenericType
                        && d.ServiceType.GetGenericTypeDefinition() == typeof(IValidator<>))
            .GroupBy(d => d.ServiceType)
            .ToList();
        Assert.NotEmpty(validators);
        Assert.All(validators, g => Assert.Single(g));
    }
}
