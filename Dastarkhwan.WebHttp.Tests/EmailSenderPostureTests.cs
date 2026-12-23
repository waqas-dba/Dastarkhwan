using System.Net;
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
    // Development always uses the Console sender, whatever provider is
    // configured — a real provider can only be exercised outside
    // Development (DEVELOPMENT_SETUP.md says the same).
    [InlineData("Smtp")]
    public async Task Development_registration_logs_the_full_clickable_links(string provider)
    {
        var logs = new CapturingLoggerProvider();
        using var services = BuildProvider(Environments.Development, logs,
            ("Email:Provider", provider),
            ("Email:BaseUrl", "http://localhost:5173"),
            // Non-placeholder, so options validation passes for the Smtp
            // case; Development still resolves the Console sender.
            ("Email:Smtp:Host", "smtp.dastarkhwan.pk"),
            ("Email:Smtp:FromEmail", "no-reply@dastarkhwan.pk"));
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
