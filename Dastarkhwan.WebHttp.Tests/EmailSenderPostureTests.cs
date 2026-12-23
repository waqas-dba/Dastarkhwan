using System.Net;
using System.Text.Json;
using CoreKit.Identity.Interfaces;
using Dastarkhwan.EmailTemplates;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// P2-2 (real-browser test 2026-12-23): pin BOTH email postures at the
/// registration seam, not just the sender in isolation.
/// Development: registration resolves the Console sender and the backend
/// console log carries the FULL clickable verification/reset link — that
/// log block is the developer's mailbox, so registering and copying the
/// "Link :" line out of the API console is the whole dev verification
/// path (no Dev:EnableTokenEndpoints opt-in needed for a human).
/// Outside Development: registration never resolves the Console sender
/// (Provider=Console refusing startup is pinned in
/// CentralizedConfigurationTests.Email_console_outside_development_refuses)
/// and the real provider sender's logs contain neither the token, the
/// link, nor the recipient — the token travels only inside the email.
/// </summary>
public sealed class EmailSenderPostureTests
{
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose() { }

        private sealed class CapturingLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
                => messages.Add(formatter(state, exception));
        }
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Dastarkhwan.WebHttp.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static ServiceProvider BuildProvider(
        string environmentName, CapturingLoggerProvider logs,
        params (string Key, string Value)[] config)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(config.Select(c =>
                new KeyValuePair<string, string?>(c.Key, c.Value)))
            .Build());
        services.AddSingleton<IHostEnvironment>(new StubHostEnvironment(environmentName));
        services.AddLogging(b => b.AddProvider(logs));
        services.AddHttpClient();
        // Stub renderer: the real Razor renderer needs MVC services the
        // bare container has not got; AddEmailTemplates TryAdds, so this
        // registration wins. Rendering itself is not under test here.
        services.AddSingleton<IEmailTemplateRenderer, EchoRenderer>();
        var isDevelopment = environmentName == Environments.Development;
        if (isDevelopment)
            services.AddSingleton<DevEmailInbox>(); // mirrors ServiceComposition
        services.AddEmailSender(isDevelopment);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("Console")]
    // Development without an explicit Smtp provider keeps the Console
    // sender. An explicit Smtp provider in Development is the Mailpit
    // sink instead (see Development_smtp_provider_resolves_the_smtp_sender).
    public async Task Development_registration_logs_the_full_clickable_links(string provider)
    {
        var logs = new CapturingLoggerProvider();
        using var services = BuildProvider(Environments.Development, logs,
            ("Email:Provider", provider),
            ("Email:BaseUrl", "http://localhost:5173"));
        using var scope = services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IIdentityEmailSender>();
        Assert.IsType<ConsoleEmailSender>(sender);

        var expires = new DateTime(2026, 12, 24, 6, 0, 0, DateTimeKind.Utc);
        await sender.SendEmailVerificationAsync(
            new EmailVerificationMessage(Guid.NewGuid(), "owner@test.local", null, "dev-verify-token", expires));
        await sender.SendPasswordResetAsync(
            new PasswordResetMessage(Guid.NewGuid(), "owner@test.local", null, "dev-reset-token", expires));

        Assert.Contains(logs.Messages, m =>
            m.Contains("Link    : http://localhost:5173/verify-email?token=dev-verify-token"));
        Assert.Contains(logs.Messages, m =>
            m.Contains("Link    : http://localhost:5173/reset-password?token=dev-reset-token"));
    }

    [Fact]
    public void Development_smtp_provider_resolves_the_smtp_sender()
    {
        var logs = new CapturingLoggerProvider();
        using var services = BuildProvider(Environments.Development, logs,
            ("Email:Provider", "Smtp"),
            ("Email:BaseUrl", "http://localhost:5173"),
            ("Email:Smtp:Host", "127.0.0.1"),
            ("Email:Smtp:Port", "1025"),
            ("Email:Smtp:EnableSsl", "false"),
            ("Email:Smtp:FromEmail", "noreply@dastarkhwan.local"));
        using var scope = services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IIdentityEmailSender>();
        Assert.IsType<SmtpEmailSender>(sender);
        Assert.IsNotType<ConsoleEmailSender>(sender);
    }

    [Fact]
    public void Development_smtp_provider_without_host_or_from_refuses()
    {
        // Mailpit needs no credentials, but Host and FromEmail are still
        // required; a half-configured dev SMTP posture fails fast instead
        // of silently dropping mail. (The default Smtp FromEmail is the
        // placeholder noreply@example.com, which options validation
        // already refuses.)
        var logs = new CapturingLoggerProvider();
        using var services = BuildProvider(Environments.Development, logs,
            ("Email:Provider", "Smtp"),
            ("Email:BaseUrl", "http://localhost:5173"));
        using var scope = services.CreateScope();
        Assert.Throws<OptionsValidationException>(() =>
            scope.ServiceProvider.GetRequiredService<IIdentityEmailSender>());
    }

    [Fact]
    public void Production_smtp_provider_still_resolves_the_smtp_sender_with_credentials()
    {
        var logs = new CapturingLoggerProvider();
        using var services = BuildProvider(Environments.Production, logs,
            ("Email:Provider", "Smtp"),
            ("Email:BaseUrl", "https://app.dastarkhwan.pk"),
            ("Email:Smtp:Host", "smtp.dastarkhwan.pk"),
            ("Email:Smtp:Port", "587"),
            ("Email:Smtp:Username", "smtp-user"),
            ("Email:Smtp:Password", "smtp-password"),
            ("Email:Smtp:FromEmail", "noreply@dastarkhwan.pk"));
        using var scope = services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IIdentityEmailSender>();
        Assert.IsType<SmtpEmailSender>(sender);
    }

    [Fact]
    public void Mailpit_smtp_configuration_binds_to_the_existing_options()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:Provider"] = "Smtp",
                ["Email:BaseUrl"] = "http://localhost:5173",
                ["Email:Smtp:Host"] = "127.0.0.1",
                ["Email:Smtp:Port"] = "1025",
                ["Email:Smtp:Username"] = "",
                ["Email:Smtp:Password"] = "",
                ["Email:Smtp:EnableSsl"] = "false",
                ["Email:Smtp:FromEmail"] = "noreply@dastarkhwan.local",
                ["Email:Smtp:FromName"] = "Dastarkhwan (dev)",
            })
            .Build();

        var options = config.GetSection(EmailOptions.SectionName).Get<EmailOptions>();

        Assert.NotNull(options);
        Assert.Equal("Smtp", options.Provider);
        Assert.Equal("127.0.0.1", options.Smtp.Host);
        Assert.Equal(1025, options.Smtp.Port);
        Assert.False(options.Smtp.EnableSsl);
        Assert.Equal("noreply@dastarkhwan.local", options.Smtp.FromEmail);
    }

    /// <summary>
    /// Opt-in integration check against a REAL Mailpit instance (not a
    /// mock): run with <c>$env:MAILPIT_INTEGRATION=1</c> while
    /// <c>dastarkhwan-mailpit</c> is up. Without the variable it is a
    /// no-op so the normal test run has no external dependency.
    /// </summary>
    [Fact]
    [Trait("Category", "MailpitIntegration")]
    public async Task Mailpit_receives_verification_and_reset_mail_through_the_development_sender()
    {
        if (Environment.GetEnvironmentVariable("MAILPIT_INTEGRATION") != "1")
            return;

        var logs = new CapturingLoggerProvider();
        using var services = BuildProvider(Environments.Development, logs,
            ("Email:Provider", "Smtp"),
            ("Email:BaseUrl", "http://localhost:5173"),
            ("Email:Smtp:Host", "127.0.0.1"),
            ("Email:Smtp:Port", "1025"),
            ("Email:Smtp:EnableSsl", "false"),
            ("Email:Smtp:FromEmail", "noreply@dastarkhwan.local"));
        using var scope = services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IIdentityEmailSender>();
        Assert.IsType<SmtpEmailSender>(sender);

        var recipient = $"mailpit-{Guid.NewGuid():N}@test.local";
        var expires = DateTime.UtcNow.AddHours(1);
        await sender.SendEmailVerificationAsync(
            new EmailVerificationMessage(Guid.NewGuid(), recipient, null, "it-verify-token", expires));
        await sender.SendPasswordResetAsync(
            new PasswordResetMessage(Guid.NewGuid(), recipient, null, "it-reset-token", expires));

        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:8025") };
        var query = Uri.EscapeDataString($"to:{recipient}");
        // Mailpit's to: filter is prefix/token based, so exact recipient
        // matching is done client-side (the address is unique per run).
        static List<JsonElement> ForRecipient(JsonDocument list, string recipient) =>
            list.RootElement.GetProperty("messages").EnumerateArray()
                .Where(m => m.GetProperty("To").EnumerateArray()
                    .Any(t => t.GetProperty("Address").GetString() == recipient))
                .ToList();

        JsonDocument? list = null;
        List<JsonElement> messages = [];
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            list = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/messages?query={query}"));
            messages = ForRecipient(list, recipient);
            if (messages.Count >= 2)
                break;
            list.Dispose();
            list = null;
            await Task.Delay(500);
        }

        Assert.NotNull(list);
        using (list)
        {
            Assert.Equal(2, messages.Count);
            var subjects = messages.Select(m => m.GetProperty("Subject").GetString()).ToList();
            Assert.Contains("Verify your email address", subjects);
            Assert.Contains("Reset your password", subjects);

            foreach (var message in messages)
            {
                var id = message.GetProperty("ID").GetString();
                using var detail = JsonDocument.Parse(
                    await http.GetStringAsync($"/api/v1/message/{id}"));
                var subject = detail.RootElement.GetProperty("Subject").GetString();
                var body = (detail.RootElement.GetProperty("Text").GetString() ?? string.Empty)
                    + (detail.RootElement.GetProperty("HTML").GetString() ?? string.Empty);

                if (subject == "Verify your email address")
                    Assert.Contains("http://localhost:5173/verify-email?token=it-verify-token", body);
                else
                    Assert.Contains("http://localhost:5173/reset-password?token=it-reset-token", body);
            }
        }

        // Delivery failures stay observable, but the dev sender's success
        // log carries no token or link.
        Assert.Contains(logs.Messages, m => m.Contains("Email sent to user"));
        Assert.All(logs.Messages, m =>
        {
            Assert.DoesNotContain("it-verify-token", m);
            Assert.DoesNotContain("it-reset-token", m);
        });
    }

    [Fact]
    public async Task Smtp_sender_failure_is_thrown_and_logged_without_token_or_recipient()
    {
        var logs = new CapturingLoggerProvider();
        var options = Options.Create(new EmailOptions
        {
            Provider = "Smtp",
            BaseUrl = "http://localhost:5173",
            Smtp = new SmtpOptions
            {
                Host = "127.0.0.1",
                Port = 1, // nothing listens here: connection refused
                EnableSsl = false,
                FromEmail = "noreply@dastarkhwan.local",
            },
        });
        var sender = new SmtpEmailSender(
            new LoggerFactory([logs]).CreateLogger<SmtpEmailSender>(), options, new EchoRenderer());

        var expires = DateTime.UtcNow.AddHours(1);
        await Assert.ThrowsAnyAsync<Exception>(() => sender.SendEmailVerificationAsync(
            new EmailVerificationMessage(Guid.NewGuid(), "owner@test.local", null, "failure-token", expires)));

        Assert.Contains(logs.Messages, m => m.Contains("Failed to send email"));
        Assert.All(logs.Messages, m =>
        {
            Assert.DoesNotContain("failure-token", m);
            Assert.DoesNotContain("owner@test.local", m);
            Assert.DoesNotContain("verify-email", m);
        });
    }

    [Fact]
    public void Production_registration_never_resolves_the_console_sender()
    {
        var logs = new CapturingLoggerProvider();
        using var services = BuildProvider(Environments.Production, logs,
            ("Email:Provider", "SendGrid"),
            ("Email:BaseUrl", "https://app.dastarkhwan.pk"),
            ("Email:SendGrid:ApiKey", "test-api-key"),
            ("Email:SendGrid:FromEmail", "no-reply@dastarkhwan.pk"));
        using var scope = services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IIdentityEmailSender>();
        Assert.IsType<SendGridEmailSender>(sender);
        Assert.IsNotType<ConsoleEmailSender>(sender);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class EchoRenderer : IEmailTemplateRenderer
    {
        public Task<string> RenderVerificationAsync(
            EmailVerificationTemplateModel model, CancellationToken cancellationToken = default)
            => Task.FromResult($"<a href=\"{model.VerificationUrl}\">Verify</a>");

        public Task<string> RenderPasswordResetAsync(
            PasswordResetTemplateModel model, CancellationToken cancellationToken = default)
            => Task.FromResult($"<a href=\"{model.ResetUrl}\">Reset</a>");
    }

    [Fact]
    public async Task Production_sender_logs_never_contain_token_link_or_recipient()
    {
        var logs = new CapturingLoggerProvider();
        var handler = new StubHandler();
        var options = Options.Create(new EmailOptions
        {
            Provider = "SendGrid",
            BaseUrl = "https://app.dastarkhwan.pk",
            SendGrid = new SendGridOptions
            {
                ApiKey = "test-api-key",
                FromEmail = "no-reply@dastarkhwan.pk",
            },
        });
        var sender = new SendGridEmailSender(
            new LoggerFactory([logs]).CreateLogger<SendGridEmailSender>(),
            options, new HttpClient(handler), new EchoRenderer());

        var expires = new DateTime(2026, 12, 24, 6, 0, 0, DateTimeKind.Utc);
        await sender.SendEmailVerificationAsync(
            new EmailVerificationMessage(Guid.NewGuid(), "owner@example.com", null, "prod-verify-token", expires));
        await sender.SendPasswordResetAsync(
            new PasswordResetMessage(Guid.NewGuid(), "owner@example.com", null, "prod-reset-token", expires));

        // The real email DOES carry the full link (JSON-escaped in the
        // provider payload) — only the log must never see it.
        Assert.Contains(handler.Bodies, b => b.Contains("prod-verify-token"));
        Assert.Contains(handler.Bodies, b => b.Contains("prod-reset-token"));
        Assert.NotEmpty(logs.Messages);
        Assert.All(logs.Messages, m =>
        {
            Assert.DoesNotContain("prod-verify-token", m);
            Assert.DoesNotContain("prod-reset-token", m);
            Assert.DoesNotContain("verify-email", m);
            Assert.DoesNotContain("reset-password", m);
            Assert.DoesNotContain("owner@example.com", m);
        });
    }
}
