using CoreKit.Identity.Interfaces;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Development console sender: the log block is the developer's "email", so
/// it must be prominent and self-explaining — purpose, recipient, the real
/// subject, the FULL clickable link built on Email:BaseUrl (the same link
/// the production senders put in the real message, via
/// EmailTemplateModelFactory — not a bare token to assemble by hand) and
/// the expiry. The registration-attempt notice must explain why there is
/// NO link, so nobody waits for a verification email that never comes.
/// Safe to log token-bearing links here only because registration
/// constructs this sender exclusively in Development.
/// </summary>
public sealed class ConsoleEmailSenderTests
{
    private sealed class CapturingLogger : ILogger<ConsoleEmailSender>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private static (ConsoleEmailSender Sender, CapturingLogger Logger, DevEmailInbox Inbox) CreateSender()
    {
        var logger = new CapturingLogger();
        var inbox = new DevEmailInbox();
        var options = Options.Create(new EmailOptions { BaseUrl = "http://localhost:5173" });
        return (new ConsoleEmailSender(logger, inbox, options), logger, inbox);
    }

    [Fact]
    public async Task Verification_log_block_contains_the_full_clickable_link()
    {
        var (sender, logger, inbox) = CreateSender();
        var expires = new DateTime(2026, 12, 11, 7, 46, 36, DateTimeKind.Utc);

        await sender.SendEmailVerificationAsync(
            new EmailVerificationMessage(Guid.NewGuid(), "owner@example.com", null, "tok-123", expires));

        var block = Assert.Single(logger.Messages);
        Assert.Contains("DEV ONLY EMAIL (not sent)", block);
        Assert.Contains("Purpose : Email verification", block);
        Assert.Contains("To      : owner@example.com", block);
        Assert.Contains("Subject : Verify your email address", block);
        Assert.Contains("Link    : http://localhost:5173/verify-email?token=tok-123", block);
        Assert.Contains("Expires : 2026-12-11 07:46:36Z", block);
        Assert.Equal("tok-123", inbox.Get("owner@example.com"));
    }

    [Fact]
    public async Task Password_reset_log_block_contains_the_full_clickable_link()
    {
        var (sender, logger, inbox) = CreateSender();
        var expires = new DateTime(2026, 12, 11, 7, 46, 36, DateTimeKind.Utc);

        await sender.SendPasswordResetAsync(
            new PasswordResetMessage(Guid.NewGuid(), "owner@example.com", null, "rst-456", expires));

        var block = Assert.Single(logger.Messages);
        Assert.Contains("DEV ONLY EMAIL (not sent)", block);
        Assert.Contains("Purpose : Password reset", block);
        Assert.Contains("To      : owner@example.com", block);
        Assert.Contains("Subject : Reset your password", block);
        Assert.Contains("Link    : http://localhost:5173/reset-password?token=rst-456", block);
        Assert.Contains("Expires : 2026-12-11 07:46:36Z", block);
        Assert.Equal("rst-456", inbox.GetReset("owner@example.com"));
    }

    [Fact]
    public async Task Registration_attempt_notice_explains_why_there_is_no_link()
    {
        var (sender, logger, inbox) = CreateSender();

        await sender.SendRegistrationAttemptNoticeAsync(Guid.NewGuid(), "owner@example.com", null);

        var block = Assert.Single(logger.Messages);
        Assert.Contains("DEV ONLY EMAIL (not sent)", block);
        Assert.Contains("Purpose : Registration attempt notice", block);
        Assert.Contains("To      : owner@example.com", block);
        Assert.Contains("Subject : Registration attempt with your details", block);
        Assert.Contains("no verification link was created because an account", block);
        Assert.Contains("already exists", block);
        Assert.DoesNotContain("token=", block);
        Assert.Null(inbox.Get("owner@example.com"));
        Assert.Null(inbox.GetReset("owner@example.com"));
    }
}
