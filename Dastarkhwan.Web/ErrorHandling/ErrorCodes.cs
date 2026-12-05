namespace Dastarkhwan.Web.ErrorHandling;

/// <summary>
/// Stable, machine-readable error codes for the platform Problem Details
/// contract — the canonical error vocabulary (D-059, API-2).
///
/// For every meaning the modules already define a generic code for, the
/// platform handler speaks THE MODULES' code, not a snake_case dialect of
/// its own: validation is <c>validation.failed</c> (Identity/Tenant),
/// a missing tenant is <c>tenant.required</c> (Tenant), an unauthenticated
/// caller is <c>auth.not_authenticated</c> (Identity), and the bare generic
/// <c>not_found</c> / <c>forbidden</c> / <c>conflict</c> are the modules'
/// own generic codes, unchanged. Meanings that exist only at the platform
/// layer (database outage, concurrency failure, timeout, unexpected fault)
/// have no module counterpart; those carry the <c>platform.</c> prefix in
/// the established dotted style of the module-prefixed vocabularies
/// (<c>store.*</c>, <c>subscription.*</c>).
/// </summary>
public static class ErrorCodes
{
    // Meanings the modules define — the modules' generic codes, verbatim.
    public const string ValidationFailed = "validation.failed";
    public const string TenantRequired = "tenant.required";
    public const string NotFound = "not_found";
    public const string NotAuthenticated = "auth.not_authenticated";
    public const string Forbidden = "forbidden";
    public const string Conflict = "conflict";

    // Platform-only meanings — no module counterpart exists.
    public const string InternalError = "platform.internal_error";
    public const string DatabaseUnavailable = "platform.database_unavailable";
    public const string ConcurrencyFailure = "platform.concurrency_failure";
    public const string RequestCancelled = "platform.request_cancelled";
}
