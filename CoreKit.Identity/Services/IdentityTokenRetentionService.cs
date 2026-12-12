using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using CoreKit.Identity.Persistence;

namespace CoreKit.Identity.Services;

/// <summary>
/// Deletes refresh / e-mail-verification tokens one day after they expired. Revoked-but-unexpired
/// refresh tokens are kept on purpose: they are what makes replay detection work.
/// </summary>
public sealed class IdentityTokenRetentionService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan Grace = TimeSpan.FromDays(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityTokenRetentionService> _logger;

    public IdentityTokenRetentionService(
        IServiceScopeFactory scopes, TimeProvider time, ILogger<IdentityTokenRetentionService> logger)
    {
        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PurgeAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Identity token retention pass failed."); }

            try { await Task.Delay(Interval, _time, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PurgeAsync(CancellationToken ct)
    {
        const int batchSize = 1000;
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var cutoff = _time.GetUtcNow().UtcDateTime - Grace;

        var totalRefresh = 0;
        int deleted;
        do
        {
            deleted = await db.RefreshTokens
                .Where(t => t.ExpiresAt < cutoff)
                .OrderBy(t => t.ExpiresAt)
                .Take(batchSize)
                .ExecuteDeleteAsync(ct);
            totalRefresh += deleted;
        } while (deleted == batchSize);

        var totalVerify = 0;
        do
        {
            deleted = await db.EmailVerificationTokens
                .Where(t => t.ExpiresAt < cutoff)
                .OrderBy(t => t.ExpiresAt)
                .Take(batchSize)
                .ExecuteDeleteAsync(ct);
            totalVerify += deleted;
        } while (deleted == batchSize);

        // Audit A-07: expired platform revocations. H-2: system scope —
        // the table's FORCE RLS hides rows from a context-less worker.
        using (scope.ServiceProvider
                   .GetService<CoreKit.Identity.Contracts.IIdentitySystemScope>()?.EnterSystem())
        {
            await db.PlatformRevokedTokens
                .Where(t => t.ExpiresAtUtc < cutoff).ExecuteDeleteAsync(ct);
        }

        // Audit A-13: unconfirmed registrations expire after 30 days,
        // freeing the squatted email/mobile. The deletion event runs so
        // Tenant/Access clean up anything attached (normally nothing:
        // onboarding requires a verified email).
        var staleCutoff = _time.GetUtcNow().UtcDateTime.AddDays(-30);
        var stale = await db.Users
            .Where(u => !u.EmailConfirmed && u.CreatedAt < staleCutoff)
            .OrderBy(u => u.CreatedAt).Take(batchSize).ToListAsync(ct);
        if (stale.Count > 0)
        {
            var publisher = scope.ServiceProvider
                .GetService<CoreKit.Identity.Contracts.IIdentityEventPublisher>();
            foreach (var user in stale)
            {
                if (publisher is not null)
                    await publisher.PublishAsync(
                        new CoreKit.Identity.Contracts.IdentityUserDeleted(
                            user.Id, _time.GetUtcNow().UtcDateTime), ct);
                db.Users.Remove(user);
            }
            await db.SaveChangesAsync(ct);
            _logger.LogInformation(
                "Identity retention removed {Count} stale unconfirmed registration(s).", stale.Count);
        }

        if (totalRefresh > 0 || totalVerify > 0)
            _logger.LogInformation(
                "Identity token retention removed {Refresh} refresh and {Verify} verification token(s).", totalRefresh, totalVerify);
    }
}
