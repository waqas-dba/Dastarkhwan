using CoreKit.Access.Abstractions;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Integration.Membership;

public sealed class IdentityAccessUserDirectory : IAccessUserDirectory
{
    private readonly IUserStatusReader _users;
    private readonly IUserContactReader? _contacts;
    private readonly bool _requireMfa;

    public IdentityAccessUserDirectory(
        IUserStatusReader users, IOptions<PlatformTotpOptions>? totpOptions = null,
        IUserContactReader? contacts = null)
    {
        _users = users;
        _contacts = contacts;
        _requireMfa = totpOptions?.Value.RequireMfa ?? false;
    }

    // B9 (UX-048): audit actor names from Identity contacts (display
    // name, else email — the account's plain identity).
    public async Task<IReadOnlyDictionary<Guid, string>> GetDisplayNamesAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        if (_contacts is null || userIds.Count == 0)
            return new Dictionary<Guid, string>();
        var contacts = await _contacts.GetContactsAsync(userIds, ct);
        return contacts
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value.DisplayName ?? kv.Value.Email))
            .ToDictionary(kv => kv.Key, kv => (kv.Value.DisplayName ?? kv.Value.Email)!);
    }

    public Task<bool> IsActiveUserAsync(Guid userId, CancellationToken ct = default)
        => _users.IsActiveUserAsync(userId, ct);

    // T4-02 + REV-R2-02: sign-in-capable means active AND
    // email-confirmed AND, when Identity:PlatformTotp:RequireMfa is
    // on, MFA-enrolled — the Production platform login gate refuses
    // anything less, so the last-administrator guard must not count
    // it as cover.
    public async Task<bool> IsSignInCapableUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (!await _users.IsActiveConfirmedUserAsync(userId, ct))
            return false;
        return !_requireMfa || await _users.IsMfaEnrolledAsync(userId, ct);
    }

    public Task<bool> IsMfaEnrolledAsync(Guid userId, CancellationToken ct = default)
        => _users.IsMfaEnrolledAsync(userId, ct);

    // REV-R2-01: platform-grant provenance. An open D-154 activation
    // token (pending employee; link held by a tenant manager) refuses
    // outright. Otherwise an existing platform member may roll
    // forward, and a non-member needs an active, email-confirmed
    // account — MustChangePassword proves nothing, pending employees
    // share it.
    public async Task<bool> CanReceivePlatformGrantAsync(
        Guid userId, bool isExistingMember, CancellationToken ct = default)
    {
        if (await _users.HasOpenAccountActivationTokenAsync(userId, ct))
            return false;
        return isExistingMember
            || await _users.IsActiveConfirmedUserAsync(userId, ct);
    }
}
