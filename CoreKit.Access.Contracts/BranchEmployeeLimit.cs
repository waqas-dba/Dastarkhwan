namespace CoreKit.Access.Contracts;

/// <summary>
/// D-154 resolved per-branch employee seat limit. IsConfigured=false
/// (absent/mis-typed/unwired) always carries Limit=0, fail closed; a
/// configured zero is IsConfigured=true, Limit=0. Unlimited is explicit.
/// </summary>
public sealed record BranchEmployeeLimit(bool IsConfigured, bool IsUnlimited, int Limit)
{
    public static BranchEmployeeLimit None => new(false, false, 0);
    public static BranchEmployeeLimit Unlimited => new(true, true, 0);
}

/// <summary>
/// Narrow port Access uses to resolve the D-154 seat limit for a branch
/// without referencing Store/Subscription. Integration implements it over
/// the branch-scope reader + Store employee-limit reader (branch→tenant→
/// entitlement). Resolved BEFORE the assignment advisory lock (the
/// store.max_branches precedent); the seat count is taken inside the lock.
/// Implementations must fail closed (BranchEmployeeLimit.None) on any
/// unknown branch or unreadable entitlement, never throw for those.
/// </summary>
public interface IBranchEmployeeLimitPort
{
    Task<BranchEmployeeLimit> ResolveAsync(Guid branchId, CancellationToken ct = default);
}
