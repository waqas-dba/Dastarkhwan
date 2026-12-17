using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Identity.Tests;

/// <summary>
/// T4-01/T4-03/T4-05 (lane-12 platform staff gaps), Identity legs:
/// admin create queues the verification mail; the retention sweep
/// never deletes platform members or pending D-154 employees; the
/// identity audit trail is readable paged/filtered under ReadUsers;
/// staff summaries batch-compose.
/// </summary>
public sealed class PlatformStaffIdentityTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    private sealed class CapturingBackgroundWork : IIdentityBackgroundWork
    {
        public Func<IServiceProvider, CancellationToken, Task>? Queued { get; private set; }
        public bool TryEnqueue(Func<IServiceProvider, CancellationToken, Task> work)
        {
            Queued = work;
            return true;
        }
    }

    private sealed class RecordingVerificationService : IEmailVerificationService
    {
        public Guid? SentTo { get; private set; }
        public Task<IdentityResult> SendAsync(Guid userId, CancellationToken ct = default)
        {
            SentTo = userId;
            return Task.FromResult(IdentityResult.Success());
        }
        public Task<IdentityResult> SendToCurrentUserAsync(CancellationToken ct = default)
            => Task.FromResult(IdentityResult.Success());
        public Task<IdentityResult> ResendByEmailAsync(ResendVerificationRequest request, CancellationToken ct = default)
            => Task.FromResult(IdentityResult.Success());
        public Task<IdentityResult> VerifyAsync(VerifyEmailRequest request, CancellationToken ct = default)
            => Task.FromResult(IdentityResult.Success());
    }

    [Fact]
    public async Task AdminCreate_QueuesVerificationEmail()
    {
        _env.SignInOwner();
        var work = new CapturingBackgroundWork();
        var users = new UserService(
            _env.UserRepository, _env.Db, _env.Authorizer, _env.AdministratorGuard,
            _env.Hasher, _env.CurrentUser, _env.Time, _env.UserDeletionGuard,
            _env.EventPublisher, work: work);

        var dto = ResultAssert.Ok(await users.CreateAsync(new CreateUserRequest
        {
            Email = "staff-new@example.com",
            Password = "StaffPass123!",
            Mobile = "+923001000020",
            DisplayName = "New Staff",
            IsActive = true
        }));

        Assert.False(dto.EmailConfirmed);
        Assert.True(dto.MustChangePassword);
        Assert.NotNull(work.Queued);

        var verification = new RecordingVerificationService();
        var services = new ServiceCollection()
            .AddSingleton<IEmailVerificationService>(verification)
            .BuildServiceProvider();
        await work.Queued!(services, CancellationToken.None);
        Assert.Equal(dto.Id, verification.SentTo);
    }

    [Fact]
    public async Task AuditList_PagedFilteredNewestFirst_AndDeniedWithoutReadUsers()
    {
        var now = _env.Time.GetUtcNow().UtcDateTime;
        _env.Db.IdentityAuditLogs.AddRange(
            new IdentityAuditLog
            {
                Id = Guid.NewGuid(), UserId = _env.StaffUserId,
                EventType = IdentityAuditEventTypes.AdminUserCreated,
                AttemptedIdentifier = $"actor:{_env.OwnerUserId}",
                CreatedAtUtc = now.AddMinutes(-30)
            },
            new IdentityAuditLog
            {
                Id = Guid.NewGuid(), UserId = _env.StaffUserId,
                EventType = IdentityAuditEventTypes.PlatformMfaReset,
                AttemptedIdentifier = $"actor:{_env.OwnerUserId}",
                CreatedAtUtc = now.AddMinutes(-10)
            },
            new IdentityAuditLog
            {
                Id = Guid.NewGuid(), UserId = _env.OwnerUserId,
                EventType = IdentityAuditEventTypes.LoginSucceeded,
                AttemptedIdentifier = "owner@example.com",
                CreatedAtUtc = now.AddMinutes(-5)
            });
        await _env.Db.SaveChangesAsync();

        var queries = new IdentityAdminQueries(_env.Db, _env.Authorizer);

        var page = ResultAssert.Ok(await queries.ListAsync(page: 1, pageSize: 2));
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(IdentityAuditEventTypes.LoginSucceeded, page.Items[0].EventType);
        Assert.Equal(IdentityAuditEventTypes.PlatformMfaReset, page.Items[1].EventType);
        Assert.Equal($"actor:{_env.OwnerUserId}", page.Items[1].Detail);
        // B9 (UX-048): plain names ride the row — account + acting admin.
        Assert.Equal("Owner", page.Items[0].UserDisplayName);
        Assert.Equal("owner@example.com", page.Items[0].UserEmail);
        Assert.Equal("Staff Member", page.Items[1].UserDisplayName);
        Assert.Equal("Owner", page.Items[1].ActorDisplayName);

        var filtered = ResultAssert.Ok(await queries.ListAsync(
            userId: _env.StaffUserId,
            eventType: IdentityAuditEventTypes.AdminUserCreated));
        var only = Assert.Single(filtered.Items);
        Assert.Equal(_env.StaffUserId, only.UserId);

        _env.Authorizer.Deny(IdentityAdminOperation.ReadUsers);
        ResultAssert.Fails(await queries.ListAsync(),
            IdentityErrorKind.Forbidden, "access.denied");
    }

    [Fact]
    public async Task StaffSummaries_BatchFlags_MissingIdsAbsent()
    {
        var queries = new IdentityAdminQueries(_env.Db, _env.Authorizer);
        var summaries = await queries.GetSummariesAsync(
            new[] { _env.OwnerUserId, _env.InactiveUserId, Guid.NewGuid() });

        Assert.Equal(2, summaries.Count);
        Assert.True(summaries[_env.OwnerUserId].IsActive);
        Assert.True(summaries[_env.OwnerUserId].EmailConfirmed);
        Assert.False(summaries[_env.InactiveUserId].IsActive);
        Assert.Equal("owner@example.com", summaries[_env.OwnerUserId].Email);
    }

    // REV-R2-02: the Identity-side last-administrator guard counts
    // only sign-in-capable holders (active + confirmed, + MFA-enrolled
    // when RequireMfa is on) — an unconfirmed/unenrolled second admin
    // is no cover for deactivating the only usable one.

    private Guid SeedAdmin(string email, string mobile, bool confirmed, bool mfaEnrolled)
    {
        var id = Guid.NewGuid();
        _env.Db.Users.Add(new User
        {
            Id = id, Email = email,
            NormalizedEmail = IdentityNormalizer.NormalizeEmail(email),
            Mobile = mobile, NormalizedMobile = mobile,
            PasswordHash = "hash", IsActive = true,
            EmailConfirmed = confirmed, PlatformTotpEnabled = mfaEnrolled,
            CreatedAt = _env.Time.GetUtcNow().UtcDateTime
        });
        _env.Db.SaveChanges();
        _env.Db.ChangeTracker.Clear();
        return id;
    }

    private UserService UsersWithGuard(IAdministratorGuard guard) => new(
        _env.UserRepository, _env.Db, _env.Authorizer, guard,
        _env.Hasher, _env.CurrentUser, _env.Time, _env.UserDeletionGuard,
        _env.EventPublisher);

    [Fact]
    public async Task Deactivate_SoleConfirmedAdmin_Refused_WhenSecondAdminUnconfirmed()
    {
        // Staff is the sole confirmed administrator; the second admin
        // is active but email-unconfirmed, so cannot sign in.
        var second = SeedAdmin("second-admin@example.com", "+923001000040",
            confirmed: false, mfaEnrolled: false);
        var guard = new AdministratorGuard(
            new FakePlatformAdministratorProvider
            {
                AdminIds = new[] { _env.StaffUserId, second }
            },
            _env.UserRepository, _env.Db);
        _env.SignInOwner();

        var result = await UsersWithGuard(guard).UpdateAsync(_env.StaffUserId,
            new UpdateUserRequest { IsActive = false });

        ResultAssert.Fails(result, IdentityErrorKind.Conflict, "conflict");
        await using var read = _env.NewContext();
        Assert.True((await read.Users.SingleAsync(u => u.Id == _env.StaffUserId)).IsActive);
    }

    [Fact]
    public async Task Deactivate_SoleEnrolledAdmin_Refused_WhenRequireMfaAndCoverUnenrolled()
    {
        // RequireMfa on: staff (confirmed + enrolled) is the only
        // sign-in-capable admin; the confirmed-but-unenrolled second
        // admin cannot complete platform sign-in.
        var staff = await _env.Db.Users.SingleAsync(u => u.Id == _env.StaffUserId);
        staff.PlatformTotpEnabled = true;
        await _env.Db.SaveChangesAsync();
        _env.Db.ChangeTracker.Clear();
        var second = SeedAdmin("unenrolled-admin@example.com", "+923001000041",
            confirmed: true, mfaEnrolled: false);
        var guard = new AdministratorGuard(
            new FakePlatformAdministratorProvider
            {
                AdminIds = new[] { _env.StaffUserId, second }
            },
            _env.UserRepository, _env.Db,
            Options.Create(new PlatformTotpOptions { RequireMfa = true }));
        _env.SignInOwner();

        var result = await UsersWithGuard(guard).UpdateAsync(_env.StaffUserId,
            new UpdateUserRequest { IsActive = false });

        ResultAssert.Fails(result, IdentityErrorKind.Conflict, "conflict");
        await using var read = _env.NewContext();
        Assert.True((await read.Users.SingleAsync(u => u.Id == _env.StaffUserId)).IsActive);
    }

    private sealed class FakeMemberProvider(Guid memberId) : IPlatformMemberProvider
    {
        public Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(userId == memberId);
    }

    private sealed class FakeMemberSetProvider(IReadOnlySet<Guid> memberIds)
        : IPlatformMemberProvider
    {
        public Task<bool> IsPlatformMemberAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(memberIds.Contains(userId));
    }

    [Fact]
    public async Task Retention_KeepsPlatformMembersAndPendingEmployees_DeletesStaleRegistrations()
    {
        var now = _env.Time.GetUtcNow().UtcDateTime;
        var path = Path.Combine(Path.GetTempPath(),
            $"corekit_retention_tests_{Guid.NewGuid():N}.db");
        var memberId = Guid.NewGuid();
        var pendingEmployeeId = Guid.NewGuid();
        var revokedEmployeeId = Guid.NewGuid();
        var stalePlainId = Guid.NewGuid();
        var freshId = Guid.NewGuid();
        var staleConfirmedId = Guid.NewGuid();

        User Make(Guid id, string email, string mobile, bool confirmed, DateTime created) => new()
        {
            Id = id, Email = email,
            NormalizedEmail = IdentityNormalizer.NormalizeEmail(email),
            Mobile = mobile, NormalizedMobile = mobile,
            PasswordHash = "hash", IsActive = true,
            EmailConfirmed = confirmed, CreatedAt = created
        };

        var services = new ServiceCollection();
        services.AddDbContext<IdentityDbContext>(o =>
            o.UseSqlite($"Data Source={path};Foreign Keys=True"));
        services.AddScoped<IPlatformMemberProvider>(_ => new FakeMemberProvider(memberId));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                Make(memberId, "member@example.com", "+923001000030", false, now.AddDays(-31)),
                Make(pendingEmployeeId, "pending@example.com", "+923001000031", false, now.AddDays(-31)),
                Make(revokedEmployeeId, "revoked@example.com", "+923001000032", false, now.AddDays(-31)),
                Make(stalePlainId, "stale@example.com", "+923001000033", false, now.AddDays(-31)),
                Make(freshId, "fresh@example.com", "+923001000034", false, now.AddDays(-1)),
                Make(staleConfirmedId, "confirmed@example.com", "+923001000035", true, now.AddDays(-31)));
            await db.SaveChangesAsync();
            db.AccountActivationTokens.AddRange(
                new AccountActivationToken
                {
                    Id = Guid.NewGuid(), UserId = pendingEmployeeId,
                    TenantId = Guid.NewGuid(), CreatedByUserId = _env.OwnerUserId,
                    TokenHash = "pending-hash", CreatedAt = now.AddDays(-31),
                    // Expired link, still a pending employee: manager can
                    // reissue, so the account must survive.
                    ExpiresAt = now.AddDays(-28)
                },
                new AccountActivationToken
                {
                    Id = Guid.NewGuid(), UserId = revokedEmployeeId,
                    TenantId = Guid.NewGuid(), CreatedByUserId = _env.OwnerUserId,
                    TokenHash = "revoked-hash", CreatedAt = now.AddDays(-31),
                    ExpiresAt = now.AddDays(-28), RevokedAt = now.AddDays(-20)
                });
            await db.SaveChangesAsync();
        }

        var retention = new IdentityTokenRetentionService(
            scopes, _env.Time, NullLogger<IdentityTokenRetentionService>.Instance);
        await retention.StartAsync(CancellationToken.None);
        try
        {
            // First pass runs immediately; poll until the plain stale
            // registration is gone (bounded), then assert the rest.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
                if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == stalePlainId))
                    break;
                await Task.Delay(100);
            }

            using var readScope = scopes.CreateScope();
            var read = readScope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var remaining = await read.Users.AsNoTracking()
                .Select(u => u.Id).ToListAsync();
            Assert.DoesNotContain(stalePlainId, remaining);
            Assert.DoesNotContain(revokedEmployeeId, remaining);
            Assert.Contains(memberId, remaining);
            Assert.Contains(pendingEmployeeId, remaining);
            Assert.Contains(freshId, remaining);
            Assert.Contains(staleConfirmedId, remaining);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await retention.StopAsync(stop.Token);
            retention.Dispose();
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Retention_PagesPastExemptMembers_ToReachDeletableAccounts()
    {
        // REV-R2-04: more than one batch (1000) of exempt oldest
        // accounts must not starve the sweep — the deletable account
        // behind them is still reached in the same pass.
        var now = _env.Time.GetUtcNow().UtcDateTime;
        var path = Path.Combine(Path.GetTempPath(),
            $"corekit_retention_tests_{Guid.NewGuid():N}.db");
        var memberIds = Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid()).ToHashSet();
        var stalePlainId = Guid.NewGuid();

        User Make(Guid id, int n, DateTime created) => new()
        {
            Id = id, Email = $"retention{n}@example.com",
            NormalizedEmail = IdentityNormalizer.NormalizeEmail($"retention{n}@example.com"),
            Mobile = $"+9231{n:D8}", NormalizedMobile = $"+9231{n:D8}",
            PasswordHash = "hash", IsActive = true,
            EmailConfirmed = false, CreatedAt = created
        };

        var services = new ServiceCollection();
        services.AddDbContext<IdentityDbContext>(o =>
            o.UseSqlite($"Data Source={path};Foreign Keys=True"));
        services.AddScoped<IPlatformMemberProvider>(_ => new FakeMemberSetProvider(memberIds));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await db.Database.EnsureCreatedAsync();
            var n = 0;
            foreach (var memberId in memberIds)
                db.Users.Add(Make(memberId, n++, now.AddDays(-40)));
            // Newest stale account, behind every exempt member.
            db.Users.Add(Make(stalePlainId, n, now.AddDays(-31)));
            await db.SaveChangesAsync();
        }

        var retention = new IdentityTokenRetentionService(
            scopes, _env.Time, NullLogger<IdentityTokenRetentionService>.Instance);
        await retention.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            var deleted = false;
            while (DateTime.UtcNow < deadline && !deleted)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
                deleted = !await db.Users.AsNoTracking().AnyAsync(u => u.Id == stalePlainId);
                if (!deleted) await Task.Delay(100);
            }
            Assert.True(deleted,
                "Stale account behind 1001 exempt members was not swept (starvation).");

            using var readScope = scopes.CreateScope();
            var read = readScope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            Assert.Equal(1001, await read.Users.AsNoTracking().CountAsync());
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await retention.StopAsync(stop.Token);
            retention.Dispose();
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }
}
