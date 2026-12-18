using System.Data.Common;
using CoreKit.Identity.Email;
using CoreKit.Identity.Services;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreKit.Identity.Tests;

/// <summary>
/// CTO-06 durable email queue. Each fact pins one behaviour against persisted
/// state read back through a fresh context: payload encrypted at rest (no
/// recipient/token in the row), delivery clears the payload, bounded
/// retry/backoff, dead-lettering with payload cleared, expired tokens never
/// mailed, foreign leases respected, a missing transport never marked sent,
/// and operator stats/purge. The scripted sender is the host transport.
/// </summary>
public sealed class IdentityEmailQueueTests : IDisposable
{
    private readonly TestEnv _env = new();
    private readonly List<IdentityDbContext> _contexts = new();
    private readonly IdentityEmailPayloadProtector _protector =
        new("email-queue-test-signing-key-0123456789abcdef");

    public void Dispose()
    {
        foreach (var context in _contexts) context.Dispose();
        _env.Dispose();
    }

    private DateTime Now => _env.Time.GetUtcNow().UtcDateTime;

    private sealed class ScriptedSender : IIdentityEmailSender
    {
        private readonly Func<Task> _handler;
        public ScriptedSender(Func<Task>? handler = null)
            => _handler = handler ?? (() => Task.CompletedTask);

        public List<EmailVerificationMessage> Verifications { get; } = new();
        public List<PasswordResetMessage> Resets { get; } = new();
        public int Notices { get; private set; }

        public async Task SendEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default)
        {
            Verifications.Add(message);
            await _handler();
        }

