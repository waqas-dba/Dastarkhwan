using CoreKit.Identity.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Tests;

/// <summary>
/// D-044: the phone is mandatory at signup and stored as the one E.164 form,
/// and it works as a login identifier next to the email — while verification
/// stays email-only and every login failure stays the same generic answer, so
/// the phone path cannot be used to enumerate accounts.
/// </summary>
public sealed class PhoneIdentityTests : IDisposable
{
    private readonly TestEnv _env;
    private readonly RegistrationService _registration;

    public PhoneIdentityTests()
    {
        _env = new TestEnv();
        _registration = CreateRegistration(new IdentityRegistrationOptions());
    }

    private RegistrationService CreateRegistration(IdentityRegistrationOptions options) => new(
        _env.UserRepository, _env.Hasher, new FakeIdentityBackgroundWork(),
        Options.Create(options), _env.Time,
        NullLogger<RegistrationService>.Instance, new RegisterRequestValidator());

    public void Dispose() => _env.Dispose();

    private static RegisterRequest Signup(string email, string? mobile) => new()
    {
        Email = email,
        Password = "SignupPass123!",
        DisplayName = "Signup User",
        Mobile = mobile!
    };

    // ---- Signup: phone mandatory (D-044 decision 3) ----

    [Fact]
    public async Task Register_WithoutPhone_IsRejected()
    {
        var result = await _registration.RegisterAsync(Signup("no-phone@example.com", ""));

        ResultAssert.Fails(result, IdentityErrorKind.Validation, "validation.failed");
    }

    [Fact]
    public async Task Register_WithNonPakistaniPhone_IsRejected()
    {
        var result = await _registration.RegisterAsync(Signup("foreign@example.com", "+15551000001"));

        ResultAssert.Fails(result, IdentityErrorKind.Validation, "validation.failed");
    }

    [Fact]
    public void RegistrationOptions_RevealMobileConflict_DefaultsToConcealed()
    {
        // SEC-2/BL-1 / owner ruling F-1 (D-054): the shipped default must conceal
        // a duplicate mobile. Defaulting to reveal made signup a probe for which
        // mobile numbers are registered.
        Assert.False(new IdentityRegistrationOptions().RevealMobileConflict);
    }

    [Fact]
    public async Task Register_WithDuplicatePhone_ByDefault_IsConcealed_AndCreatesNoAccount()
    {
        // The owner's number, typed in its local spelling: normalization makes
        // it the same phone, so the duplicate is caught — but by default the
        // caller is NOT told (A-03): the answer is the same silent success as
        // a duplicate email / fresh registration, no account is created, and
        // the existing holder is notified off the request path.
        var result = await _registration.RegisterAsync(Signup("second@example.com", "03001000001"));

        ResultAssert.Ok(result);

        using var db = _env.NewContext();
        Assert.False(await db.Users.AnyAsync(
            u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail("second@example.com")));
    }

    [Fact]
    public async Task Register_WithDuplicateEmail_IsConcealed_AndCreatesNoAccount()
    {
        // The reference posture the duplicate-mobile default must match (D-054):
        // a duplicate e-mail is silently accepted and creates no account.
        var result = await _registration.RegisterAsync(Signup("owner@example.com", "03219998887"));

        ResultAssert.Ok(result);

        using var db = _env.NewContext();
        Assert.False(await db.Users.AnyAsync(
            u => u.NormalizedMobile == "+923219998887"));
    }

    [Fact]
    public async Task Register_WithDuplicatePhone_WhenRevealOptedIn_IsRejected_AndCreatesNoAccount()
    {
        // The opt-in is retained (D-054): only an explicit RevealMobileConflict=true
        // restores the 409 conflict answer for a duplicate mobile.
        var revealing = CreateRegistration(new IdentityRegistrationOptions { RevealMobileConflict = true });

        var result = await revealing.RegisterAsync(Signup("second@example.com", "03001000001"));

        ResultAssert.Fails(result, IdentityErrorKind.Conflict, "conflict");

        using var db = _env.NewContext();
        Assert.False(await db.Users.AnyAsync(
            u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail("second@example.com")));
    }

    [Theory]
    [InlineData("0300 1234567", "+923001234567")]
    [InlineData("923009876543", "+923009876543")]
    [InlineData("+92 345 1234567", "+923451234567")]
    public async Task Register_StoresTheOneE164Form_ForEverySpelling(string mobile, string expected)
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";

