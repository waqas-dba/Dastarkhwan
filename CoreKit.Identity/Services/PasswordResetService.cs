using CoreKit.Identity.Common;
using CoreKit.Identity.Email;
using CoreKit.Identity.Constants;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Security;
using CoreKit.Identity.Settings;
using CoreKit.Identity.Validation;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using FluentValidation;

namespace CoreKit.Identity.Services;

public sealed class PasswordResetService : IPasswordResetService
{
    private const int MaxTokenLength = 200;

    private readonly IUserRepository _users;
    private readonly IUserLockoutRepository _lockouts;
    private readonly IPasswordHasher _hasher;
    private readonly PasswordResetTokenProtector _protector;
    private readonly IIdentityEmailQueue _queue;
    private readonly IMemoryCache _cache;
    private readonly IdentityPasswordResetOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<PasswordResetService> _logger;
    private readonly IIdentityAuditRecorder _audit;
    private readonly IValidator<ForgotPasswordRequest> _forgotValidator;
    private readonly IValidator<ResetPasswordRequest> _resetValidator;

    public PasswordResetService(
        IUserRepository users,
        IUserLockoutRepository lockouts,
        IPasswordHasher hasher,
        PasswordResetTokenProtector protector,
        IIdentityEmailQueue queue,
        IMemoryCache cache,
        IOptions<IdentityPasswordResetOptions> options,
        TimeProvider time,
        ILogger<PasswordResetService> logger,
        IIdentityAuditRecorder? audit = null,
        IValidator<ForgotPasswordRequest>? forgotValidator = null,
        IValidator<ResetPasswordRequest>? resetValidator = null)
    {
        _users = users;
        _lockouts = lockouts;
        _hasher = hasher;
        _protector = protector;
        _queue = queue;
        _cache = cache;
        _options = options.Value;
        _time = time;
        _logger = logger;
        // Optional for hand-built instances; production composition registers the
        // real recorder. It never throws (D-064).
        _audit = audit ?? NoOpIdentityAuditRecorder.Instance;
        _forgotValidator = forgotValidator ?? new ForgotPasswordRequestValidator();
        _resetValidator = resetValidator ?? new ResetPasswordRequestValidator();
    }

    public async Task<Common.IdentityResult> RequestAsync(ForgotPasswordRequest request, CancellationToken ct = default)
    {
        // Shape validation: a malformed address answers exactly like an unknown
        // one (silent success), so the response never reveals registered emails.
        var forgotValidation = await _forgotValidator.ValidateAsync(request, ct);
        if (!forgotValidation.IsValid)
        {
            // Must-fix 5: constant-shape work on every silent branch.
            await _queue.PerformDecoyWorkAsync(ct);
            return Common.IdentityResult.Success();
        }

        var email = request.Email.Trim();
        var user = await _users.FindByNormalizedEmailAsync(IdentityNormalizer.NormalizeEmail(email), ct);

        // Audit A-15: DB-backed cooldown + generation bump in one atomic
        // update — survives restart/scale-out, and every earlier reset
        // link stops working the moment a newer one is requested.
        // Must-fix 5: the begin-update runs on EVERY branch (synthetic id
        // for an unknown address; the predicate itself refuses inactive
        // accounts), and branches that queue no mail run decoy queue work,
        // so unknown / inactive / cooldown / queued all perform the same
        // shape: lookup + begin-update + token/queue work. Response time
        // therefore does not reveal whether the account exists.
        var generation = await _users.TryBeginPasswordResetAsync(
            user?.Id ?? Guid.NewGuid(), Now(), _options.RequestCooldownSeconds, ct);
        if (user is null || generation is null)
        {
            _logger.LogInformation(
                "Password reset requested for an unknown, inactive or cooling-down account.");
            await _queue.PerformDecoyWorkAsync(ct);
            return Common.IdentityResult.Success();
        }
        user.PasswordResetGeneration = generation.Value;

        var expiresAt = Now().AddMinutes(_options.TokenMinutes);
        // Allow-list: only the staff surface may be carried into the emailed
        // link; any other value is dropped, never echoed into a URL.
        var returnTo = string.Equals(request.ReturnTo?.Trim(), "platform", StringComparison.OrdinalIgnoreCase)
            ? "platform"
            : null;
        var message = new PasswordResetMessage(
            user.Id, user.Email, user.DisplayName, _protector.Create(user, expiresAt), expiresAt, returnTo);

        // CTO-06: persist the mail in the durable queue inline (one fast DB
        // write; delivery/retry is the dispatcher's job) so it survives
        // shutdown and provider outages. A queue-write failure is logged and
        // swallowed — the answer stays silent success either way, revealing
        // nothing about the address, and the holder can request again after
        // the cooldown.
        try
        {
            await _queue.EnqueuePasswordResetAsync(message, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex,
                "Password reset email for user {UserId} could not be queued ({ErrorKind}).",
                user.Id, ex.GetType().Name);
        }

        return Common.IdentityResult.Success();
    }

    public async Task<Common.IdentityResult> ResetAsync(ResetPasswordRequest request, CancellationToken ct = default)
    {
        // Shape validation first, with the service's singular mapping preserved:
        // a token-shape failure answers InvalidResetToken (never which part was
        // wrong); a new-password failure answers with the validation error, as the
        // former in-service policy check did — but only after the token shape has
        // passed, matching the former check order.
        var resetValidation = await _resetValidator.ValidateAsync(request, ct);
        if (!resetValidation.IsValid)
        {
            return resetValidation.Errors.Any(e => e.PropertyName == nameof(ResetPasswordRequest.Token))
                ? IdentityErrors.InvalidResetToken
                : IdentityErrors.Validation(resetValidation);
        }

        var rawToken = request.Token.Trim();
        if (!_protector.TryReadUserId(rawToken, out var userId))
            return IdentityErrors.InvalidResetToken;

        var user = await _users.FindByIdAsync(userId, ct);
        var now = Now();
        if (user is null || !user.IsActive || !_protector.IsValid(rawToken, user, now))
            return IdentityErrors.InvalidResetToken;

        var newPassword = request.NewPassword ?? string.Empty;
        var policyError = PasswordPolicy.Validate(newPassword, user.Email);
        if (policyError is not null)
            return IdentityErrors.Validation(policyError);

        if (_hasher.Verify(user.PasswordHash, newPassword) != PasswordCheckResult.Failed)
            return IdentityErrors.Validation("The new password must be different from the current one.");

        var changed = await _users.TryChangePasswordAsync(
            user.Id,
            user.PasswordHash,
            user.SecurityVersion,
            _hasher.Hash(newPassword),
            now,
            bumpSecurityVersion: true,
            revokeSessions: true,
            ct);

        if (changed != CredentialUpdateResult.Updated)
        {
            _logger.LogInformation("Password reset for user {UserId} rejected: the account changed concurrently.", user.Id);
            return IdentityErrors.InvalidResetToken;
        }

        _cache.Remove(SecurityVersionCacheKeys.For(user.Id));

        try
        {
            await _lockouts.ClearLockoutAsync(user.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Clearing the lockout after a password reset failed for user {UserId}.", user.Id);
        }

        _logger.LogInformation("Password reset completed for user {UserId}.", user.Id);
        // Recorded after the credential transaction has committed, in the
        // recorder's own unit of work: the reset's ExecuteUpdate transaction has
        // no SaveChanges to stage into, and an in-transaction audit failure must
        // never roll back a completed reset (D-064).
        await _audit.RecordAsync(IdentityAuditEventTypes.PasswordResetCompleted, user.Id, null, ct);
        return Common.IdentityResult.Success();
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
