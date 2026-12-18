using CoreKit.Access.Abstractions;
using CoreKit.Identity.Endpoints;
using CoreKit.Tenant.Resolution;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// Audit F-11 (D-081): the tenant scope item key is one cross-module contract with two
/// literal definitions — Tenant's resolution middleware writes HttpContext.Items under
/// <see cref="TenantContextItemKeys.TenantId"/>, Access's scope context reads it under
/// <see cref="AccessScopeContextItemKeys.TenantId"/>. The literals stay duplicated (the
/// modules may not reference each other's implementation assemblies for one constant),
/// so this pin makes any drift between them a test failure instead of a silent
/// scope-resolution break.
/// </summary>
public sealed class ScopeContextItemKeyParityTests
{
    [Fact]
    public void TenantIdItemKey_IsTheSameLiteralInTenantAndAccess()
    {
        Assert.Equal("tenant_id", TenantContextItemKeys.TenantId);
        Assert.Equal(TenantContextItemKeys.TenantId, AccessScopeContextItemKeys.TenantId);
    }

    [Fact]
    public void PlatformScopeItemKey_IsTheSameLiteralInIdentityAndAccess()
    {
        // FA-DB-01: Identity's check-then-scope filter writes the item,
        // Access's scope context / RLS context read it.
        Assert.Equal("platform_scope", IdentityEndpointExtensions.PlatformScopeItemKey);
        Assert.Equal(
            IdentityEndpointExtensions.PlatformScopeItemKey,
            AccessScopeContextItemKeys.PlatformScope);
    }
}
