using CoreKit.Access.Abstractions;
using CoreKit.Access.Rls;
using Microsoft.AspNetCore.Http;

namespace CoreKit.Access.Tests;

public sealed class RlsContextTests
{
    [Fact]
    public void RequestScope_UsesLiveTenantItemAndRestoresPreviousState()
    {
        var rls = new RlsContext();
        var original = new RlsState(Guid.NewGuid(), Guid.NewGuid(), true, false);
        using (rls.Enter(original.UserId, original.TenantId, original.IsPlatformAdmin))
        {
            var request = new DefaultHttpContext();
            var userId = Guid.NewGuid();
            var tenantId = Guid.NewGuid();

            using (rls.EnterRequest(request, userId, isPlatformAdmin: false))
            {
                Assert.Equal(userId, rls.Current.UserId);
                Assert.Null(rls.Current.TenantId);

                request.Items[AccessScopeContextItemKeys.TenantId] = tenantId;
                Assert.Equal(tenantId, rls.Current.TenantId);

                request.Items.Remove(AccessScopeContextItemKeys.TenantId);
                Assert.Null(rls.Current.TenantId);

                request.Items[AccessScopeContextItemKeys.TenantId] = tenantId;
                using (rls.EnterSystem())
                {
                    Assert.True(rls.Current.IsSystem);
                    Assert.Null(rls.Current.TenantId);
                }

                Assert.Equal(tenantId, rls.Current.TenantId);
            }

            Assert.Equal(original, rls.Current);
        }
    }

    [Fact]
    public void PlatformScopeItem_NeverBecomesPlatformAdmin()
    {
        // FA-DB-01: the check-then-scope platform_scope item maps only to
        // the narrower IsPlatformScope leg; IsPlatformAdmin stays exactly
        // what RlsMiddleware DB-confirmed (false here).
        var rls = new RlsContext();
        var request = new DefaultHttpContext();
        using (rls.EnterRequest(request, Guid.NewGuid(), isPlatformAdmin: false))
        {
            request.Items[AccessScopeContextItemKeys.PlatformScope] = true;
            Assert.True(rls.Current.IsPlatformScope);
            Assert.False(rls.Current.IsPlatformAdmin);
        }
    }

    [Fact]
    public void EnterTenant_NarrowsSystemScopeAndRestores_Q08()
    {
        var rls = new RlsContext();
        var tenantId = Guid.NewGuid();
        using (rls.EnterSystem())
        {
            Assert.True(rls.Current.IsSystem);
            using (rls.EnterTenant(tenantId))
            {
                Assert.False(rls.Current.IsSystem);
                Assert.False(rls.Current.IsPlatformAdmin);
                Assert.Equal(tenantId, rls.Current.TenantId);
                Assert.Null(rls.Current.UserId);
            }
            Assert.True(rls.Current.IsSystem);
            Assert.Null(rls.Current.TenantId);
        }
    }
}
