using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Validation;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Identity.Services;

/// <summary>
/// Public read-only status lookup backed by Identity's user repository.
/// </summary>
internal sealed class UserStatusReader : IUserStatusReader
{
    private readonly IUserRepository _users;
    private readonly IdentityDbContext _db;

    public UserStatusReader(IUserRepository users, IdentityDbContext db)
    {
        _users = users;
        _db = db;
    }

    public async Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;

        var user = await _users.FindByIdAsync(userId, ct);
        return user is not null && user.IsActive;
    }

    public async Task<bool> IsActiveConfirmedUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;
        var user = await _users.FindByIdAsync(userId, ct);
        return user is not null && user.IsActive && user.EmailConfirmed;
    }

    public async Task<bool> IsMfaEnrolledAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;
        var user = await _users.FindByIdAsync(userId, ct);
        return user is not null && user.PlatformTotpEnabled;
    }

    public async Task<bool> HasOpenAccountActivationTokenAsync(
        Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;
        return await _db.AccountActivationTokens.AsNoTracking()
            .AnyAsync(t => t.UserId == userId
                && t.UsedAt == null && t.RevokedAt == null, ct);
    }
}

/// <summary>D-153 exact email/mobile lookup (login identifier rules, D-044).</summary>
internal sealed class UserLookupReader : IUserLookupReader
{
    private readonly IUserRepository _users;

    public UserLookupReader(IUserRepository users) => _users = users;

    public async Task<UserLookupDto?> FindByIdentifierAsync(
        string identifier, CancellationToken ct = default)
    {
        var id = identifier?.Trim() ?? string.Empty;
        if (id.Length == 0)
            return null;
        var user = id.Contains('@')
            ? await _users.FindByNormalizedEmailAsync(IdentityNormalizer.NormalizeEmail(id), ct)
            : MobileValidator.Normalize(id) is { } mobile
                ? await _users.FindByNormalizedMobileAsync(mobile, ct)
                : null;
        return user is null
            ? null
            : new UserLookupDto(user.Id, user.DisplayName, user.EmailConfirmed, user.IsActive);
    }
}
