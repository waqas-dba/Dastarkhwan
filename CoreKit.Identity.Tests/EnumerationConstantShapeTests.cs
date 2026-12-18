using CoreKit.Identity.Repositories;
using Microsoft.Extensions.Caching.Memory;

namespace CoreKit.Identity.Tests;

/// <summary>
/// Must-fix 5: enumeration-sensitive silent-success paths perform
/// constant-shape work. Forgot-password, resend-verification and duplicate
/// registration queue real mail inline (CTO-06) only when the account
/// exists / is not cooling down; every branch that queues nothing must run
/// decoy queue work instead, so response timing cannot reveal whether an
/// email/mobile is registered. These facts pin the decoy on each branch
/// (the fake queue counts it) and that the real branch does NOT decoy.
/// </summary>
public sealed class EnumerationConstantShapeTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    private PasswordResetService NewPasswordReset(FakeIdentityEmailQueue queue) => new(
        _env.UserRepository,
        new UserLockoutRepository(_env.Db),
        _env.Hasher,
        new PasswordResetTokenProtector("enumeration-test-signing-key-0123456789abcdef"),
        queue,
        new MemoryCache(new MemoryCacheOptions()),
        Options.Create(new IdentityPasswordResetOptions()),
        _env.Time,
        NullLogger<PasswordResetService>.Instance);

    private EmailVerificationService NewVerification(FakeIdentityEmailQueue queue) => new(
        _env.UserRepository,
        new EmailVerificationTokenRepository(_env.Db),
        _env.CurrentUser,
        queue,
        Options.Create(new IdentityEmailVerificationOptions()),
        _env.Time,
        NullLogger<EmailVerificationService>.Instance);

    private Guid SeedUnconfirmedUser(string email)
    {
        var id = Guid.NewGuid();
        _env.Db.Users.Add(new User
        {
            Id = id,
            Email = email,
            NormalizedEmail = IdentityNormalizer.NormalizeEmail(email),
            Mobile = "+923001000099",
            NormalizedMobile = "+923001000099",
            PasswordHash = _env.Hasher.Hash("UnconfirmedPass123!"),
            DisplayName = "Unconfirmed User",
            IsActive = true,
            EmailConfirmed = false,
            CreatedAt = _env.Time.GetUtcNow().UtcDateTime
        });
        _env.Db.SaveChanges();
        return id;
    }

    [Fact]
    public async Task ForgotPassword_UnknownInactiveMalformedCooldown_AllDecoy_KnownQueues()
    {
        var queue = new FakeIdentityEmailQueue();
        var service = NewPasswordReset(queue);

        // Unknown address: silent success + decoy, nothing queued.
        ResultAssert.Ok(await service.RequestAsync(
            new ForgotPasswordRequest { Email = "nobody@example.com" }));
        Assert.Equal(0, queue.PasswordResetEnqueued);
        Assert.Equal(1, queue.DecoyWorkPerformed);

        // Inactive account: same shape, and the begin-update predicate
        // must not stamp the inactive row.
        ResultAssert.Ok(await service.RequestAsync(
            new ForgotPasswordRequest { Email = "inactive@example.com" }));
        Assert.Equal(0, queue.PasswordResetEnqueued);
        Assert.Equal(2, queue.DecoyWorkPerformed);
        var inactive = await _env.UserRepository.FindByIdAsync(_env.InactiveUserId);
        Assert.Null(inactive!.LastPasswordResetRequestedAtUtc);

        // Malformed address: same silent answer, decoy work.
        ResultAssert.Ok(await service.RequestAsync(
            new ForgotPasswordRequest { Email = "not-an-email" }));
        Assert.Equal(3, queue.DecoyWorkPerformed);

        // Known active account: real mail queued, no decoy.
        ResultAssert.Ok(await service.RequestAsync(
            new ForgotPasswordRequest { Email = "owner@example.com" }));
        Assert.Equal(1, queue.PasswordResetEnqueued);
        Assert.Equal(3, queue.DecoyWorkPerformed);

        // Immediate repeat inside cooldown: nothing queued, decoy instead
        // (cooldown timing must not reveal the account).
        ResultAssert.Ok(await service.RequestAsync(
            new ForgotPasswordRequest { Email = "owner@example.com" }));
        Assert.Equal(1, queue.PasswordResetEnqueued);
        Assert.Equal(4, queue.DecoyWorkPerformed);
    }

    [Fact]
    public async Task ResendVerification_UnknownConfirmedMalformedCooldown_AllDecoy_UnconfirmedQueues()
    {
        var queue = new FakeIdentityEmailQueue();
        var service = NewVerification(queue);
        SeedUnconfirmedUser("unconfirmed@example.com");

        // Unknown address.
        ResultAssert.Ok(await service.ResendByEmailAsync(
            new ResendVerificationRequest { Email = "nobody@example.com" }));
        Assert.Equal(0, queue.VerificationEnqueued);
        Assert.Equal(2, queue.DecoyWorkPerformed);

        // Already-confirmed account (owner seed): indistinguishable.
        ResultAssert.Ok(await service.ResendByEmailAsync(
            new ResendVerificationRequest { Email = "owner@example.com" }));
        Assert.Equal(0, queue.VerificationEnqueued);
        Assert.Equal(4, queue.DecoyWorkPerformed);

        // Malformed address.
        ResultAssert.Ok(await service.ResendByEmailAsync(
            new ResendVerificationRequest { Email = "not-an-email" }));
        Assert.Equal(6, queue.DecoyWorkPerformed);

        // Unconfirmed account: real mail queued, no decoy.
        ResultAssert.Ok(await service.ResendByEmailAsync(
            new ResendVerificationRequest { Email = "unconfirmed@example.com" }));
        Assert.Equal(1, queue.VerificationEnqueued);
        Assert.Equal(6, queue.DecoyWorkPerformed);

        // Immediate repeat inside cooldown: decoy, nothing more queued.
        ResultAssert.Ok(await service.ResendByEmailAsync(
            new ResendVerificationRequest { Email = "unconfirmed@example.com" }));
        Assert.Equal(1, queue.VerificationEnqueued);
        Assert.Equal(7, queue.DecoyWorkPerformed);
    }

    [Fact]
    public async Task DuplicateRegistration_HolderNoticeSuppressedByCooldown_Decoys()
    {
        var queue = new FakeIdentityEmailQueue();
        var registration = new RegistrationService(
            _env.UserRepository, _env.Hasher, new FakeEmailVerificationService(), queue,
            Options.Create(new IdentityRegistrationOptions()), _env.Time,
            NullLogger<RegistrationService>.Instance, new RegisterRequestValidator(),
            new MemoryCache(new MemoryCacheOptions()));
        RegisterRequest Duplicate(string email) => new()
        {
            Email = email,
            Password = "DuplicatePass123!",
            DisplayName = "Duplicate",
            Mobile = "03001000001" // owner's mobile (TestEnv seed)
        };

        // First duplicate queues the holder notice; repeats inside the
        // holder-notice cooldown queue nothing but must still do
        // queue-shaped decoy work.
        ResultAssert.Ok(await registration.RegisterAsync(Duplicate("a@example.com")));
        Assert.Equal(1, queue.AttemptNoticesEnqueued);
        Assert.Equal(0, queue.DecoyWorkPerformed);

        ResultAssert.Ok(await registration.RegisterAsync(Duplicate("b@example.com")));
        ResultAssert.Ok(await registration.RegisterAsync(Duplicate("c@example.com")));
        Assert.Equal(1, queue.AttemptNoticesEnqueued);
        Assert.Equal(2, queue.DecoyWorkPerformed);
    }
}
