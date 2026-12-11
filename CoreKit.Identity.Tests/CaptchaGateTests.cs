using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;

namespace CoreKit.Identity.Tests;

/// <summary>
/// B4: the captcha contract the widget answers. Mode Off (the default)
/// never challenges; Always without a token answers the machine-readable
/// auth.captcha_required, a token the provider rejects answers
/// auth.captcha_failed (fail-closed), and a verified token passes. The
/// gate runs before any account lookup and is keyed by identifier hash,
/// so the challenge reveals nothing about whether an account exists.
/// </summary>
public sealed class CaptchaGateTests
{
    private sealed class ScriptedVerifier(bool answer) : ICaptchaVerifier
    {
        public string? SeenToken { get; private set; }

        public Task<bool> VerifyAsync(string token, string? remoteIp, CancellationToken ct = default)
        {
            SeenToken = token;
            return Task.FromResult(answer);
        }
    }

    private static LoginRiskGate Gate(CaptchaMode mode, ICaptchaVerifier verifier)
        => new(
            new MemoryCache(new MemoryCacheOptions()),
            new HttpContextAccessor(),
            verifier,
            Array.Empty<ILoginRiskSignal>(),
            Options.Create(new IdentityCaptchaOptions { Mode = mode }));

    [Fact]
    public async Task Off_NeverChallenges_EvenWithoutToken()
    {
        var result = await Gate(CaptchaMode.Off, new ScriptedVerifier(false))
            .CheckAsync("USER@EXAMPLE.COM", captchaToken: null);
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task Always_WithoutToken_RequiresCaptcha()
    {
        var result = await Gate(CaptchaMode.Always, new ScriptedVerifier(true))
            .CheckAsync("USER@EXAMPLE.COM", captchaToken: null);
        Assert.True(result.IsFailure);
        Assert.Equal("auth.captcha_required", result.Error!.Code);
    }

    [Fact]
    public async Task Always_WithRejectedToken_FailsClosed()
    {
        var verifier = new ScriptedVerifier(false);
        var result = await Gate(CaptchaMode.Always, verifier)
            .CheckAsync("USER@EXAMPLE.COM", "bad-token");
        Assert.True(result.IsFailure);
        Assert.Equal("auth.captcha_failed", result.Error!.Code);
        Assert.Equal("bad-token", verifier.SeenToken);
    }

    [Fact]
    public async Task Always_WithVerifiedToken_Passes()
    {
        var result = await Gate(CaptchaMode.Always, new ScriptedVerifier(true))
            .CheckAsync("USER@EXAMPLE.COM", "good-token");
        Assert.True(result.IsSuccess);
    }
}
