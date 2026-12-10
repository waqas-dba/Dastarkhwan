using CoreKit.Identity.Interfaces;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Development console sender: the log line is the developer's "email", so it
/// must carry the FULL clickable link built on Email:BaseUrl — the same link
/// the production senders put in the real message (via
/// EmailTemplateModelFactory) — not a bare token the developer has to
/// assemble into a URL by hand.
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
    public async Task Verification_log_line_contains_the_full_clickable_link()
    {
        var (sender, logger, inbox) = CreateSender();
        var expires = new DateTime(2026, 12, 11, 7, 46, 36, DateTimeKind.Utc);

        await sender.SendEmailVerificationAsync(
            new EmailVerificationMessage(Guid.NewGuid(), "owner@example.com", null, "tok-123", expires));

        var line = Assert.Single(logger.Messages);
        Assert.Contains("http://localhost:5173/verify-email?token=tok-123", line);
        Assert.Equal("tok-123", inbox.Get("owner@example.com"));
    }

    [Fact]
    public async Task Password_reset_log_line_contains_the_full_clickable_link()
    {
        var (sender, logger, inbox) = CreateSender();
        var expires = new DateTime(2026, 12, 11, 7, 46, 36, DateTimeKind.Utc);

        await sender.SendPasswordResetAsync(
            new PasswordResetMessage(Guid.NewGuid(), "owner@example.com", null, "rst-456", expires));

        var line = Assert.Single(logger.Messages);
        Assert.Contains("http://localhost:5173/reset-password?token=rst-456", line);
        Assert.Equal("rst-456", inbox.GetReset("owner@example.com"));
    }
}
