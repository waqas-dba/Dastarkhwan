using System.Security.Claims;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Email;
using CoreKit.Identity.Interfaces;
using Microsoft.AspNetCore.Http;

/// <summary>Fixed clock so tests are deterministic.</summary>
public sealed class FixedTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FixedTimeProvider(DateTimeOffset now) => _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Fake current user read from claims, so tests control who is signed in.</summary>
public sealed class FakeCurrentUserService : ICurrentUserService
{
    public Guid? UserId { get; set; }
    public string? Email { get; set; }

    public bool IsAuthenticated => UserId is not null;
}

/// <summary>
/// Fake authorization port for tests. Configure which operations are allowed; everything else is denied.
/// </summary>
public sealed class FakeIdentityAdminAuthorizer : IIdentityAdminAuthorizer
{
    private readonly HashSet<IdentityAdminOperation> _allowed = new();

    public void Allow(IdentityAdminOperation operation) => _allowed.Add(operation);

    public void Deny(IdentityAdminOperation operation) => _allowed.Remove(operation);

    public void AllowAll()
    {
        _allowed.Add(IdentityAdminOperation.ReadUsers);
        _allowed.Add(IdentityAdminOperation.CreateUsers);
        _allowed.Add(IdentityAdminOperation.UpdateUsers);
        _allowed.Add(IdentityAdminOperation.DeleteUsers);
    }

    public void DenyAll() => _allowed.Clear();

    public Task<bool> IsAllowedAsync(IdentityAdminOperation operation, CancellationToken ct = default)
        => Task.FromResult(_allowed.Contains(operation));
}

/// <summary>
public sealed class StubHasher : IPasswordHasher
{
    private readonly PasswordCheckResult _verifyResult;

    public StubHasher(PasswordCheckResult verifyResult) => _verifyResult = verifyResult;

    public int HashCallCount { get; private set; }

    public string Hash(string password)
    {
        HashCallCount++;
        return "hash:" + password;
    }

    public PasswordCheckResult Verify(string? passwordHash, string password) => _verifyResult;
}

/// <summary>
/// Harness accessor carrying the test context as a plain instance property —
/// deliberately NOT the real <see cref="HttpContextAccessor"/>. The real
/// accessor is backed by a static AsyncLocal shared by every accessor
/// instance on the async flow, so a fresh "empty" real accessor is empty
/// only if nothing earlier on the flow set the shared slot — its reads are
/// ambient-dependent. Instance state removes the shared slot entirely: the
/// context this fake was given is the context every read through it returns.
/// Production never hits the trap — DI supplies ONE accessor and the
/// pipeline sets it once per request. This fake models exactly that
/// contract. The parameterless construction models an actorless caller
/// (null context) — the shape the platform-auth harness needs, since the
/// service reads the accessor only on the revoke path. Adopted as the suite
/// standard in D-097, in the same shape as the Store/Catalog fakes.
/// </summary>
public sealed class TestHttpContextAccessor : IHttpContextAccessor
{
    public TestHttpContextAccessor() { }

    public TestHttpContextAccessor(Guid actorId)
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("sub", actorId.ToString()) }, "test"))
        };
    }

    public HttpContext? HttpContext { get; set; }
}

/// <summary>CTO-06: recording stand-in for the durable email queue. Counts
/// enqueues per kind instead of persisting rows; the real queue/dispatcher
/// are covered by IdentityEmailQueueTests.</summary>
public sealed class FakeIdentityEmailQueue : IIdentityEmailQueue
{
    public int VerificationEnqueued { get; private set; }
    public int PasswordResetEnqueued { get; private set; }
    public int AttemptNoticesEnqueued { get; private set; }
    public int DecoyWorkPerformed { get; private set; }
    public EmailVerificationMessage? LastVerification { get; private set; }
    public PasswordResetMessage? LastPasswordReset { get; private set; }

    public Task EnqueueEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default)
    {
        VerificationEnqueued++;
        LastVerification = message;
        return Task.CompletedTask;
    }

    public Task EnqueuePasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default)
    {
        PasswordResetEnqueued++;
        LastPasswordReset = message;
        return Task.CompletedTask;
    }

    public Task EnqueueRegistrationAttemptNoticeAsync(
        Guid userId, string email, string? displayName, CancellationToken ct = default)
    {
        AttemptNoticesEnqueued++;
        return Task.CompletedTask;
    }

    public Task PerformDecoyWorkAsync(CancellationToken ct = default)
    {
        DecoyWorkPerformed++;
        return Task.CompletedTask;
    }
}

/// <summary>Recording email-verification service for callers that only need
/// "a verification mail was requested for this user" (registration, admin
/// create). ResendByEmailAsync counts as a resend request.</summary>
public sealed class FakeEmailVerificationService : IEmailVerificationService
{
    public List<Guid> SentTo { get; } = new();
    public List<string> ResendsRequestedFor { get; } = new();

    public Task<IdentityResult> SendAsync(Guid userId, CancellationToken ct = default)
    {
        SentTo.Add(userId);
        return Task.FromResult(IdentityResult.Success());
    }

    public Task<IdentityResult> SendToCurrentUserAsync(CancellationToken ct = default)
        => Task.FromResult(IdentityResult.Success());

    public Task<IdentityResult> ResendByEmailAsync(ResendVerificationRequest request, CancellationToken ct = default)
    {
        ResendsRequestedFor.Add(request.Email);
        return Task.FromResult(IdentityResult.Success());
    }

    public Task<IdentityResult> VerifyAsync(VerifyEmailRequest request, CancellationToken ct = default)
        => Task.FromResult(IdentityResult.Success());
}
