namespace CoreKit.Identity.Interfaces;

/// <summary>What the host needs to build and send the verification email.</summary>
public sealed record EmailVerificationMessage(
    Guid UserId,
    string Email,
    string? DisplayName,
    string Token,
    DateTime ExpiresAt);

/// <summary>What the host needs to build and send the password-reset email.</summary>
public sealed record PasswordResetMessage(
    Guid UserId,
    string Email,
    string? DisplayName,
    string Token,
    DateTime ExpiresAt,
    string? ReturnTo = null);

/// <summary>
/// The host's mail TRANSPORT. Identity queues every mail durably first
/// (CTO-06, IIdentityEmailQueue) and a background dispatcher calls this with
/// bounded retry/dead-letter, so implementations should simply send and
/// THROW on failure: returning normally means the provider accepted it and
/// the queued row is marked sent. The host builds the verification/reset
/// link from the token.
/// </summary>
public interface IIdentityEmailSender
{
    Task SendEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default);

    Task SendPasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default);

    /// <summary>Audit A-13: someone tried to register with this account's
    /// email/mobile. Notify the holder (no token, no action link beyond
    /// sign-in guidance). Default no-op so existing hosts keep compiling;
    /// the shipped Web senders implement it.</summary>
    Task SendRegistrationAttemptNoticeAsync(Guid userId, string email, string? displayName,
        CancellationToken ct = default) => Task.CompletedTask;
}