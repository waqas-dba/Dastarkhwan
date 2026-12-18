namespace CoreKit.Tenant.Common;

public static class TenantErrors
{
    public static readonly TenantError TenantRequired = new(
        TenantErrorKind.Validation, "tenant.required", "This request needs a tenant, but none was identified.");

    public static readonly TenantError UnknownTenant = new(
        TenantErrorKind.NotFound, "tenant.not_found", "The tenant was not found.");

    public static readonly TenantError Mismatch = new(
        TenantErrorKind.Forbidden, "tenant.mismatch", "The request identifies more than one tenant.");

    public static readonly TenantError CrossTenantAccess = new(
        TenantErrorKind.Forbidden, "tenant.cross_tenant_access", "You cannot access another tenant.");

    public static readonly TenantError PlatformOnly = new(
        TenantErrorKind.Forbidden, "tenant.platform_only", "Only platform administrators can do this.");

    public static readonly TenantError NotAuthenticated = new(
        TenantErrorKind.Unauthorized, "tenant.not_authenticated", "You are not signed in.");

    public static readonly TenantError ArchivedReadOnly = new(
        TenantErrorKind.Conflict, "tenant.read_only", "An archived tenant is read-only. Restore it first.");

    public static readonly TenantError SaveConflict = new(
        TenantErrorKind.Conflict, "tenant.save_conflict",
        "The change conflicts with another change. Please reload and try again.");

    /// <summary>The error that explains why a tenant in this status cannot serve requests.</summary>
    public static TenantError ForStatus(TenantStatus status) => status switch
    {
        TenantStatus.Pending => new(TenantErrorKind.Forbidden, "tenant.pending", "This tenant has not been activated yet."),
        TenantStatus.Suspended => new(TenantErrorKind.Forbidden, "tenant.suspended", "This tenant is suspended."),
        TenantStatus.Archived => new(TenantErrorKind.Forbidden, "tenant.archived", "This tenant has been archived."),
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "An active tenant has no blocking error.")
    };

    public static TenantError InvalidTransition(TenantStatus from, TenantStatus to)
        => new(TenantErrorKind.Conflict, "tenant.invalid_transition", $"A {from} tenant cannot become {to}.");

    /// <summary>D-153 (A-02): member/owner eligibility requires an active,
    /// email-confirmed account.</summary>
    public static readonly TenantError UserNotEligible = new(
        TenantErrorKind.Validation, "tenant.user_not_eligible",
        "The user does not exist, is not active, or has not confirmed their email.");

    /// <summary>D-154: employee is deactivated in this tenant; reactivate
    /// instead of re-creating.</summary>
    public static readonly TenantError EmployeeSuspended = new(
        TenantErrorKind.Conflict, "employee.suspended",
        "This employee is deactivated. Reactivate them instead of adding them again.");

    public static TenantError Validation(string message)
        => new(TenantErrorKind.Validation, "validation.failed", message);

    /// <summary>OB-09: validation failure from a FluentValidation result —
    /// Message stays the first error (existing clients/tests unchanged),
    /// every failure also rides as a field error for one-round-trip forms.</summary>
    public static TenantError Validation(FluentValidation.Results.ValidationResult validation)
        => new(TenantErrorKind.Validation, "validation.failed",
            validation.Errors[0].ErrorMessage,
            FieldErrors: validation.Errors
                .Select(e => new TenantFieldError(JsonFieldPath(e.PropertyName), e.ErrorMessage))
                .Distinct().Take(50).ToArray());

    private static string JsonFieldPath(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName)) return "";
        var parts = propertyName.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var bracket = part.IndexOf('[');
            var head = bracket >= 0 ? part[..bracket] : part;
            var tail = bracket >= 0 ? part[bracket..] : "";
            if (head.Length > 0) head = char.ToLowerInvariant(head[0]) + head[1..];
            parts[i] = head + tail;
        }
        return string.Join(".", parts);
    }


    public static TenantError NotFound(string what)
        => new(TenantErrorKind.NotFound, "not_found", $"{what} was not found.");

    public static TenantError Conflict(string message)
        => new(TenantErrorKind.Conflict, "conflict", message);

    public static TenantError Forbidden(string message)
        => new(TenantErrorKind.Forbidden, "forbidden", message);
}