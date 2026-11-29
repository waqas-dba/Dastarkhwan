namespace CoreKit.Identity.Services;

/// <summary>Single definition of the JWT security-version cache key so services can evict it on credential changes.</summary>
public static class SecurityVersionCacheKeys
{
    public static string For(Guid userId) => $"secver:{userId}";
}