        public async Task SendPasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default)
        {
            Resets.Add(message);
            await _handler();
        }

        public async Task SendRegistrationAttemptNoticeAsync(
            Guid userId, string email, string? displayName, CancellationToken ct = default)
        {
            Notices++;
            await _handler();
        }
    }

    private IdentityDbContext NewContext()
    {
        var context = _env.NewContext();
        _contexts.Add(context);
        return context;
    }

    private IdentityEmailQueue NewQueue()
        => new(NewContext(), _protector, _env.Time, NullLogger<IdentityEmailQueue>.Instance);

    private IdentityEmailDispatcher NewDispatcher(
        IIdentityEmailSender sender, IdentityEmailQueueOptions? options = null)
        => new(NewContext(), sender, _protector,
            Options.Create(options ?? new IdentityEmailQueueOptions()),
            _env.Time, NullLogger<IdentityEmailDispatcher>.Instance);

    private async Task<IdentityEmailOutboxMessage> ReadOnlyRowAsync()
    {
        using var db = _env.NewContext();
        return await db.EmailOutboxMessages.AsNoTracking().SingleAsync();
    }

    private Task EnqueueVerificationAsync(string token = "raw-verification-token", DateTime? expiresAt = null)
        => NewQueue().EnqueueEmailVerificationAsync(new EmailVerificationMessage(
            _env.OwnerUserId, "owner@example.com", "Owner", token, expiresAt ?? Now.AddHours(24)));

    [Fact]
    public async Task EnqueuedPayload_IsEncryptedAtRest_NoRecipientOrTokenInRow()
    {
        await EnqueueVerificationAsync();

        var row = await ReadOnlyRowAsync();
        Assert.Equal(IdentityEmailStatus.Pending, row.Status);
        Assert.NotNull(row.PayloadCiphertext);
        Assert.DoesNotContain("owner@example.com", row.PayloadCiphertext);
        Assert.DoesNotContain("raw-verification-token", row.PayloadCiphertext);
        Assert.DoesNotContain("Owner", row.PayloadCiphertext);
    }

    [Fact]
    public async Task Dispatch_SendsThroughTransport_AndClearsPayload()
    {
        await EnqueueVerificationAsync();
        var sender = new ScriptedSender();

        var sent = await NewDispatcher(sender).DispatchPendingAsync();

        Assert.Equal(1, sent);
        var message = Assert.Single(sender.Verifications);
        Assert.Equal("owner@example.com", message.Email);
        Assert.Equal("raw-verification-token", message.Token);
        var row = await ReadOnlyRowAsync();
        Assert.Equal(IdentityEmailStatus.Sent, row.Status);
        Assert.NotNull(row.SentAt);
        Assert.Null(row.PayloadCiphertext);
        Assert.Null(row.LastError);
    }

    [Fact]
    public async Task Dispatch_ProviderFailure_RetriesWithBackoff_ThenSucceeds()
    {
        await EnqueueVerificationAsync();
        var failing = new ScriptedSender(
            () => throw new InvalidOperationException("smtp down for owner@example.com"));

        Assert.Equal(0, await NewDispatcher(failing).DispatchPendingAsync());

        var row = await ReadOnlyRowAsync();
        Assert.Equal(IdentityEmailStatus.Pending, row.Status);
        Assert.Equal(1, row.AttemptCount);
        Assert.True(row.NextAttemptAt > Now);
        // Failure KIND only: provider text (with the recipient) never stored.
        Assert.Equal(nameof(InvalidOperationException), row.LastError);
        Assert.NotNull(row.PayloadCiphertext);

        // Not due yet: a dispatch now must not re-attempt.
        var sender = new ScriptedSender();
        Assert.Equal(0, await NewDispatcher(sender).DispatchPendingAsync());
        Assert.Empty(sender.Verifications);

        _env.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await NewDispatcher(sender).DispatchPendingAsync());
        Assert.Single(sender.Verifications);
        Assert.Equal(IdentityEmailStatus.Sent, (await ReadOnlyRowAsync()).Status);
    }

    [Fact]
    public async Task Dispatch_ExhaustsAttempts_DeadLettersAndClearsPayload()
    {
        await EnqueueVerificationAsync();
        var options = new IdentityEmailQueueOptions
        {
            MaxAttempts = 2,
            BaseBackoff = TimeSpan.FromSeconds(1),
            MaxBackoff = TimeSpan.FromSeconds(1)
        };
        var failing = new ScriptedSender(() => throw new TimeoutException());

        await NewDispatcher(failing, options).DispatchPendingAsync();
        _env.Time.Advance(TimeSpan.FromMinutes(1));
        await NewDispatcher(failing, options).DispatchPendingAsync();

        var row = await ReadOnlyRowAsync();
        Assert.Equal(IdentityEmailStatus.DeadLettered, row.Status);
        Assert.Equal(2, row.AttemptCount);
        Assert.NotNull(row.DeadLetteredAt);
        Assert.Null(row.PayloadCiphertext);
        Assert.Equal(nameof(TimeoutException), row.LastError);

        // Dead letters are never re-attempted.
        _env.Time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await NewDispatcher(new ScriptedSender(), options).DispatchPendingAsync());
    }

    [Fact]
    public async Task Dispatch_ExpiredToken_DeadLettersWithoutSending()
    {
        await EnqueueVerificationAsync(expiresAt: Now.AddMinutes(5));
        _env.Time.Advance(TimeSpan.FromMinutes(6));
        var sender = new ScriptedSender();

        Assert.Equal(0, await NewDispatcher(sender).DispatchPendingAsync());

        Assert.Empty(sender.Verifications);
        var row = await ReadOnlyRowAsync();
        Assert.Equal(IdentityEmailStatus.DeadLettered, row.Status);
        Assert.Equal("token_expired", row.LastError);
        Assert.Null(row.PayloadCiphertext);
    }

    [Fact]
    public async Task Dispatch_ForeignLease_IsNotClaimed()
    {
        await EnqueueVerificationAsync();
        using (var db = _env.NewContext())
        {
            await db.EmailOutboxMessages.ExecuteUpdateAsync(s => s
                .SetProperty(m => m.LeaseOwner, "another-host:1:abc")
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)Now.AddMinutes(5)));
        }
        var sender = new ScriptedSender();

        Assert.Equal(0, await NewDispatcher(sender).DispatchPendingAsync());
        Assert.Empty(sender.Verifications);
        Assert.Equal(IdentityEmailStatus.Pending, (await ReadOnlyRowAsync()).Status);
    }

    [Fact]
    public async Task Dispatch_NoTransportConfigured_NeverMarksSent()
    {
        await EnqueueVerificationAsync();
        var nullSender = new NullIdentityEmailSender(NullLogger<NullIdentityEmailSender>.Instance);

        Assert.Equal(0, await NewDispatcher(nullSender).DispatchPendingAsync());

        var row = await ReadOnlyRowAsync();
        Assert.Equal(IdentityEmailStatus.Pending, row.Status);
        Assert.Equal("no_sender_configured", row.LastError);
    }

    [Fact]
    public async Task Stats_CountPendingAndDeadLettered_WithOldestAge()
    {
        await EnqueueVerificationAsync();
        await NewQueue().EnqueueRegistrationAttemptNoticeAsync(
            _env.OwnerUserId, "owner@example.com", "Owner");
        using (var db = _env.NewContext())
        {
            var notice = await db.EmailOutboxMessages
                .SingleAsync(m => m.Kind == IdentityEmailKind.RegistrationAttemptNotice);
            notice.Status = IdentityEmailStatus.DeadLettered;
            notice.DeadLetteredAt = Now;
            notice.PayloadCiphertext = null;
            await db.SaveChangesAsync();
        }
        _env.Time.Advance(TimeSpan.FromMinutes(10));

        var stats = await NewDispatcher(new ScriptedSender()).GetStatsAsync();

        Assert.Equal(1, stats.Pending);
        Assert.Equal(1, stats.DeadLettered);
        Assert.Equal(TimeSpan.FromMinutes(10), stats.OldestPendingAge);
    }

    [Fact]
    public async Task Purge_RemovesOnlyTerminalRowsPastRetention()
    {
        await EnqueueVerificationAsync();
        var sender = new ScriptedSender();
        await NewDispatcher(sender).DispatchPendingAsync();
        Assert.Equal(IdentityEmailStatus.Sent, (await ReadOnlyRowAsync()).Status);

        var dispatcher = NewDispatcher(sender);
        Assert.Equal(0, await dispatcher.PurgeTerminalAsync());

        _env.Time.Advance(TimeSpan.FromDays(31));
        Assert.Equal(1, await dispatcher.PurgeTerminalAsync());
        using var db = _env.NewContext();
        Assert.Equal(0, await db.EmailOutboxMessages.CountAsync());
    }

    [Fact]
    public async Task DecoyWork_PersistsAndSendsNothing()
    {
        // Must-fix 5: decoy work mirrors an enqueue's shape but must leave
        // no row behind for the dispatcher (or operators) to see.
        await NewQueue().PerformDecoyWorkAsync();
        await NewQueue().PerformDecoyWorkAsync();

        using var db = _env.NewContext();
        Assert.Equal(0, await db.EmailOutboxMessages.CountAsync());
    }

    /// <summary>Simulates the claim race: after candidate selection, just
    /// before the claim UPDATE executes, another dispatcher attempts the
    /// row, fails and pushes NextAttemptAt into backoff (lease cleared).</summary>
    private sealed class PushBackoffBeforeClaimInterceptor(TestEnv env, DateTime nextAttemptAt)
        : DbCommandInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_fired
                && command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("Identity_EmailOutboxMessages", StringComparison.Ordinal))
            {
                _fired = true;
                using var db = env.NewContext();
                await db.EmailOutboxMessages.ExecuteUpdateAsync(
                    s => s.SetProperty(m => m.NextAttemptAt, nextAttemptAt), cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Dispatch_ClaimRechecksNextAttemptAt_BackoffPushedMidClaimIsNotRetriedEarly()
    {
        // Must-fix 5: candidate selection saw the row due; by claim time
        // its NextAttemptAt is in the future. The claim predicate must
        // recheck NextAttemptAt and refuse, or backoff is defeated.
        await EnqueueVerificationAsync();
        var interceptor = new PushBackoffBeforeClaimInterceptor(_env, Now.AddHours(1));
        var context = _env.NewContext(interceptor);
        _contexts.Add(context);
        var sender = new ScriptedSender();
        var racingDispatcher = new IdentityEmailDispatcher(
            context, sender, _protector,
            Options.Create(new IdentityEmailQueueOptions()),
            _env.Time, NullLogger<IdentityEmailDispatcher>.Instance);

        Assert.Equal(0, await racingDispatcher.DispatchPendingAsync());
        Assert.Empty(sender.Verifications);

        var row = await ReadOnlyRowAsync();
        Assert.Equal(IdentityEmailStatus.Pending, row.Status);
        Assert.Equal(0, row.AttemptCount);
        Assert.Null(row.LeaseOwner);
        Assert.True(row.NextAttemptAt > Now);
    }

    [Fact]
    public async Task PasswordReset_RoundTripsTokenAndReturnTo()
    {
        await NewQueue().EnqueuePasswordResetAsync(new PasswordResetMessage(
            _env.OwnerUserId, "owner@example.com", "Owner",
            "signed-reset-token", Now.AddHours(24), "platform"));
        var sender = new ScriptedSender();

        Assert.Equal(1, await NewDispatcher(sender).DispatchPendingAsync());

        var message = Assert.Single(sender.Resets);
        Assert.Equal("signed-reset-token", message.Token);
        Assert.Equal("platform", message.ReturnTo);
    }
}
