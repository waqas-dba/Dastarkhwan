using CoreKit.Identity.Common;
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

namespace CoreKit.Identity.Services;

public sealed class PasswordResetService : IPasswordResetService
{
    private const int MaxTokenLength = 200;

    private readonly IUserRepository _users;
    private readonly IUserLockoutRepository _lockouts;
    private readonly IPasswordHasher _hasher;
    private readonly PasswordResetTokenProtector _protector;
    private readonly IIdentityBackgroundWork _work;
    private readonly IMemoryCache _cache;
    private readonly IdentityPasswordResetOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<PasswordResetService> _logger;
    private readonly IIdentityAuditRecorder _audit;

    public PasswordResetService(
        IUserRepository users,
        IUserLockoutRepository lockouts,
        IPasswordHasher hasher,
        PasswordResetTokenProtector protector,
        IIdentityBackgroundWork work,
        IMemoryCache cache,
        IOptions<IdentityPasswordResetOptions> options,
        TimeProvider time,
        ILogger<PasswordResetService> logger,
        IIdentityAuditRecorder? audit = null)
    {
        _users = users;
        _lockouts = lockouts;
        _hasher = hasher;
        _protector = protector;
        _work = work;
        _cache = cache;
        _options = options.Value;
        _time = time;
        _logger = logger;
        // Optional for hand-built instances; production composition registers the
        // real recorder. It never throws (D-064).
        _audit = audit ?? NoOpIdentityAuditRecorder.Instance;
    }

    public async Task<Common.IdentityResult> RequestAsync(ForgotPasswordRequest request, CancellationToken ct = default)
    {
        var email = request.Email?.Trim();
        if (string.IsNullOrWhiteSpace(email) || email.Length > EmailValidator.MaxLength)
            return Common.IdentityResult.Success();

        var user = await _users.FindByNormalizedEmailAsync(IdentityNormalizer.NormalizeEmail(email), ct);
        if (user is null || !user.IsActive)
        {
            _logger.LogInformation("Password reset requested for an unknown or inactive account.");
            return Common.IdentityResult.Success();
        }

        var cooldownKey = $"identity:pwreset:cooldown:{user.Id:N}";
        if (_options.RequestCooldownSeconds > 0 && _cache.TryGetValue(cooldownKey, out _))
        {
            _logger.LogInformation("Password reset for user {UserId} suppressed by cooldown.", user.Id);
            return Common.IdentityResult.Success();
        }

        var expiresAt = Now().AddMinutes(_options.TokenMinutes);
        var message = new PasswordResetMessage(
            user.Id, user.Email, user.DisplayName, _protector.Create(user, expiresAt), expiresAt);

        // The send happens off the request path so response time does not reveal whether the account exists.
        var queued = _work.TryEnqueue(async (sp, token) =>
            await sp.GetRequiredService<IIdentityEmailSender>().SendPasswordResetAsync(message, token));

        if (!queued)
        {
            _logger.LogWarning("Password reset email for user {UserId} could not be queued (queue full).", user.Id);
            return Common.IdentityResult.Success();
        }

        if (_options.RequestCooldownSeconds > 0)
            _cache.Set(cooldownKey, true, TimeSpan.FromSeconds(_options.RequestCooldownSeconds));

        return Common.IdentityResult.Success();
    }

    public async Task<Common.IdentityResult> ResetAsync(ResetPasswordRequest request, CancellationToken ct = default)
    {
        var rawToken = request.Token?.Trim();
        if (string.IsNullOrEmpty(rawToken) || rawToken.Length > MaxTokenLength ||
            !_protector.TryReadUserId(rawToken, out var userId))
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