        var result = await _registration.RegisterAsync(Signup(email, mobile));
        ResultAssert.Ok(result);

        using var db = _env.NewContext();
        var user = await db.Users.SingleAsync(
            u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail(email));
        Assert.Equal(expected, user.Mobile);
        Assert.Equal(expected, user.NormalizedMobile);
    }

    // ---- Login: email OR phone (D-044 decision 4) ----

    [Theory]
    [InlineData("03001000001")]
    [InlineData("923001000001")]
    [InlineData("+923001000001")]
    [InlineData("+92 300 1000001")]
    public async Task Login_ByPhone_Succeeds_InEverySpelling(string identifier)
    {
        var result = await _env.AuthService.LoginAsync(new LoginRequest
        {
            Email = identifier,
            Password = "OwnerPass123!"
        });

        var response = ResultAssert.Ok(result);
        Assert.Equal(_env.OwnerUserId, response.User.Id);
    }

    [Fact]
    public async Task Login_ByEmail_StillSucceeds()
    {
        var result = await _env.AuthService.LoginAsync(new LoginRequest
        {
            Email = "owner@example.com",
            Password = "OwnerPass123!"
        });

        var response = ResultAssert.Ok(result);
        Assert.Equal(_env.OwnerUserId, response.User.Id);
    }

    // D-044 regression pin (owner report 2026-12-12: "login only work with
    // mobile number, but not working on email"): BOTH identifiers are required
    // working paths. Email login must succeed in every case/spacing spelling,
    // exactly as phone login succeeds in every spelling above.
    [Theory]
    [InlineData("owner@example.com")]
    [InlineData("Owner@Example.com")]
    [InlineData("OWNER@EXAMPLE.COM")]
    [InlineData("  owner@example.com  ")]
    public async Task Login_ByEmail_Succeeds_InEveryCaseSpelling(string identifier)
    {
        var result = await _env.AuthService.LoginAsync(new LoginRequest
        {
            Email = identifier,
            Password = "OwnerPass123!"
        });

        var response = ResultAssert.Ok(result);
        Assert.Equal(_env.OwnerUserId, response.User.Id);
    }

    [Fact]
    public async Task Register_PlusAddressedEmail_LoginByEmailAndMobile_BothSucceed()
    {
        // Plus-addressing, subdomain and hyphenated domain are valid login
        // emails (EmailValidator) and must resolve after confirmation, with
        // the mobile path working for the same account.
        ResultAssert.Ok(await _registration.RegisterAsync(
            Signup("Waqas.Test+shop@Mail.Example-Domain.com.pk", "03211234567")));

        using (var db = _env.NewContext())
        {
            var user = await db.Users.SingleAsync(
                u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail("waqas.test+shop@mail.example-domain.com.pk"));
            user.EmailConfirmed = true;
            await db.SaveChangesAsync();
        }

        var strict = new AuthService(
            _env.UserRepository, _env.RefreshTokenRepository, _env.Hasher,
            new FakeTokenService(), new FakeSessionIssuer(), _env.CurrentUser,
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = true }),
            _env.LockoutOptions, _env.Time, new FakeLoginRiskGate(),
            NullLogger<AuthService>.Instance);

        ResultAssert.Ok(await strict.LoginAsync(new LoginRequest
        {
            Email = "waqas.test+shop@mail.example-domain.com.pk",
            Password = "SignupPass123!"
        }));
        ResultAssert.Ok(await strict.LoginAsync(new LoginRequest
        {
            Email = "03211234567",
            Password = "SignupPass123!"
        }));
    }

    [Fact]
    public async Task Login_ByPhone_WithWrongPassword_GivesTheGenericFailure()
    {
        var byPhone = await _env.AuthService.LoginAsync(new LoginRequest
        {
            Email = "03001000001",
            Password = "WrongPass123!"
        });

        var byEmail = await _env.AuthService.LoginAsync(new LoginRequest
        {
            Email = "owner@example.com",
            Password = "WrongPass123!"
        });

        // Identical kind, code and message: the phone path reveals nothing the
        // email path does not.
        ResultAssert.Fails(byPhone, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        Assert.Equal(byEmail.Error!.Code, byPhone.Error!.Code);
        Assert.Equal(byEmail.Error.Message, byPhone.Error.Message);
    }

    [Fact]
    public async Task Login_WithUnknownPhone_GivesTheGenericFailure()
    {
        var result = await _env.AuthService.LoginAsync(new LoginRequest
        {
            Email = "03009999999",
            Password = "WhateverPass123!"
        });

        ResultAssert.Fails(result, IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task Login_RequiresConfirmedEmail_ForBothIdentifiers()
    {
        // A fresh signup is unconfirmed; with RequireConfirmedEmail on, neither
        // identifier may sign in until the EMAIL is verified (D-044: the phone
        // is never verified, and there is no phone shortcut around the gate).
        ResultAssert.Ok(await _registration.RegisterAsync(Signup("gate@example.com", "03211234567")));

        var strict = new AuthService(
            _env.UserRepository, _env.RefreshTokenRepository, _env.Hasher,
            new FakeTokenService(), new FakeSessionIssuer(), _env.CurrentUser,
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = true }),
            _env.LockoutOptions, _env.Time, new FakeLoginRiskGate(),
            NullLogger<AuthService>.Instance);

        var byEmail = await strict.LoginAsync(new LoginRequest
        {
            Email = "gate@example.com",
            Password = "SignupPass123!"
        });
        ResultAssert.Fails(byEmail, IdentityErrorKind.Forbidden, "auth.email_not_confirmed");

        var byPhone = await strict.LoginAsync(new LoginRequest
        {
            Email = "03211234567",
            Password = "SignupPass123!"
        });
        ResultAssert.Fails(byPhone, IdentityErrorKind.Forbidden, "auth.email_not_confirmed");

        // Confirm the email (the only verification channel) and the phone login opens.
        using (var db = _env.NewContext())
        {
            var user = await db.Users.SingleAsync(
                u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail("gate@example.com"));
            user.EmailConfirmed = true;
            await db.SaveChangesAsync();
        }

        var afterConfirm = await strict.LoginAsync(new LoginRequest
        {
            Email = "+923211234567",
            Password = "SignupPass123!"
        });
        ResultAssert.Ok(afterConfirm);
    }

    [Fact]
    public async Task CorrectPassword_ForUnverifiedAccount_DoesNotResetTheFailureCounter()
    {
        // N-18: the confirmed-email rejection must not run the success
        // transition first. Previously a correct-password login for an
        // unverified account reset AccessFailedCount (and cleared any
        // lockout) and only then was rejected — softening brute-force
        // accounting for exactly the accounts that cannot sign in yet.
        ResultAssert.Ok(await _registration.RegisterAsync(Signup("counter@example.com", "03217654321")));

        // Two wrong-password attempts put the counter at 2.
        for (var i = 0; i < 2; i++)
            ResultAssert.Fails(await _env.AuthService.LoginAsync(new LoginRequest
            {
                Email = "counter@example.com",
                Password = "WrongPass123!"
            }), IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        var strict = new AuthService(
            _env.UserRepository, _env.RefreshTokenRepository, _env.Hasher,
            new FakeTokenService(), new FakeSessionIssuer(), _env.CurrentUser,
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = true }),
            _env.LockoutOptions, _env.Time, new FakeLoginRiskGate(),
            NullLogger<AuthService>.Instance);

        // The correct password is still rejected (email unconfirmed)…
        var rejected = await strict.LoginAsync(new LoginRequest
        {
            Email = "counter@example.com",
            Password = "SignupPass123!"
        });
        ResultAssert.Fails(rejected, IdentityErrorKind.Forbidden, "auth.email_not_confirmed");

        // …and the rejection did not reset the failure counter.
        using var db = _env.NewContext();
        var user = await db.Users.SingleAsync(
            u => u.NormalizedEmail == IdentityNormalizer.NormalizeEmail("counter@example.com"));
        Assert.Equal(2, user.AccessFailedCount);
        Assert.Null(user.LockoutEnd);
    }

    [Fact]
    public async Task FailedLogins_ByPhoneAndEmail_ShareOneLockout()
    {
        // D-045 pin (QA: phone-path lockout keying was unpinned): the lockout is
        // per-ACCOUNT, not per-identifier — failures through the phone path and the
        // email path accumulate on the same counter (the harness threshold is 5),
        // so switching identifiers cannot double a brute-force budget; and once
        // locked, even the correct password is refused on BOTH identifiers with
        // the same generic failure.
        static LoginRequest Wrong(string identifier) => new() { Email = identifier, Password = "WrongPass123!" };

        // Two failures by phone (in two different spellings — the same account)
        // and two by email: four on the shared counter, no lockout yet.
        ResultAssert.Fails(await _env.AuthService.LoginAsync(Wrong("03001000001")),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        ResultAssert.Fails(await _env.AuthService.LoginAsync(Wrong("+92 300 1000001")),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        ResultAssert.Fails(await _env.AuthService.LoginAsync(Wrong("owner@example.com")),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        ResultAssert.Fails(await _env.AuthService.LoginAsync(Wrong("owner@example.com")),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        using (var db = _env.NewContext())
        {
            var user = await db.Users.SingleAsync(u => u.Id == _env.OwnerUserId);
            Assert.Equal(4, user.AccessFailedCount);
            Assert.Null(user.LockoutEnd);
        }

        // The fifth failure — by phone — trips the one shared lockout.
        ResultAssert.Fails(await _env.AuthService.LoginAsync(Wrong("03001000001")),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");

        using (var db = _env.NewContext())
        {
            var user = await db.Users.SingleAsync(u => u.Id == _env.OwnerUserId);
            Assert.Equal(5, user.AccessFailedCount);
            Assert.NotNull(user.LockoutEnd);
            Assert.True(user.LockoutEnd > _env.Time.GetUtcNow().UtcDateTime);
        }

        // Locked: the CORRECT password now fails generically on both identifiers.
        ResultAssert.Fails(await _env.AuthService.LoginAsync(
            new LoginRequest { Email = "owner@example.com", Password = "OwnerPass123!" }),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
        ResultAssert.Fails(await _env.AuthService.LoginAsync(
            new LoginRequest { Email = "03001000001", Password = "OwnerPass123!" }),
            IdentityErrorKind.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task Register_UnconfirmedExistingEmail_QueuesVerificationResendInsteadOfAttemptNotice()
    {
        var work = new CapturingBackgroundWork();
        var registration = new RegistrationService(
            _env.UserRepository, _env.Hasher, work,
            Options.Create(new IdentityRegistrationOptions()), _env.Time,
            NullLogger<RegistrationService>.Instance, new RegisterRequestValidator());

        var email = $"unconfirmed-{Guid.NewGuid():N}@example.com";
        ResultAssert.Ok(await registration.RegisterAsync(Signup(email, "03001234567")));
        ResultAssert.Ok(await registration.RegisterAsync(Signup(email, "03001234567")));

        Assert.Equal(2, work.Items.Count);

        var sender = new RecordingVerificationSender();
        using var verifyDb = _env.NewContext();
        var verifier = new EmailVerificationService(
            new CoreKit.Identity.Repositories.UserRepository(verifyDb),
            new CoreKit.Identity.Repositories.EmailVerificationTokenRepository(verifyDb),
            new FakeCurrentUserService(),
            sender,
            new FakeIdentityBackgroundWork(),
            Options.Create(new IdentityEmailVerificationOptions { RequireConfirmedEmail = false }),
            _env.Time,
            NullLogger<EmailVerificationService>.Instance,
            verifyValidator: new VerifyEmailRequestValidator(),
            resendValidator: new ResendVerificationRequestValidator());

        await work.Items[1](new SingleVerificationProvider(verifier), CancellationToken.None);

        Assert.Equal(1, sender.VerificationEmailsSent);
        Assert.Equal(0, sender.AttemptNoticesSent);
    }

    private sealed class CapturingBackgroundWork : IIdentityBackgroundWork
    {
        public List<Func<IServiceProvider, CancellationToken, Task>> Items { get; } = new();
        public bool TryEnqueue(Func<IServiceProvider, CancellationToken, Task> work)
        {
            Items.Add(work);
            return true;
        }
    }

    private sealed class RecordingVerificationSender : IIdentityEmailSender
    {
        public int VerificationEmailsSent { get; private set; }
        public int AttemptNoticesSent { get; private set; }

        public Task SendEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default)
        {
            VerificationEmailsSent++;
            return Task.CompletedTask;
        }

        public Task SendPasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SendRegistrationAttemptNoticeAsync(Guid userId, string email, string? displayName,
            CancellationToken ct = default)
        {
            AttemptNoticesSent++;
            return Task.CompletedTask;
        }
    }

    private sealed class SingleVerificationProvider(IEmailVerificationService verifier) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IEmailVerificationService) ? verifier : null;
    }

    private sealed class FakeIdentityBackgroundWork : IIdentityBackgroundWork
    {
        public bool TryEnqueue(Func<IServiceProvider, CancellationToken, Task> work) => true;
    }
}
