using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Services;

/// <summary>
/// Deletes e-mail-verification tokens one day after they expired, and
/// refresh tokens one day after they expired — except REVOKED refresh
/// tokens, which are kept until their family's absolute expiry plus
/// the same one-day grace (B-4, auth audit 2026-12-22). A revoked row
/// is the replay-detection record: purging it at its own expiry + 1d
/// while its successor/family lives on (sliding 14d, absolute 90d)
/// turned a replayed stolen token into a plain unknown-token refusal
/// and lost the family-revocation theft signal. Never-revoked expired
/// rows carry no such signal and still purge at expiry + 1d.
/// </summary>
public sealed class IdentityTokenRetentionService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan Grace = TimeSpan.FromDays(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityTokenRetentionService> _logger;
    private readonly int _refreshAbsoluteDays;

    public IdentityTokenRetentionService(
        IServiceScopeFactory scopes, TimeProvider time, ILogger<IdentityTokenRetentionService> logger,
        IOptions<JwtOptions>? jwtOptions = null)
    {
        _scopes = scopes;
        _time = time;
        _logger = logger;
        // Same absolute cap SessionIssuer enforces; a deployment that
        // disables the cap (0) still bounds replay-record retention to
        // the default 90 days from family start rather than forever.
        var absoluteDays = jwtOptions?.Value.RefreshTokenAbsoluteDays ?? 90;
        _refreshAbsoluteDays = absoluteDays > 0 ? absoluteDays : 90;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[WORKER] Service started | Name=IdentityTokenRetentionService");

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PurgeAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogError(ex, "[WORKER] Retention pass failed | ErrorType={ErrorType}", ex.GetType().Name); }

            try { await Task.Delay(Interval, _time, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        _logger.LogInformation("[WORKER] Service stopped | Name=IdentityTokenRetentionService");
    }

    private async Task PurgeAsync(CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        const int batchSize = 1000;
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var cutoff = _time.GetUtcNow().UtcDateTime - Grace;

        // B-4: a revoked row is deletable only once its family is past
        // absolute expiry (+ grace, via cutoff): family start is
        // FamilyStartedAt, falling back to the row's CreatedAt for
        // pre-column legacy rows.
        var familyStartCutoff = cutoff.AddDays(-_refreshAbsoluteDays);
        var totalRefresh = 0;
        int deleted;
        do
        {
            deleted = await db.RefreshTokens
                .Where(t => t.ExpiresAt < cutoff
                    && (t.RevokedAt == null
                        || (t.FamilyStartedAt ?? t.CreatedAt) < familyStartCutoff))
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
        // Phase 2 Lane B: activation tokens are tenant-policied too.
        // Used/revoked rows past the grace are purged here; OPEN rows
        // (even expired) are kept, because the stale-account sweep
        // below treats an open token as the pending-employee exemption
        // and a manager can still reissue the link.
        using (scope.ServiceProvider
                   .GetService<CoreKit.Identity.Contracts.IIdentitySystemScope>()?.EnterSystem())
        {
            await db.PlatformRevokedTokens
                .Where(t => t.ExpiresAtUtc < cutoff).ExecuteDeleteAsync(ct);
            await db.AccountActivationTokens
                .Where(t => (t.UsedAt != null || t.RevokedAt != null)
                    && t.ExpiresAt < cutoff)
                .ExecuteDeleteAsync(ct);
            // Google sign-in pending state: minutes-lived, single-use.
            // Purged at expiry, NOT expiry + grace (master auth
            // 2026-12-22): unlike revoked refresh rows these carry no
            // replay signal worth keeping — a consumed/expired state
            // simply fails lookup — while the complete kind holds a
            // provider subject/email/name snapshot that must not linger
            // an extra day.
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            await db.PendingExternalRegistrations
                .Where(t => t.ExpiresAtUtc < nowUtc)
                .ExecuteDeleteAsync(ct);
        }

        // Audit A-13: unconfirmed registrations expire after 30 days,
        // freeing the squatted email/mobile. The deletion event runs so
        // Tenant/Access clean up anything attached (normally nothing:
        // onboarding requires a verified email).
        //
        // T4-01 exemptions — an unconfirmed account that somebody with
        // authority already attached to a live structure is NOT a
        // squatted registration and must never be swept:
        // - active platform members (admin-created staff awaiting
        //   verification, possibly holding Administrator assignments);
        // - pending D-154 employees: an unused, unrevoked activation
        //   token means a manager still expects them (removal/deactivate
        //   revokes the token, which ends the exemption). Token expiry
        //   alone does not end it — the manager can reissue the link,
        //   but cannot resurrect a deleted account.
        // The member check resolves from the pass scope (the provider
        // is scoped; this worker is a singleton). If it throws, the
        // stale sweep is skipped this pass rather than deleting on
        // unknown membership. No provider wired = standalone Identity
        // with no platform concept, previous behaviour.
        var staleCutoff = _time.GetUtcNow().UtcDateTime.AddDays(-30);
        // REV-R2-04: exemptions must not starve the sweep. Taking the
        // oldest batch and filtering exemptions in memory meant 1000
        // exempt oldest accounts hid every deletable account behind
        // them, forever. Pending employees are now excluded IN the
        // query (same context), and the platform-member exemption
        // (external provider) is paged past: pages are scanned in a
        // stable order until a full batch of deletable accounts is
        // collected or the stale set is exhausted. Nothing is deleted
        // during the scan, so offset paging is stable. If the member
        // check throws at any page, the whole sweep is skipped this
        // pass rather than deleting on unknown membership.
        var memberProvider = scope.ServiceProvider
            .GetService<CoreKit.Identity.Contracts.IPlatformMemberProvider>();
        var stale = new List<CoreKit.Identity.Entities.User>();
        var keptExempt = 0;
        var membershipUnknown = false;
        for (var page = 0; stale.Count < batchSize; page++)
        {
            // Phase 2 Lane B: the pending-employee exemption subquery
            // reads tenant-policied activation tokens from a
            // context-less worker; without system scope RLS hides every
            // token, the exemption silently vanishes, and pending
            // employees become deletable stale registrations
            // post-activation.
            List<CoreKit.Identity.Entities.User> candidates;
            using (scope.ServiceProvider
                       .GetService<CoreKit.Identity.Contracts.IIdentitySystemScope>()?.EnterSystem())
            {
                candidates = await db.Users
                    .Where(u => !u.EmailConfirmed && u.CreatedAt < staleCutoff
                        && !db.AccountActivationTokens.Any(t => t.UserId == u.Id
                            && t.UsedAt == null && t.RevokedAt == null))
                    .OrderBy(u => u.CreatedAt).ThenBy(u => u.Id)
                    .Skip(page * batchSize).Take(batchSize).ToListAsync(ct);
            }
            if (candidates.Count == 0)
                break;
            IReadOnlySet<Guid> platformMemberIds = new HashSet<Guid>();
            if (memberProvider is not null)
            {
                try
                {
                    platformMemberIds = await memberProvider
                        .GetPlatformMemberIdsAsync(
                            candidates.Select(u => u.Id).ToList(), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex,
                        "Identity retention could not verify platform membership; " +
                        "skipping the stale-unconfirmed sweep this pass.");
                    membershipUnknown = true;
                    break;
                }
            }
            keptExempt += candidates.Count(u => platformMemberIds.Contains(u.Id));
            stale.AddRange(candidates.Where(u => !platformMemberIds.Contains(u.Id)));
            if (candidates.Count < batchSize)
                break;
        }
        if (membershipUnknown)
            stale = new List<CoreKit.Identity.Entities.User>();
        else
        {
            if (keptExempt > 0)
                _logger.LogInformation(
                    "Identity retention kept {Count} stale unconfirmed account(s) " +
                    "that are platform members (pending employees are excluded in-query).",
                    keptExempt);
            stale = stale.Take(batchSize).ToList();
        }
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

        stopwatch.Stop();
        if (totalRefresh > 0 || totalVerify > 0 || stale.Count > 0)
            _logger.LogInformation(
                "[WORKER] Retention pass completed | RemovedRefresh={Refresh} | RemovedVerification={Verification} | RemovedStale={Stale} | DurationMs={DurationMs}",
                totalRefresh, totalVerify, stale.Count, stopwatch.ElapsedMilliseconds);
        else
            _logger.LogDebug(
                "[WORKER] Retention pass completed | Nothing due | DurationMs={DurationMs}",
                stopwatch.ElapsedMilliseconds);
    }
}
