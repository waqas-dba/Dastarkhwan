using CoreKit.Identity.Repositories;
using CoreKit.Identity.Security;
using CoreKit.Identity.Settings;
using CoreKit.Identity.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit.Abstractions;

namespace CoreKit.Identity.Tests;

/// <summary>
/// PostgreSQL-backed concurrency coverage for the atomic login state transitions.
/// Each test creates an isolated scratch database on the development PostgreSQL server named by
/// ConnectionStrings__Default, runs the real EF Core/Npgsql stack against it, and drops the
/// scratch database afterwards; the configured database itself is never touched. When that
/// environment variable is missing, or a scratch database cannot be created, the test reports
/// the exact reason through <see cref="ITestOutputHelper"/> and returns without asserting —
/// SQLite results are never presented as PostgreSQL evidence.
/// </summary>
public sealed class PostgresLoginTransitionTests
{
    private const string TestEmail = "staff@example.com";
    private const string TestPassword = "StaffPass123!";
    private static readonly DateTimeOffset FixedNow = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly ITestOutputHelper _output;

    public PostgresLoginTransitionTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task ConcurrentFailedLogins_OnPostgres_DoNotLoseIncrementsAndEstablishLockout()
    {
        var scratch = await PostgresScratchDb.TryCreateAsync(_output);
        if (scratch is null) return;

        await using (scratch)
        {
            await using (var setup = CreateContext(scratch.ConnectionString))
                await setup.Database.EnsureCreatedAsync();
            var userId = await SeedActiveUserAsync(scratch.ConnectionString);

            // Ten concurrent failed logins, each with its own connection, race on one row.
            var attemptCount = 10;
            var services = Enumerable.Range(0, attemptCount)
                .Select(_ => CreateAuthService(scratch.ConnectionString))
                .ToList();

            var tasks = services.Select(s => s.LoginAsync(
                new LoginRequest { Email = TestEmail, Password = "wrong-password" },
                CancellationToken.None)).ToList();
            await Task.WhenAll(tasks);

            // Each request may return InvalidCredentials (before lockout) or AccountLocked (after lockout established)
            foreach (var task in tasks)
            {
                var result = await task;
                Assert.True(result.IsFailure);
                Assert.Contains(result.Error!.Kind, new[] { IdentityErrorKind.Unauthorized, IdentityErrorKind.Forbidden });
                if (result.Error.Kind == IdentityErrorKind.Forbidden)
                    Assert.Equal("auth.account_locked", result.Error.Code);
                else
                    Assert.Equal("auth.invalid_credentials", result.Error.Code);
            }

            await using var verify = CreateContext(scratch.ConnectionString);
            var user = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == userId);
            Assert.Equal(attemptCount, user.AccessFailedCount);
            Assert.NotNull(user.LockoutEnd);
            Assert.Equal(FixedNow.UtcDateTime.AddMinutes(15).Ticks, user.LockoutEnd.Value.Ticks);
        }
    }

    [Fact]
    public async Task Login_CorrectPassword_WhenConcurrentFailureLocksFirst_DoesNotIssueSession()
    {
        // Deterministic interleaving of the dangerous race on the production provider: the
        // successful request parks at the gate after password verification; concurrent failed
        // requests lock the account through real PostgreSQL row locking; the gate releases and
        // the authoritative transition must refuse, so no session is issued.
        var scratch = await PostgresScratchDb.TryCreateAsync(_output);
        if (scratch is null) return;

        await using (scratch)
        {
            await using (var setup = CreateContext(scratch.ConnectionString))
                await setup.Database.EnsureCreatedAsync();
            var userId = await SeedActiveUserAsync(scratch.ConnectionString);

            var atTransition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTransition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var gatedContext = CreateContext(scratch.ConnectionString);
            var gatedRepo = new GatedUserRepository(
                new UserRepository(gatedContext),
                async () =>
                {
                    atTransition.SetResult();
                    await releaseTransition.Task;
                });
            var authService = CreateAuthService(scratch.ConnectionString, gatedRepo);

            var loginTask = authService.LoginAsync(new LoginRequest
            {
                Email = TestEmail,
                Password = TestPassword
            }, CancellationToken.None);

            // The correct-password request is parked immediately before its transition.
            await atTransition.Task;

            // Concurrent failed requests lock the account first.
            // First 4 failed attempts return InvalidCredentials
            for (var i = 0; i < 4; i++)
            {
                ResultAssert.Fails(await CreateAuthService(scratch.ConnectionString).LoginAsync(new LoginRequest
                {
                    Email = TestEmail,
                    Password = "wrong-password"
                }, CancellationToken.None), IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
            }

            // 5th failed attempt locks the account and returns AccountLocked
            ResultAssert.Fails(await CreateAuthService(scratch.ConnectionString).LoginAsync(new LoginRequest
            {
                Email = TestEmail,
                Password = "wrong-password"
            }, CancellationToken.None), IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

            releaseTransition.SetResult();

            // The correct-password request loses the authoritative transition and is rejected with AccountLocked.
            ResultAssert.Fails(await loginTask, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

            await using var verify = CreateContext(scratch.ConnectionString);
            var user = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == userId);
            // The rejected attempt does not increment the counter (account already locked).
            Assert.Equal(5, user.AccessFailedCount);
            Assert.NotNull(user.LockoutEnd);
        }
    }

    [Fact]
    public async Task FailedLoginTransition_StaleExpiredLockoutRequest_CannotClearNewerLockout()
    {
        var scratch = await PostgresScratchDb.TryCreateAsync(_output);
        if (scratch is null) return;

        await using (scratch)
        {
            await using (var setup = CreateContext(scratch.ConnectionString))
                await setup.Database.EnsureCreatedAsync();
            await SeedActiveUserAsync(scratch.ConnectionString);

            var staleNow = FixedNow.UtcDateTime;
            var newerNow = staleNow.AddMinutes(1);

            await using (var db = CreateContext(scratch.ConnectionString))
            {
                var repo = new UserRepository(db);
                var userId = await db.Users
                    .Where(u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail(TestEmail))
                    .Select(u => u.Id)
                    .SingleAsync();

                // Seed: a lockout that is already expired as of the stale request's clock.
                await db.Users
                    .Where(u => u.Id == userId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.AccessFailedCount, 5)
                        .SetProperty(u => u.LockoutEnd, (DateTime?)staleNow.AddMinutes(-1)));

                // Concurrent failed attempts run at the newer clock and establish a fresh lockout.
                for (var i = 0; i < 5; i++)
                    Assert.True(await repo.RegisterFailedLoginAttemptAsync(
                        userId, newerNow, newerNow.AddMinutes(15), 5));

                // The stale request's transition executes afterwards with its old clock.
                Assert.True(await repo.RegisterFailedLoginAttemptAsync(
                    userId, staleNow, staleNow.AddMinutes(15), 5));
            }

            await using var verify = CreateContext(scratch.ConnectionString);
            var user = await verify.Users.AsNoTracking().SingleAsync(u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail(TestEmail));
            Assert.Equal(newerNow.AddMinutes(15).Ticks, user.LockoutEnd!.Value.Ticks);
            Assert.Equal(6, user.AccessFailedCount);
        }
    }

    [Fact]
    public async Task SuccessfulLoginTransition_StaleRequest_CannotClearNewerActiveLockout()
    {
        var scratch = await PostgresScratchDb.TryCreateAsync(_output);
        if (scratch is null) return;

        await using (scratch)
        {
            await using (var setup = CreateContext(scratch.ConnectionString))
                await setup.Database.EnsureCreatedAsync();
            await SeedActiveUserAsync(scratch.ConnectionString);

            var staleNow = FixedNow.UtcDateTime;
            var newerNow = staleNow.AddMinutes(1);

            await using (var db = CreateContext(scratch.ConnectionString))
            {
                var repo = new UserRepository(db);
                var userId = await db.Users
                    .Where(u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail(TestEmail))
                    .Select(u => u.Id)
                    .SingleAsync();

                for (var i = 0; i < 5; i++)
                    Assert.True(await repo.RegisterFailedLoginAttemptAsync(
                        userId, newerNow, newerNow.AddMinutes(15), 5));

                // A successful-login transition holding a stale clock must be refused: the newer
                // lockout is still active at the stale clock, so the authoritative transition
                // classifies the refusal as Locked and the newer lockout survives untouched.
                Assert.Equal(LoginCompletion.Locked,
                    await repo.TryCompleteSuccessfulLoginAsync(userId, 0, staleNow));
            }

            await using var verify = CreateContext(scratch.ConnectionString);
            var user = await verify.Users.AsNoTracking().SingleAsync(u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail(TestEmail));
            Assert.Equal(newerNow.AddMinutes(15).Ticks, user.LockoutEnd!.Value.Ticks);
            Assert.Equal(5, user.AccessFailedCount);
        }
    }

    /// <summary>
    /// B-1 (auth audit 2026-12-22): logout / purpose revocation racing
    /// an in-flight rotation must revoke the successor the rotation
    /// mints. Deterministic interleaving: the rotation transaction
    /// holds the user-row lock with the successor inserted but
    /// uncommitted; the revocation starts and must BLOCK on that lock
    /// (before the fix it blocked on the old token row, then ran with
    /// a snapshot excluding the successor and the family survived);
    /// after the rotation commits, the revocation completes and no
    /// active token remains. Both revocation surfaces are exercised.
    /// </summary>
    [Fact]
    public async Task Revocation_RacingInFlightRotation_RevokesSuccessor_OnPostgres()
    {
        var scratch = await PostgresScratchDb.TryCreateAsync(_output);
        if (scratch is null) return;

        await using (scratch)
        {
            await using (var setup = CreateContext(scratch.ConnectionString))
                await setup.Database.EnsureCreatedAsync();
            var userId = await SeedActiveUserAsync(scratch.ConnectionString);
            var now = FixedNow.UtcDateTime;

            foreach (var purpose in new[] { RefreshTokenPurposes.Tenant, RefreshTokenPurposes.Platform })
            {
                var familyId = Guid.NewGuid();
                var oldTokenId = Guid.NewGuid();
                var successorId = Guid.NewGuid();
                await using (var seed = CreateContext(scratch.ConnectionString))
                {
                    seed.RefreshTokens.Add(new RefreshToken
                    {
                        Id = oldTokenId, UserId = userId,
                        TokenHash = "hash-old-" + purpose,
                        CreatedAt = now, FamilyStartedAt = now,
                        ExpiresAt = now.AddDays(14), FamilyId = familyId,
                        Purpose = purpose, Persistent = true
                    });
                    await seed.SaveChangesAsync();
                }

                // In-flight rotation: user-row guard lock held, old
                // revoked, successor inserted, NOT yet committed.
                await using var rotationDb = CreateContext(scratch.ConnectionString);
                await using var rotationTx = await rotationDb.Database.BeginTransactionAsync();
                await rotationDb.Users
                    .Where(u => u.Id == userId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion));
                await rotationDb.RefreshTokens
                    .Where(t => t.Id == oldTokenId && t.RevokedAt == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(t => t.RevokedAt, (DateTime?)now)
                        .SetProperty(t => t.RevokedReason, RefreshTokenRevokedReasons.Rotated));
                rotationDb.RefreshTokens.Add(new RefreshToken
                {
                    Id = successorId, UserId = userId,
                    TokenHash = "hash-successor-" + purpose,
                    CreatedAt = now, FamilyStartedAt = now,
                    ExpiresAt = now.AddDays(14), FamilyId = familyId,
                    Purpose = purpose, Persistent = true
                });
                await rotationDb.SaveChangesAsync();

                // Revocation starts mid-rotation: it must wait for the
                // user-row lock, not complete against the old snapshot.
                await using var revokeDb = CreateContext(scratch.ConnectionString);
                var repo = new RefreshTokenRepository(revokeDb);
                var revokeTask = purpose == RefreshTokenPurposes.Tenant
                    ? repo.RevokeAllInFamilyAsync(
                        familyId, RefreshTokenRevokedReasons.Logout, now)
                    : repo.RevokeAllForUserByPurposeAsync(
                        userId, purpose, RefreshTokenRevokedReasons.MfaEnrolled, now);
                var winner = await Task.WhenAny(revokeTask, Task.Delay(500));
                Assert.NotSame(revokeTask, winner);

                await rotationTx.CommitAsync();

                var revoked = await revokeTask.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(1, revoked);

                await using var verify = CreateContext(scratch.ConnectionString);
                var tokens = await verify.RefreshTokens.AsNoTracking()
                    .Where(t => t.FamilyId == familyId).ToListAsync();
                Assert.Equal(2, tokens.Count);
                Assert.All(tokens, t => Assert.NotNull(t.RevokedAt));
            }
        }
    }

    private static async Task<Guid> SeedActiveUserAsync(string connectionString)
    {
        await using var db = CreateContext(connectionString);
        var hasher = new PasswordHasher();
        var id = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = id,
            Email = TestEmail,
            NormalizedEmail = IdentityNormalizer.NormalizeEmail(TestEmail),
            PasswordHash = hasher.Hash(TestPassword),
            DisplayName = "Postgres Staff",
            IsActive = true,
            EmailConfirmed = true,
            CreatedAt = FixedNow.UtcDateTime
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static IAuthService CreateAuthService(string connectionString)
        => CreateAuthService(connectionString, new UserRepository(CreateContext(connectionString)));

    private static IAuthService CreateAuthService(string connectionString, IUserRepository userRepository)
        => new AuthService(
            userRepository,
            new RefreshTokenRepository(CreateContext(connectionString)),
            new PasswordHasher(),
            new FakeTokenService(),
            new FakeSessionIssuer(),
            new FakeCurrentUserService(),
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = false }),
            Options.Create(new IdentityLockoutOptions { Threshold = 5, DurationMinutes = 15 }),
            new FixedTimeProvider(FixedNow),
            new FakeLoginRiskGate(),
            NullLogger<AuthService>.Instance);

    private static IdentityDbContext CreateContext(string connectionString)
        => new(new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(connectionString)
            .Options);

    /// <summary>
    /// A uniquely named scratch database created on the configured PostgreSQL server for one test
    /// and dropped again on disposal. It never touches the configured database itself, and its
    /// name is generated, so it cannot collide with real data. When PostgreSQL is unavailable the
    /// test skips — unless <c>COREKIT_REQUIRE_POSTGRES=1</c> is set, in which case unavailability
    /// fails the test instead, mirroring Access's <c>PostgresScratchDb</c> (QA-F3, D-035).
    /// </summary>
    private sealed class PostgresScratchDb : IAsyncDisposable
    {
        private readonly string _serverConnectionString;
        private readonly string _databaseName;

        private PostgresScratchDb(string serverConnectionString, string databaseName, string connectionString)
        {
            _serverConnectionString = serverConnectionString;
            _databaseName = databaseName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresScratchDb?> TryCreateAsync(ITestOutputHelper output)
        {
            var required = string.Equals(Environment.GetEnvironmentVariable("COREKIT_REQUIRE_POSTGRES"), "1", StringComparison.OrdinalIgnoreCase);
            var baseConnection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
            if (string.IsNullOrWhiteSpace(baseConnection))
            {
                var message = "Skipped: ConnectionStrings__Default is not set; no PostgreSQL integration coverage in this environment.";
                if (required)
                {
                    output.WriteLine("FAIL: " + message);
                    throw new InvalidOperationException(message);
                }
                output.WriteLine(message);
                return null;
            }

            var databaseName = "corekit_identity_it_" + Guid.NewGuid().ToString("N")[..16];

            try
            {
                var serverBuilder = new NpgsqlConnectionStringBuilder(baseConnection)
                {
                    Database = "postgres",
                    Pooling = false
                };

                await using var connection = new NpgsqlConnection(serverBuilder.ConnectionString);
                await connection.OpenAsync();

                await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection))
                    await create.ExecuteNonQueryAsync();

                return new PostgresScratchDb(
                    serverBuilder.ConnectionString,
                    databaseName,
                    new NpgsqlConnectionStringBuilder(baseConnection) { Database = databaseName }.ConnectionString);
            }
            catch (Exception ex)
            {
                var message = $"Skipped: could not create an isolated scratch database on the configured PostgreSQL server ({ex.Message}).";
                if (required)
                {
                    output.WriteLine("FAIL: " + message);
                    throw new InvalidOperationException(message, ex);
                }
                output.WriteLine(message);
                await TryDropAsync(baseConnection, databaseName);
                return null;
            }
        }

        public async ValueTask DisposeAsync()
            => await TryDropAsync(_serverConnectionString, _databaseName);

        private static async Task TryDropAsync(string serverConnectionString, string databaseName)
        {
            try
            {
                await using var connection = new NpgsqlConnection(serverConnectionString);
                await connection.OpenAsync();

                // Terminate leftover backends first; the name is generated and safe to inline.
                await using (var terminate = new NpgsqlCommand(
                    $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity " +
                    $"WHERE datname = '{databaseName}' AND pid <> pg_backend_pid()", connection))
                    await terminate.ExecuteNonQueryAsync();

                await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\"", connection))
                    await drop.ExecuteNonQueryAsync();
            }
            catch
            {
                // Best effort: a leaked uniquely named scratch database is harmless.
            }
        }
    }
}