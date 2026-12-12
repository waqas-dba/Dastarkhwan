using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using Microsoft.AspNetCore.Http;
using System.Security.Claims;

namespace CoreKit.Access.Services;

public sealed class ClaimsAccessScopeContext : IAccessScopeContext, IBranchContext
{
    private readonly IHttpContextAccessor _accessor;

    public ClaimsAccessScopeContext(IHttpContextAccessor accessor) => _accessor = accessor;

    /// <summary>D-153: the client-selected branch (X-Branch-Id). Selection
    /// only — AccessService/BranchAccessGuard validate it against the
    /// resolved tenant and the caller's branch assignments before granting.</summary>
    public Guid? BranchId
    {
        get
        {
            var raw = _accessor.HttpContext?.Request.Headers["X-Branch-Id"].ToString();
            return Guid.TryParse(raw, out var id) && id != Guid.Empty ? id : null;
        }
    }

    public bool HeaderPresent
        => _accessor.HttpContext?.Request.Headers.ContainsKey("X-Branch-Id") == true;

    public AccessScope? Current
    {
        get
        {
            var user = _accessor.HttpContext?.User;
            if (user?.Identity?.IsAuthenticated != true)
                return null;

            // Precedence (comment corrected to match the code — audit F-06, D-081; the
            // old "TENANT-FIRST" heading described the opposite of the tested order):
            //
            // 1. EXPLICIT PLATFORM SCOPE wins. The platform filters set this item for a
            // platform endpoint — since D-081 only after the platform permission check
            // has passed — and a platform endpoint acts on the platform plane even when
            // the caller also owns a resolved tenant (pinned by
            // ClaimsAccessScopeContextTests.ExplicitPlatformEndpointScopeOverridesAnOwnersResolvedTenant).
            var items = _accessor.HttpContext?.Items;
            if (items is not null &&
                items.TryGetValue(AccessScopeContextItemKeys.PlatformScope, out var platformValue) &&
                platformValue is true)
            {
                return AccessScope.ForPlatform(AccessScope.PlatformId);
            }

            // 3. RESOLVED TENANT: the tenant explicitly resolved and validated by the
            // TenantResolutionMiddleware (membership verified, item set by it).
            if (items is not null &&
                items.TryGetValue(AccessScopeContextItemKeys.TenantId, out var value) &&
                value is Guid id && id != Guid.Empty)
            {
                return AccessScope.ForTenant(id);
            }

            return null;
        }
    }
}
