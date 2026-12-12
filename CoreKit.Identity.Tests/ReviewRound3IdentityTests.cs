using CoreKit.Identity.Contracts;
using Microsoft.Extensions.Caching.Memory;

namespace CoreKit.Identity.Tests;

/// <summary>Review R3: H-2 revocation system scope, M-6 holder cooldown.</summary>
public sealed class ReviewRound3IdentityTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    private sealed class CountingScope : IIdentitySystemScope
    {
        public int Entered;
        private sealed class Scope : IDisposable { public void Dispose() { } }
        public IDisposable EnterSystem() { Entered++; return new Scope(); }
    }

    [Fact]
    public async Task Revocation_ReadAndWrite_EnterSystemScope()
    {
        var scope = new CountingScope();
        var revocation = new PlatformTokenRevocation(
            new MemoryCache(new MemoryCacheOptions()), scope);
        using var db = _env.NewContext();
        var now = _env.Time.GetUtcNow().UtcDateTime;
        await revocation.RevokeAsync(db, "jti-1", now.AddMinutes(10), now);
        Assert.True(scope.Entered >= 1);
        // Fresh cache so the DB read path (not the fast path) is exercised.
        var reader = new PlatformTokenRevocation(
            new MemoryCache(new MemoryCacheOptions()), scope);
        var before = scope.Entered;
        Assert.True(await reader.IsRevokedAsync(db, "jti-1", now));
        Assert.True(scope.Entered > before);
        Assert.False(await reader.IsRevokedAsync(db, "jti-other", now));
    }

    private sealed class CountingWork : IIdentityBackgroundWork
    {
        public int Enqueued;
        public bool TryEnqueue(Func<IServiceProvider, CancellationToken, Task> work)
        {
            Enqueued++;
            return true;
        }
    }

    [Fact]
    public async Task DuplicateRegistration_HolderNotice_CooldownPerHolder()
    {
        var work = new CountingWork();
        var registration = new RegistrationService(
            _env.UserRepository, _env.Hasher, work,
            Options.Create(new IdentityRegistrationOptions()), _env.Time,
            NullLogger<RegistrationService>.Instance, new RegisterRequestValidator(),
            new MemoryCache(new MemoryCacheOptions()));
        RegisterRequest Duplicate(string email) => new()
        {
            Email = email,
            Password = "Str0ngPassw0rd!",
            DisplayName = "Duplicate",
            Mobile = "03001000001" // owner's mobile (TestEnv seed)
        };
        // Three duplicate attempts against the same holder: one notice.
        ResultAssert.Ok(await registration.RegisterAsync(Duplicate("a@example.com")));
        ResultAssert.Ok(await registration.RegisterAsync(Duplicate("b@example.com")));
        ResultAssert.Ok(await registration.RegisterAsync(Duplicate("c@example.com")));
        Assert.Equal(1, work.Enqueued);
    }
}
