namespace CoreKit.Access.Common;

using CoreKit.Access.Contracts;

public static class AccessErrors
{
    public static readonly AccessError ScopeRequired = new(
        AccessErrorKind.Validation, "access.scope_required",
        "This request needs a scope (for example a tenant), but none was identified.");

    public static readonly AccessError NotAuthenticated = new(
        AccessErrorKind.Unauthorized, "access.not_authenticated", "You are not signed in.");

    public static readonly AccessError Denied = new(
        AccessErrorKind.Forbidden, "access.denied", "You do not have permission to do this.");

    public static readonly AccessError Escalation = new(
        AccessErrorKind.Forbidden, "access.escalation",
        "You can only give or change permissions that you hold yourself.");

    public static readonly AccessError SaveConflict = new(
        AccessErrorKind.Conflict, "access.save_conflict",
        "The change conflicts with another change. Please reload and try again.");

    public static readonly AccessError ConcurrencyStampRequired = new(
        AccessErrorKind.Validation, "access.concurrency_stamp_required",
        "A concurrency stamp is required. Reload the role and submit its current stamp.");

    public static AccessError Validation(string message)
        => new(AccessErrorKind.Validation, "validation.failed", message);

    public static AccessError NotFound(string what)
        => new(AccessErrorKind.NotFound, "not_found", $"{what} was not found.");

    public static AccessError Conflict(string message)
        => new(AccessErrorKind.Conflict, "conflict", message);

    /// <summary>D-154: plan grants no branch employees (limit 0 or
    /// unconfigured) — distinct from a configured limit that is full,
    /// mirroring store.branches_not_entitled.</summary>
    public static AccessError EmployeesNotEntitled(int used = 0)
        => new(AccessErrorKind.Forbidden, "access.employees_not_entitled",
            "Your plan does not include branch employees. Choose a plan under Plan & bills.",
            new Dictionary<string, object?> { ["used"] = used, ["limit"] = 0 });

    /// <summary>D-154: configured per-branch seat limit reached.</summary>
    public static AccessError EmployeeLimitReached(int used, int limit)
        => new(AccessErrorKind.Conflict, "access.employee_limit_reached",
            "Your employee limit for this branch has been reached.",
            new Dictionary<string, object?> { ["used"] = used, ["limit"] = limit });
}