namespace CoreKit.Identity.Contracts;

/// <summary>
/// Concurrency constants shared between Identity and external access/authorization modules
/// without introducing a compile-time dependency between them.
/// </summary>
public static class IdentityConcurrencyInvariants
{
    /// <summary>
    /// Advisory lock key shared with Access platform-administrator mutations so concurrent
    /// user deactivation/deletion in Identity and role revocation in Access serialize cleanly.
    /// </summary>
    public const string AdministratorsLockKey = "access.platform.administrators";
}
