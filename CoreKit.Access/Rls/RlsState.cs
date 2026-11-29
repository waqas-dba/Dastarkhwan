namespace CoreKit.Access.Rls;

public readonly record struct RlsState(
    Guid? UserId, Guid? TenantId, bool IsPlatformAdmin, bool IsSystem)
{
    public static readonly RlsState Empty = new(null, null, false, false);
}
