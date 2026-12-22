using CoreKit.Identity.Entities;
using CoreKit.Identity.Services;
using CoreKit.Identity.Settings;
using CoreKit.Identity.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Tests;

/// <summary>
/// B-4 (auth audit 2026-12-22): revoked refresh rows are the
/// replay-detection record and must survive until their family's
/// absolute expiry (+ 1d grace), not purge at their own expiry + 1d
/// while the successor/family lives on. Never-revoked expired rows
/// still purge at expiry + 1d. SQLite harness like the stale-account
/// retention tests in PlatformStaffIdentityTests.
/// </summary>
public sealed class IdentityTokenRetentionTests
{
    [Fact]
    public async Task Retention_KeepsRevokedRowsUntilFamilyAbsoluteExpiry()
    {
        var now = new DateTime(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc);
        var time = new FixedTimeProvider(new DateTimeOffset(now));
        var path = Path.Combine(Path.GetTempPath(),
            $"corekit_retention_refresh_{Guid.NewGuid():N}.db");
        var userId = Guid.NewGuid();

        // Revoked + expired 2d ago, family started 20d ago (absolute
        // cap 90d): replay record, must be KEPT.
        var keptRevokedId = Guid.NewGuid();
        // Revoked + expired, family started 100d ago: past absolute
        // expiry + grace, must be purged.
        var purgedRevokedId = Guid.NewGuid();
        // Never revoked, expired 2d ago: no replay signal, purged.
        var purgedUnrevokedId = Guid.NewGuid();
        // Revoked legacy row (FamilyStartedAt null), created 20d ago:
        // CreatedAt fallback keeps it.
        var keptLegacyId = Guid.NewGuid();

        RefreshToken Token(Guid id, DateTime created, DateTime? familyStarted,
            DateTime expires, DateTime? revoked) => new()
        {
            Id = id,
            UserId = userId,
            TokenHash = "hash-" + id.ToString("N"),
            CreatedAt = created,
            FamilyStartedAt = familyStarted,
            ExpiresAt = expires,
            RevokedAt = revoked,
            RevokedReason = revoked is null ? null : RefreshTokenRevokedReasons.Rotated,
            FamilyId = Guid.NewGuid(),
            Purpose = RefreshTokenPurposes.Tenant,
            Persistent = true
        };

        var services = new ServiceCollection();
        services.AddDbContext<IdentityDbContext>(o =>
            o.UseSqlite($"Data Source={path};Foreign Keys=True"));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new User
            {
                Id = userId,
                Email = "retention@example.com",
                NormalizedEmail = IdentityNormalizer.NormalizeEmail("retention@example.com"),
                Mobile = "+923001000090",
                NormalizedMobile = "+923001000090",
                PasswordHash = "hash",
                IsActive = true,
                EmailConfirmed = true,
                CreatedAt = now.AddDays(-120)
            });
            db.RefreshTokens.AddRange(
                Token(keptRevokedId, now.AddDays(-20), now.AddDays(-20),
                    now.AddDays(-2), now.AddDays(-6)),
                Token(purgedRevokedId, now.AddDays(-100), now.AddDays(-100),
                    now.AddDays(-86), now.AddDays(-90)),
                Token(purgedUnrevokedId, now.AddDays(-16), now.AddDays(-16),
                    now.AddDays(-2), null),
                Token(keptLegacyId, now.AddDays(-20), null,
                    now.AddDays(-2), now.AddDays(-6)));
            await db.SaveChangesAsync();
        }

        var retention = new IdentityTokenRetentionService(
            scopes, time, NullLogger<IdentityTokenRetentionService>.Instance,
            Options.Create(new JwtOptions { RefreshTokenAbsoluteDays = 90 }));
        await retention.StartAsync(CancellationToken.None);
        try
        {
            // First pass runs immediately; poll until the purgeable
            // rows are gone (bounded), then assert the kept rows.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            List<Guid> remaining = new();
            while (DateTime.UtcNow < deadline)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
                remaining = await db.RefreshTokens.AsNoTracking()
                    .Select(t => t.Id).ToListAsync();
                if (!remaining.Contains(purgedRevokedId)
                    && !remaining.Contains(purgedUnrevokedId))
                    break;
                await Task.Delay(100);
            }
            Assert.Contains(keptRevokedId, remaining);
            Assert.Contains(keptLegacyId, remaining);
            Assert.DoesNotContain(purgedRevokedId, remaining);
            Assert.DoesNotContain(purgedUnrevokedId, remaining);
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
    public async Task Retention_PurgesGooglePendingAtExpiry_NotAfterGrace()
    {
        // Master auth 2026-12-22: pending Google rows hold a provider
        // subject/email snapshot and carry no replay signal, so they
        // purge at expiry — not expiry + 1d grace like token rows.
        var now = new DateTime(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc);
        var time = new FixedTimeProvider(new DateTimeOffset(now));
        var path = Path.Combine(Path.GetTempPath(),
            $"corekit_retention_pending_{Guid.NewGuid():N}.db");
        var expiredId = Guid.NewGuid();   // expired 1h ago: purged now
        var liveId = Guid.NewGuid();      // expires in 5m: kept

        PendingExternalRegistration Pending(Guid id, DateTime expires) => new()
        {
            Id = id,
            Kind = PendingExternalKinds.Complete,
            Provider = "google",
            Intent = "register",
            ProviderSubject = "sub-" + id.ToString("N"),
            Email = "pending@example.com",
            NormalizedEmail = IdentityNormalizer.NormalizeEmail("pending@example.com"),
            CreatedAtUtc = expires.AddMinutes(-15),
            ExpiresAtUtc = expires
        };

        var services = new ServiceCollection();
        services.AddDbContext<IdentityDbContext>(o =>
            o.UseSqlite($"Data Source={path};Foreign Keys=True"));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.PendingExternalRegistrations.AddRange(
                Pending(expiredId, now.AddHours(-1)),
                Pending(liveId, now.AddMinutes(5)));
            await db.SaveChangesAsync();
        }

        var retention = new IdentityTokenRetentionService(
            scopes, time, NullLogger<IdentityTokenRetentionService>.Instance,
            Options.Create(new JwtOptions { RefreshTokenAbsoluteDays = 90 }));
        await retention.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            List<Guid> remaining = new();
            while (DateTime.UtcNow < deadline)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
                remaining = await db.PendingExternalRegistrations.AsNoTracking()
                    .Select(t => t.Id).ToListAsync();
                if (!remaining.Contains(expiredId))
                    break;
                await Task.Delay(100);
            }
            Assert.DoesNotContain(expiredId, remaining);
            Assert.Contains(liveId, remaining);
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
